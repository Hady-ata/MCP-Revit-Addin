using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MCP.Core.Compat;
using MCP.Core;

namespace MCP.Core.Server
{
    /// <summary>
    /// Local transport: a JSON-RPC 2.0 endpoint on http://localhost:PORT/mcp/ (loopback only) that speaks
    /// two dialects on the same URL:
    ///
    ///   * MCP (Model Context Protocol, Streamable HTTP with JSON responses) – initialize, tools/list,
    ///     tools/call ... – used by Claude Code directly, by Claude Desktop through MCP.Companion.exe
    ///     (stdio bridge) and by the in-Revit chat companion. See <see cref="McpProtocolHandler"/>.
    ///   * Direct commands – {"method":"create_wall","params":{...}} – for scripts and tests.
    ///
    ///   POST /mcp/        JSON-RPC request, notification or batch (array)
    ///   GET  /mcp/health  {"status":"ok", ...}
    ///   GET  /mcp/        405 (this server does not open server-initiated SSE streams)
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
        private readonly McpProtocolHandler _mcp;
        private readonly object _gate = new object();
        private HttpListener _listener;
        private CancellationTokenSource _cts;
        private int _port;

        public LocalHttpRequestSource(RequestQueue queue, Func<McpSettings> settings, CommandRegistry registry, McpClientTracker clients)
        {
            _queue = queue ?? throw new ArgumentNullException(nameof(queue));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _mcp = new McpProtocolHandler(queue, registry ?? throw new ArgumentNullException(nameof(registry)), settings, clients, () => Port);
        }

        public bool IsRunning
        {
            get { lock (_gate) return _listener != null && _listener.IsListening; }
        }

        /// <summary>The port in use, which is not the configured one when another Revit session holds that.</summary>
        public int Port => _port == 0 ? _settings().Port : _port;

        public string Endpoint => $"http://localhost:{Port}/mcp/";

        /// <summary>How many ports above the configured one are tried when it is taken.</summary>
        private const int PortAttempts = 20;

        public void Start()
        {
            lock (_gate)
            {
                if (_listener != null && _listener.IsListening) return;

                // Each Revit session needs its own port. The first session takes the configured one; a
                // session that finds it taken moves up until one is free, and tells the others where it
                // is through its instance file.
                var first = _settings().Port;
                HttpListener listener = null;
                HttpListenerException taken = null;
                for (var port = first; port < first + PortAttempts && port <= 65535; port++)
                {
                    var candidate = new HttpListener();
                    // "localhost" (not "+" or "*") → no URL ACL / admin rights needed, and only loopback
                    // connections are accepted.
                    candidate.Prefixes.Add($"http://localhost:{port}/mcp/");
                    candidate.Prefixes.Add($"http://localhost:{port}/sandbox/");
                    try
                    {
                        candidate.Start();
                        listener = candidate;
                        _port = port;
                        break;
                    }
                    catch (HttpListenerException ex)
                    {
                        taken = ex;
                        candidate.Close();
                    }
                }

                if (listener == null)
                {
                    _port = 0;
                    throw new InvalidOperationException(
                        $"No free port between {first} and {first + PortAttempts - 1} for the MCP endpoint. " +
                        "Close Revit sessions that are no longer needed, or change Port in %AppData%\\MCP\\settings.json.", taken);
                }

                if (_port != first)
                    Logger.Info($"Port {first} is used by another session; this session listens on {_port}.");
                InstanceRegistry.Register(_port);
                Sandbox.SandboxServer.BaseUrl = $"http://localhost:{_port}/sandbox/";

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
                    InstanceRegistry.Unregister();
                    Sandbox.SandboxServer.BaseUrl = null;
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

        /// <summary>HTTP reply: status, optional JSON body, optional extra headers.</summary>
        private sealed class Reply
        {
            public int Status = 200;
            public object Body;
            public readonly Dictionary<string, string> Headers = new Dictionary<string, string>();
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            try
            {
                var settings = _settings();

                // DNS-rebinding protection required by the MCP spec: browsers send Origin, MCP clients don't.
                if (!IsAllowedOrigin(ctx.Request.Headers["Origin"]))
                {
                    await WriteAsync(ctx, new Reply { Status = 403, Body = RpcError(null, McpErrorCodes.Unauthorized, "Origin not allowed.") }).ConfigureAwait(false);
                    return;
                }

                // The sandbox viewer is a page in the user's browser, which cannot send the token header. It is
                // loopback only, reads the sandbox scene and nothing of the model, and changes nothing.
                if (Sandbox.SandboxServer.Owns(ctx.Request.Url.AbsolutePath))
                {
                    await Sandbox.SandboxServer.HandleAsync(ctx).ConfigureAwait(false);
                    return;
                }

                if (!IsAuthorised(ctx.Request, settings))
                {
                    await WriteAsync(ctx, new Reply { Status = 401, Body = RpcError(null, McpErrorCodes.Unauthorized, "Missing or invalid X-MCP-Token header.") }).ConfigureAwait(false);
                    return;
                }

                var path = ctx.Request.Url.AbsolutePath.TrimEnd('/').ToLowerInvariant();

                if (ctx.Request.HttpMethod == "GET" && path.EndsWith("/health"))
                {
                    await WriteAsync(ctx, new Reply
                    {
                        Body = new Dictionary<string, object>
                        {
                            ["status"] = "ok",
                            ["revit"] = RevitCompat.CompiledForRevit,
                            ["runtime"] = RevitCompat.RuntimeDescription,
                            ["pending"] = _queue.PendingCount,
                            ["instance"] = SessionState.Describe(Port, selected: false),
                            ["mcpProtocol"] = McpProtocolHandler.LatestProtocolVersion
                        }
                    }).ConfigureAwait(false);
                    return;
                }

                if (ctx.Request.HttpMethod == "DELETE")
                {
                    // MCP session termination – sessions hold no server state, so just acknowledge.
                    await WriteAsync(ctx, new Reply { Status = 200 }).ConfigureAwait(false);
                    return;
                }

                if (ctx.Request.HttpMethod != "POST")
                {
                    var reply = new Reply { Status = 405, Body = RpcError(null, McpErrorCodes.InvalidRequest, "Use POST with a JSON-RPC body.") };
                    reply.Headers["Allow"] = "POST, DELETE";
                    await WriteAsync(ctx, reply).ConfigureAwait(false);
                    return;
                }

                if (ctx.Request.ContentLength64 > MaxBodyBytes)
                {
                    await WriteAsync(ctx, new Reply { Status = 413, Body = RpcError(null, McpErrorCodes.InvalidRequest, "Request body too large.") }).ConfigureAwait(false);
                    return;
                }

                string body;
                using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                    body = await reader.ReadToEndAsync().ConfigureAwait(false);

                await WriteAsync(ctx, await ProcessBodyAsync(body, settings).ConfigureAwait(false)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Error("HTTP request handling failed.", ex);
                try
                {
                    await WriteAsync(ctx, new Reply { Status = 500, Body = RpcError(null, McpErrorCodes.InternalError, ex.Message) }).ConfigureAwait(false);
                }
                catch
                {
                    // client went away – nothing else to do
                }
            }
        }

        private async Task<Reply> ProcessBodyAsync(string body, McpSettings settings)
        {
            JsonElement root;
            try
            {
                root = JsonCompat.Parse(body);
            }
            catch (JsonException ex)
            {
                return new Reply { Status = 400, Body = RpcError(null, McpErrorCodes.ParseError, "Invalid JSON: " + ex.Message) };
            }

            var reply = new Reply();

            // JSON-RPC batch (allowed by MCP 2025-03-26 clients): process each, answer the non-notifications.
            if (root.ValueKind == JsonValueKind.Array)
            {
                var answers = new List<object>();
                foreach (var item in root.EnumerateArray())
                {
                    var answer = await ProcessMessageAsync(item, settings, reply).ConfigureAwait(false);
                    if (answer != null) answers.Add(answer);
                }
                if (answers.Count == 0) reply.Status = 202;
                else reply.Body = answers;
                return reply;
            }

            var single = await ProcessMessageAsync(root, settings, reply).ConfigureAwait(false);
            if (single == null) reply.Status = 202; // notification: accepted, no body
            else reply.Body = single;
            return reply;
        }

        /// <summary>Handles one JSON-RPC message; returns null for notifications.</summary>
        private async Task<object> ProcessMessageAsync(JsonElement root, McpSettings settings, Reply reply)
        {
            if (root.ValueKind != JsonValueKind.Object)
                return RpcError(null, McpErrorCodes.InvalidRequest, "Body must be a JSON-RPC request object.");

            object id = null;
            var hasId = root.TryGetProperty("id", out var idEl);
            if (hasId) id = ReadId(idEl);

            // Accept both "method" (JSON-RPC) and "command" (friendlier alias).
            string method = null;
            if (root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String) method = m.GetString();
            else if (root.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String) method = c.GetString();

            if (string.IsNullOrWhiteSpace(method))
            {
                // A JSON-RPC response sent by a client (e.g. to a server request) – nothing to do.
                if (root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _)) return null;
                return RpcError(id, McpErrorCodes.InvalidRequest, "Missing 'method'.");
            }

            root.TryGetProperty("params", out var parameters);
            if (parameters.ValueKind != JsonValueKind.Undefined && parameters.ValueKind != JsonValueKind.Object &&
                parameters.ValueKind != JsonValueKind.Null)
                return RpcError(id, McpErrorCodes.InvalidParams, "'params' must be an object.");

            // ── MCP protocol ──
            if (McpProtocolHandler.IsProtocolMethod(method))
            {
                return await _mcp.HandleAsync(method, id, !hasId, parameters.ValueKind == JsonValueKind.Object ? parameters : default,
                    session => reply.Headers["Mcp-Session-Id"] = session).ConfigureAwait(false);
            }

            // ── Direct command call ──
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

        private static bool IsAllowedOrigin(string origin)
        {
            if (string.IsNullOrEmpty(origin) || origin == "null") return true;
            return Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
                   (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));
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

        private static async Task WriteAsync(HttpListenerContext ctx, Reply reply)
        {
            ctx.Response.StatusCode = reply.Status;
            foreach (var header in reply.Headers) ctx.Response.Headers[header.Key] = header.Value;

            if (reply.Body == null)
            {
                ctx.Response.ContentLength64 = 0;
                ctx.Response.OutputStream.Close();
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(JsonCompat.Serialize(reply.Body));
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            ctx.Response.OutputStream.Close();
        }
    }
}
