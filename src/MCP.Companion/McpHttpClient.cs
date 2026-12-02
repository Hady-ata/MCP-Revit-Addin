using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MCP.Companion
{
    /// <summary>
    /// Minimal MCP client for the add-in's Streamable HTTP endpoint (JSON responses).
    /// Keeps the Mcp-Session-Id returned by initialize and sends X-MCP-Token when MCP_TOKEN is set.
    /// </summary>
    internal sealed class McpHttpClient : IDisposable
    {
        private readonly HttpClient _http;
        private readonly Uri _url;
        private readonly string _token;
        private string _sessionId;
        private int _nextId;

        public McpHttpClient(string url)
        {
            _url = new Uri(url);
            _token = Environment.GetEnvironmentVariable("MCP_TOKEN");
            // Never route localhost through a company proxy (system/WinINET proxy settings are ignored).
            // Revit may queue a call while busy; the add-in times out on its own (RequestTimeoutSeconds).
            _http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(10) };
        }

        public Uri Url => _url;

        /// <summary>Posts one raw JSON-RPC message. Returns the HTTP status and response body (empty for 202).</summary>
        public async Task<(int Status, string Body)> SendRawAsync(string json, CancellationToken ct = default)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Post, _url))
            {
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                if (!string.IsNullOrEmpty(_sessionId)) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
                if (!string.IsNullOrEmpty(_token)) request.Headers.TryAddWithoutValidation("X-MCP-Token", _token);

                using (var response = await _http.SendAsync(request, ct).ConfigureAwait(false))
                {
                    if (response.Headers.TryGetValues("Mcp-Session-Id", out var values))
                        foreach (var v in values) _sessionId = v;

                    var body = response.Content == null ? string.Empty : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    return ((int)response.StatusCode, body ?? string.Empty);
                }
            }
        }

        /// <summary>Calls an MCP method and returns its "result"; throws <see cref="McpCallException"/> on JSON-RPC errors.</summary>
        public async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken ct = default)
        {
            var id = Interlocked.Increment(ref _nextId);
            var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
            var (status, body) = await SendRawAsync(json, ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(body))
                throw new McpCallException($"Empty response from Revit (HTTP {status}).");

            using (var doc = JsonDocument.Parse(body))
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out var error))
                {
                    var message = error.TryGetProperty("message", out var m) ? m.GetString() : error.GetRawText();
                    throw new McpCallException(message);
                }
                if (!root.TryGetProperty("result", out var result))
                    throw new McpCallException($"Unexpected response from Revit (HTTP {status}).");
                return result.Clone();
            }
        }

        public async Task NotifyAsync(string method, CancellationToken ct = default)
        {
            var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", method });
            await SendRawAsync(json, ct).ConfigureAwait(false);
        }

        public void Dispose() => _http.Dispose();
    }

    internal sealed class McpCallException : Exception
    {
        public McpCallException(string message) : base(message)
        {
        }
    }
}
