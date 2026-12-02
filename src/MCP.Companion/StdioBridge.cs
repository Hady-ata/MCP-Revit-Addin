using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MCP.Companion
{
    /// <summary>
    /// stdio ↔ HTTP MCP bridge for Claude Desktop (which launches local MCP servers as processes).
    ///
    /// stdin : newline-delimited JSON-RPC messages from Claude Desktop
    /// stdout: newline-delimited JSON-RPC responses (nothing for notifications) – ONLY protocol data
    /// stderr: diagnostics (Claude Desktop shows them in its MCP log)
    /// </summary>
    internal static class StdioBridge
    {
        private static readonly object WriteGate = new object();

        public static async Task<int> RunAsync(string url)
        {
            var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

            using (var client = new McpHttpClient(url))
            {
                Log($"bridge started → {url}");
                var pending = 0;
                string line;
                while ((line = await stdin.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var message = line;

                    // The MCP lifecycle requires initialize (and the initialized notification) to complete
                    // before anything else; initialize also yields the session id – so forward those inline.
                    if (IsInitializeOrNotification(message))
                    {
                        await ForwardAsync(client, message, stdout, url).ConfigureAwait(false);
                        continue;
                    }

                    Interlocked.Increment(ref pending);

                    // Requests may overlap (e.g. tools/list while a long tools/call runs); Revit still runs them in order.
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await ForwardAsync(client, message, stdout, url).ConfigureAwait(false);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref pending);
                        }
                    });
                }

                // stdin closed (Claude Desktop quit) – let in-flight calls finish briefly.
                for (var i = 0; i < 50 && Volatile.Read(ref pending) > 0; i++) await Task.Delay(100).ConfigureAwait(false);
                Log("bridge stopped");
            }
            return 0;
        }

        private static bool IsInitializeOrNotification(string message)
        {
            try
            {
                using (var doc = JsonDocument.Parse(message))
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("method", out var m)) return false;
                    return !root.TryGetProperty("id", out _) || (m.ValueKind == JsonValueKind.String && m.GetString() == "initialize");
                }
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static async Task ForwardAsync(McpHttpClient client, string message, StreamWriter stdout, string url)
        {
            JsonElement id = default;
            var hasId = false;
            try
            {
                using (var doc = JsonDocument.Parse(message))
                {
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("id", out var idEl))
                    {
                        id = idEl.Clone();
                        hasId = true;
                    }
                }
            }
            catch (JsonException ex)
            {
                Write(stdout, ErrorJson(null, -32700, "Invalid JSON: " + ex.Message));
                return;
            }

            var method = MethodOf(message);
            var started = DateTime.UtcNow;
            try
            {
                var (status, body) = await client.SendRawAsync(message).ConfigureAwait(false);
                Log($"{method} → HTTP {status} in {(DateTime.UtcNow - started).TotalMilliseconds:0} ms{ErrorSummary(body)}");
                if (string.IsNullOrWhiteSpace(body))
                {
                    if (hasId) Write(stdout, ErrorJson(id, -32603, $"Revit returned HTTP {status} without a body."));
                    return;
                }

                // Re-serialise compactly so the response is exactly one line.
                using (var doc = JsonDocument.Parse(body))
                    Write(stdout, JsonSerializer.Serialize(doc.RootElement));
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException || ex is JsonException)
            {
                Log("forward failed: " + ex.Message);
                if (hasId)
                    Write(stdout, ErrorJson(id, -32000,
                        $"Cannot reach Revit at {url}. Open Revit with the MCP add-in and make sure the endpoint is started (MCP tab → Start). ({ex.Message})"));
            }
        }

        private static string MethodOf(string message)
        {
            try
            {
                using (var doc = JsonDocument.Parse(message))
                {
                    var root = doc.RootElement;
                    var method = root.TryGetProperty("method", out var m) ? m.GetString() : "(response)";
                    if (method == "tools/call" && root.TryGetProperty("params", out var p) && p.TryGetProperty("name", out var n))
                        method += " " + n.GetString();
                    return method;
                }
            }
            catch (Exception)
            {
                return "(unparsed)";
            }
        }

        /// <summary>Short error note for the log ("isError" tool results and JSON-RPC errors).</summary>
        private static string ErrorSummary(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return string.Empty;
            try
            {
                using (var doc = JsonDocument.Parse(body))
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) return string.Empty;
                    if (root.TryGetProperty("error", out var e) && e.TryGetProperty("message", out var em))
                        return " – error: " + em.GetString();
                    if (root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Object &&
                        r.TryGetProperty("isError", out var ie) && ie.ValueKind == JsonValueKind.True &&
                        r.TryGetProperty("content", out var c) && c.GetArrayLength() > 0 && c[0].TryGetProperty("text", out var t))
                    {
                        var text = t.GetString() ?? string.Empty;
                        return " – tool error: " + (text.Length > 300 ? text.Substring(0, 300) + "…" : text);
                    }
                }
            }
            catch (Exception)
            {
                // ignore
            }
            return string.Empty;
        }

        private static string ErrorJson(JsonElement? id, int code, string message) =>
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id.HasValue ? (object)id.Value : null, error = new { code, message } });

        private static void Write(StreamWriter stdout, string line)
        {
            lock (WriteGate) stdout.WriteLine(line);
        }

        /// <summary>stderr (Claude Desktop's mcp-server-revit.log) + %AppData%\MCP\logs\companion-YYYYMMDD.log.</summary>
        internal static void Log(string message)
        {
            Console.Error.WriteLine($"[MCP.Companion] {message}");
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MCP", "logs");
                Directory.CreateDirectory(dir);
                lock (WriteGate)
                    File.AppendAllText(Path.Combine(dir, $"companion-{DateTime.Now:yyyyMMdd}.log"),
                        $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [pid {System.Diagnostics.Process.GetCurrentProcess().Id}] {message}{Environment.NewLine}");
            }
            catch (Exception)
            {
                // logging must never break the bridge
            }
        }
    }
}
