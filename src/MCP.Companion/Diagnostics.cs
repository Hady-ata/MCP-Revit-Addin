using System;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;

namespace MCP.Companion
{
    /// <summary>
    /// "diagnose" mode: repeats exactly what Claude Desktop does through the bridge (same exe, same HTTP
    /// client) and prints one JSON line per step, so the add-in can show where a connection fails:
    ///
    ///   {"step":"initialize","ok":true,"ms":12,"detail":"revit-mcp 1.0.0, protocol 2025-06-18"}
    ///   {"step":"tools/list","ok":true,"ms":5,"detail":"49 tools"}
    ///   {"step":"tools/call","ok":false,"ms":50012,"detail":"Revit did not process the call within 50s ..."}
    ///
    /// The tools/call step runs get_document_info, which needs Revit's main thread – the part that fails
    /// when Revit is blocked (modal dialog, edit mode) or does not process external events.
    /// </summary>
    internal static class Diagnostics
    {
        public static async Task<int> RunAsync(string url)
        {
            var allOk = true;
            using (var client = new McpHttpClient(url))
            {
                allOk &= await StepAsync("initialize", async () =>
                {
                    var r = await client.CallAsync("initialize", new
                    {
                        protocolVersion = "2025-06-18",
                        capabilities = new { },
                        clientInfo = new { name = "MCP connection test", version = "1.0" }
                    }).ConfigureAwait(false);
                    await client.NotifyAsync("notifications/initialized").ConfigureAwait(false);
                    var info = r.GetProperty("serverInfo");
                    return $"{info.GetProperty("name").GetString()} {info.GetProperty("version").GetString()}, protocol {r.GetProperty("protocolVersion").GetString()}";
                }).ConfigureAwait(false);

                if (allOk)
                {
                    allOk &= await StepAsync("tools/list", async () =>
                    {
                        var r = await client.CallAsync("tools/list", new { }).ConfigureAwait(false);
                        return $"{r.GetProperty("tools").GetArrayLength()} tools";
                    }).ConfigureAwait(false);
                }

                if (allOk)
                {
                    allOk &= await StepAsync("tools/call", async () =>
                    {
                        var r = await client.CallAsync("tools/call", new { name = "get_document_info", arguments = new { } }).ConfigureAwait(false);
                        var text = r.TryGetProperty("content", out var c) && c.GetArrayLength() > 0 && c[0].TryGetProperty("text", out var t)
                            ? t.GetString() : string.Empty;
                        if (r.TryGetProperty("isError", out var e) && e.ValueKind == JsonValueKind.True)
                            throw new McpCallException(text);
                        return Summarise(text);
                    }).ConfigureAwait(false);
                }
            }
            return allOk ? 0 : 3;
        }

        private static async Task<bool> StepAsync(string step, Func<Task<string>> action)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var detail = await action().ConfigureAwait(false);
                Emit(step, true, sw.ElapsedMilliseconds, detail);
                return true;
            }
            catch (Exception ex)
            {
                var message = ex is System.Net.Http.HttpRequestException
                    ? $"Cannot reach the endpoint ({ex.GetBaseException().Message}). Is Revit open with the MCP endpoint started?"
                    : ex.GetBaseException().Message;
                Emit(step, false, sw.ElapsedMilliseconds, message);
                return false;
            }
        }

        /// <summary>"Revit 2025 · Project.rvt · active view Level 1" from get_document_info.</summary>
        private static string Summarise(string text)
        {
            try
            {
                using (var doc = JsonDocument.Parse(text))
                {
                    var r = doc.RootElement.GetProperty("result");
                    var version = r.TryGetProperty("revitVersion", out var v) ? v.GetString() : "?";
                    if (!r.TryGetProperty("hasDocument", out var has) || has.ValueKind != JsonValueKind.True)
                        return $"Revit {version} answered on its main thread (no project open)";
                    var title = r.TryGetProperty("title", out var t) ? t.GetString() : "?";
                    return $"Revit {version} answered on its main thread · {title}";
                }
            }
            catch (Exception)
            {
                return "Revit answered";
            }
        }

        private static void Emit(string step, bool ok, long ms, string detail)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(new { step, ok, ms, detail }));
            Console.Out.Flush();
            StdioBridge.Log($"diagnose {step}: {(ok ? "OK" : "FAILED")} in {ms} ms – {detail}");
        }
    }
}
