using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MCP.Compat;
using MCP.Core;

namespace MCP.Transport
{
    /// <summary>
    /// Example transport: a JSON-RPC 2.0 endpoint on http://localhost:PORT/mcp/ (loopback only).
    ///
    /// Intended to be called by an external MCP server process (stdio ↔ HTTP bridge) or any script:
    ///
    ///   POST /mcp/      {"jsonrpc":"2.0","id":1,"method":"get_elements","params":{"category":"OST_Walls"}}
    ///   GET  /mcp/health → {"status":"ok", ...}
    ///
    /// Threading: HttpListener callbacks run on thread-pool threads. This class never touches the
    /// Revit API; it converts HTTP bodies into <see cref="McpRequest"/>s, submits them to the
    /// <see cref="RequestQueue"/> and awaits the response with a timeout.
    /// </summary>
    public sealed class LocalHttpRequestSource : IRequestSource, IDisposable
    {
        private const int MaxBodyBytes = 16 * 1024 * 1024;

        private readonly RequestQueue _queue;
        private readonly Func<McpSettings> _settings;
        private readonly object _gate = new object();
        private HttpListener _listener;
        private CancellationTokenSource _cts;
        private int _port;

        public LocalHttpRequestSource(RequestQueue queue, Func<McpSettings> settings)
        {
            _queue = queue ?? throw new ArgumentNullException(nameof(queue));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        }

        public bool IsRunning
        {
            get { lock (_gate) return _listener != null && _listener.IsListening; }
        }

        public string Endpoint => $"http://localhost:{(_port == 0 ? _settings().Port : _port)}/mcp/";

        public void Start()
        {
            lock (_gate)
            {
                if (_listener != null && _listener.IsListening) return;

                _port = _settings().Port;
                var listener = new HttpListener();
                // "localhost" (not "+" or "*") → no URL ACL / admin rights needed, and only loopback
                // connections are accepted.
                listener.Prefixes.Add($"http://localhost:{_port}/mcp/");
                listener.Start();

                _listener = listener;
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                Task.Run(() => AcceptLoopAsync(listener, token));
            }
        }

        public void Stop()
        {
            lock (_gate)
            {
                if (_listener == null) return;
                try
                {
                    _cts?.Cancel();
                    _listener.Stop();
                    _listener.Close();
                }
                finally
                {
                    _listener = null;
                    _cts?.Dispose();
                    _cts = null;
                }
            }
            Logger.Info("MCP endpoint stopped.");
        }

        public void Dispose() => Stop();

        private async Task AcceptLoopAsync(HttpListener listener, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception) when (token.IsCancellationRequested || !listener.IsListening)
                {
                    return; // normal shutdown
                }
                catch (Exception ex)
                {
                    Logger.Error("HTTP accept failed.", ex);
                    continue;
                }

                // Handle each connection independently; requests are still serialised by the queue.
                _ = Task.Run(() => HandleAsync(ctx));
            }
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            try
            {
                var settings = _settings();
                if (!IsAuthorised(ctx.Request, settings))
                {
                    await WriteJsonAsync(ctx, 401, RpcError(null, McpErrorCodes.Unauthorized, "Missing or invalid X-MCP-Token header.")).ConfigureAwait(false);
                    return;
                }

                var path = ctx.Request.Url.AbsolutePath.TrimEnd('/').ToLowerInvariant();

                if (ctx.Request.HttpMethod == "GET" && path.EndsWith("/health"))
                {
                    await WriteJsonAsync(ctx, 200, new Dictionary<string, object>
                    {
                        ["status"] = "ok",
                        ["revit"] = RevitCompat.CompiledForRevit,
                        ["runtime"] = RevitCompat.RuntimeDescription,
                        ["pending"] = _queue.PendingCount
                    }).ConfigureAwait(false);
                    return;
                }

                if (ctx.Request.HttpMethod != "POST")
                {
                    await WriteJsonAsync(ctx, 405, RpcError(null, McpErrorCodes.InvalidRequest, "Use POST with a JSON-RPC body.")).ConfigureAwait(false);
                    return;
                }

                if (ctx.Request.ContentLength64 > MaxBodyBytes)
                {
                    await WriteJsonAsync(ctx, 413, RpcError(null, McpErrorCodes.InvalidRequest, "Request body too large.")).ConfigureAwait(false);
                    return;
                }

                string body;
                using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                    body = await reader.ReadToEndAsync().ConfigureAwait(false);

                var payload = await ProcessBodyAsync(body, settings).ConfigureAwait(false);
                await WriteJsonAsync(ctx, 200, payload).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Error("HTTP request handling failed.", ex);
                try
                {
                    await WriteJsonAsync(ctx, 500, RpcError(null, McpErrorCodes.InternalError, ex.Message)).ConfigureAwait(false);
                }
                catch
                {
                    // client went away – nothing else to do
                }
            }
        }

        private async Task<object> ProcessBodyAsync(string body, McpSettings settings)
        {
            JsonElement root;
            try
            {
                root = JsonCompat.Parse(body);
            }
            catch (JsonException ex)
            {
                return RpcError(null, McpErrorCodes.ParseError, "Invalid JSON: " + ex.Message);
            }

            if (root.ValueKind != JsonValueKind.Object)
                return RpcError(null, McpErrorCodes.InvalidRequest, "Body must be a JSON-RPC request object.");

            object id = null;
            if (root.TryGetProperty("id", out var idEl)) id = ReadId(idEl);

            // Accept both "method" (JSON-RPC) and "command" (friendlier alias).
            string method = null;
            if (root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String) method = m.GetString();
            else if (root.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String) method = c.GetString();
            if (string.IsNullOrWhiteSpace(method))
                return RpcError(id, McpErrorCodes.InvalidRequest, "Missing 'method'.");

            root.TryGetProperty("params", out var parameters);
            if (parameters.ValueKind != JsonValueKind.Undefined && parameters.ValueKind != JsonValueKind.Object &&
                parameters.ValueKind != JsonValueKind.Null)
                return RpcError(id, McpErrorCodes.InvalidParams, "'params' must be an object.");

            var request = new McpRequest(method, parameters.ValueKind == JsonValueKind.Object ? parameters : default, id, "http");
            var timeout = TimeSpan.FromSeconds(settings.RequestTimeoutSeconds);

            var work = _queue.SubmitAsync(request);
            var finished = await Task.WhenAny(work, Task.Delay(timeout)).ConfigureAwait(false);
            if (finished != work)
            {
                request.Cancel("Timed out waiting for Revit.");
                return RpcError(id, McpErrorCodes.Timeout,
                    $"Revit did not process the request within {settings.RequestTimeoutSeconds}s " +
                    "(a modal dialog or edit mode may be blocking the API).");
            }

            return ToRpc(await work.ConfigureAwait(false));
        }

        private static bool IsAuthorised(HttpListenerRequest request, McpSettings settings)
        {
            if (string.IsNullOrEmpty(settings.AuthToken)) return true;
            var supplied = request.Headers["X-MCP-Token"];
            return supplied != null && string.Equals(supplied, settings.AuthToken, StringComparison.Ordinal);
        }

        private static object ReadId(JsonElement idEl)
        {
            switch (idEl.ValueKind)
            {
                case JsonValueKind.Number: return idEl.TryGetInt64(out var l) ? (object)l : idEl.GetDouble();
                case JsonValueKind.String: return idEl.GetString();
                default: return null;
            }
        }

        private static Dictionary<string, object> ToRpc(McpResponse r)
        {
            var dict = new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["id"] = r.Id };
            if (r.Success) dict["result"] = r.Result;
            else dict["error"] = new Dictionary<string, object> { ["code"] = r.Error.Code, ["message"] = r.Error.Message, ["data"] = r.Error.Data };

            var meta = new Dictionary<string, object> { ["durationMs"] = r.DurationMs };
            if (r.Warnings != null && r.Warnings.Count > 0) meta["warnings"] = r.Warnings;
            dict["meta"] = meta;
            return dict;
        }

        private static Dictionary<string, object> RpcError(object id, int code, string message) =>
            ToRpc(McpResponse.Fail(id, code, message));

        private static async Task WriteJsonAsync(HttpListenerContext ctx, int status, object payload)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonCompat.Serialize(payload));
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            ctx.Response.OutputStream.Close();
        }
    }
}
