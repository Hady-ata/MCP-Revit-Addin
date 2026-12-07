using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MCP.Companion
{
    /// <summary>
    /// stdio ↔ HTTP MCP bridge for clients that launch local MCP servers as processes (Claude Desktop).
    ///
    /// stdin : newline-delimited JSON-RPC messages from the client
    /// stdout: newline-delimited JSON-RPC responses (nothing for notifications) – ONLY protocol data
    /// stderr: diagnostics (Claude Desktop shows them in its MCP log)
    ///
    /// Two ways to run:
    ///   * with --url: every message goes to that one endpoint, unchanged;
    ///   * without:    the bridge is the front door for every Revit session on the computer. It answers
    ///                 list_revit_instances and select_revit_instance itself and sends the rest to the
    ///                 selected session (see <see cref="InstanceRouter"/>). It also keeps the last tool
    ///                 list, so a client that starts before Revit still sees the tools.
    /// </summary>
    internal static class StdioBridge
    {
        private const string ListInstances = "list_revit_instances";
        private const string SelectInstance = "select_revit_instance";

        private static readonly object WriteGate = new object();

        private static readonly string ToolCachePath =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MCP", "bridge-tools.json");

        public static async Task<int> RunAsync(string fixedUrl)
        {
            var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

            using (var router = new InstanceRouter())
            using (var fixedClient = fixedUrl == null ? null : new McpHttpClient(fixedUrl))
            {
                Log(fixedUrl == null ? "bridge started, routing between Revit sessions" : $"bridge started → {fixedUrl}");
                var pending = 0;
                string line;
                while ((line = await stdin.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var message = line;

                    Func<Task> handle = () => fixedClient != null
                        ? ForwardAsync(fixedClient, message, stdout, false)
                        : RouteAsync(router, message, stdout);

                    // The MCP lifecycle requires initialize (and the initialized notification) to complete
                    // before anything else, so those are handled inline.
                    if (IsInitializeOrNotification(message))
                    {
                        await handle().ConfigureAwait(false);
                        continue;
                    }

                    Interlocked.Increment(ref pending);

                    // Requests may overlap (get_job_result while a long call runs); Revit still runs them in order.
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await handle().ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            Log("unhandled: " + ex);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref pending);
                        }
                    });
                }

                // stdin closed (the client quit) – let in-flight calls finish briefly.
                for (var i = 0; i < 50 && Volatile.Read(ref pending) > 0; i++) await Task.Delay(100).ConfigureAwait(false);
                Log("bridge stopped");
            }
            return 0;
        }

        // ───────────────────────────── routing ─────────────────────────────

        private static async Task RouteAsync(InstanceRouter router, string message, StreamWriter stdout)
        {
            JsonObject root;
            try
            {
                root = JsonNode.Parse(message) as JsonObject;
            }
            catch (JsonException ex)
            {
                Write(stdout, ErrorJson(null, -32700, "Invalid JSON: " + ex.Message));
                return;
            }
            if (root == null)
            {
                Write(stdout, ErrorJson(null, -32600, "A JSON-RPC request object is expected."));
                return;
            }

            var id = root["id"];
            var hasId = id != null;
            var method = root["method"] is JsonValue m && m.TryGetValue<string>(out var name) ? name : null;

            if (method == null) return; // a response from the client: nothing to do

            if (method == "initialize")
            {
                router.InitializeMessage = message;
                var target = router.Any();
                if (target != null)
                {
                    var client = await router.ClientForAsync(target, greet: false).ConfigureAwait(false);
                    if (await ForwardAsync(client, message, stdout, false, quiet: true).ConfigureAwait(false))
                    {
                        router.MarkGreeted(target);
                        return;
                    }
                }
                Write(stdout, ResultJson(id, OfflineInitialize(root)));
                return;
            }

            if (!hasId)
            {
                // Notification: pass it on when a session is there; there is nobody to tell otherwise.
                var target = router.Any();
                if (target == null) return;
                try
                {
                    var client = await router.ClientForAsync(target, greet: false).ConfigureAwait(false);
                    await client.SendRawAsync(message).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
                {
                    Log("notification not delivered: " + ex.Message);
                }
                return;
            }

            switch (method)
            {
                case "ping":
                    Write(stdout, ResultJson(id, new JsonObject()));
                    return;

                case "tools/list":
                    await ListToolsAsync(router, message, id, stdout).ConfigureAwait(false);
                    return;

                case "tools/call":
                    await CallToolAsync(router, root, message, id, stdout).ConfigureAwait(false);
                    return;
            }

            // Everything else (prompts/list, resources/list, ...) is the same in every session.
            var any = router.Any();
            if (any != null)
            {
                var client = await router.ClientForAsync(any, greet: true).ConfigureAwait(false);
                if (await ForwardAsync(client, message, stdout, false, quiet: true).ConfigureAwait(false)) return;
            }

            switch (method)
            {
                case "prompts/list": Write(stdout, ResultJson(id, new JsonObject { ["prompts"] = new JsonArray() })); break;
                case "resources/list": Write(stdout, ResultJson(id, new JsonObject { ["resources"] = new JsonArray() })); break;
                case "resources/templates/list": Write(stdout, ResultJson(id, new JsonObject { ["resourceTemplates"] = new JsonArray() })); break;
                default: Write(stdout, ErrorJson(id, -32000, InstanceRouter.NotReachable)); break;
            }
        }

        private static async Task ListToolsAsync(InstanceRouter router, string message, JsonNode id, StreamWriter stdout)
        {
            var target = router.Any();
            if (target != null)
            {
                try
                {
                    var client = await router.ClientForAsync(target, greet: true).ConfigureAwait(false);
                    var (_, body) = await client.SendRawAsync(message).ConfigureAwait(false);
                    if (JsonNode.Parse(body) is JsonObject answer && answer["result"] is JsonObject result)
                    {
                        SaveToolCache(result);
                        Write(stdout, answer.ToJsonString());
                        return;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException || ex is JsonException)
                {
                    Log("tools/list failed, using the saved list: " + ex.Message);
                }
            }

            Write(stdout, ResultJson(id, LoadToolCache() ?? OfflineTools()));
        }

        private static async Task CallToolAsync(InstanceRouter router, JsonObject root, string message, JsonNode id, StreamWriter stdout)
        {
            var parameters = root["params"] as JsonObject;
            var tool = parameters?["name"] is JsonValue n && n.TryGetValue<string>(out var toolName) ? toolName : null;

            if (tool == ListInstances)
            {
                var all = await router.DescribeAllAsync().ConfigureAwait(false);
                Write(stdout, ResultJson(id, ToolResult(all.ToJsonString(), false)));
                return;
            }

            if (tool == SelectInstance)
            {
                var pidNode = (parameters?["arguments"] as JsonObject)?["pid"] as JsonValue;
                if (pidNode == null || !pidNode.TryGetValue<int>(out var pid))
                {
                    Write(stdout, ResultJson(id, ToolResult("select_revit_instance requires 'pid' (from list_revit_instances).", true)));
                    return;
                }

                if (!router.Select(pid, out var chosen))
                {
                    Write(stdout, ResultJson(id, ToolResult(
                        $"No Revit session with pid {pid} has the MCP connection started. Call list_revit_instances.", true)));
                    return;
                }

                var selected = new JsonObject { ["selected"] = chosen.Pid, ["revitVersion"] = chosen.RevitVersion, ["port"] = chosen.Port };
                Write(stdout, ResultJson(id, ToolResult(selected.ToJsonString(), false)));
                return;
            }

            var target = router.Resolve(out var error);
            if (target == null)
            {
                Write(stdout, ResultJson(id, ToolResult(error, true)));
                return;
            }

            var client = await router.ClientForAsync(target, greet: true).ConfigureAwait(false);
            await ForwardAsync(client, message, stdout, toolCall: true).ConfigureAwait(false);
        }

        // ───────────────────────────── offline answers ─────────────────────────────

        private static JsonObject OfflineInitialize(JsonObject request)
        {
            var version = (request["params"] as JsonObject)?["protocolVersion"] is JsonValue v && v.TryGetValue<string>(out var asked)
                ? asked : "2025-06-18";
            return new JsonObject
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                ["serverInfo"] = new JsonObject
                {
                    ["name"] = "revit-mcp",
                    ["title"] = "ATA MCP for Revit",
                    ["version"] = typeof(StdioBridge).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"
                },
                ["instructions"] =
                    "No Revit session has the MCP connection started yet. Ask the user to open Revit and start it " +
                    "(BIM Tools tab → AI → MCP Start / Stop), then call list_revit_instances."
            };
        }

        /// <summary>Used only when Revit has never been reached from this computer, so no list was saved.</summary>
        private static JsonObject OfflineTools() => new JsonObject
        {
            ["tools"] = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = ListInstances,
                    ["description"] = "Lists the Revit sessions on this computer that have the MCP connection started. " +
                                      "The other tools appear once a session is running and the client reconnects.",
                    ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                    ["annotations"] = new JsonObject { ["readOnlyHint"] = true }
                }
            }
        };

        private static void SaveToolCache(JsonObject result)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ToolCachePath));
                File.WriteAllText(ToolCachePath, result.ToJsonString());
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log("tool list not saved: " + ex.Message);
            }
        }

        private static JsonObject LoadToolCache()
        {
            try
            {
                return File.Exists(ToolCachePath) ? JsonNode.Parse(File.ReadAllText(ToolCachePath)) as JsonObject : null;
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        // ───────────────────────────── plumbing ─────────────────────────────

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

        /// <summary>
        /// Sends one message to a session and writes its answer. Returns false when the session could not
        /// be reached; with <paramref name="quiet"/> nothing is written in that case, so the caller can
        /// answer another way.
        /// </summary>
        private static async Task<bool> ForwardAsync(McpHttpClient client, string message, StreamWriter stdout, bool toolCall, bool quiet = false)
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
                Write(stdout, ErrorJsonFor(null, -32700, "Invalid JSON: " + ex.Message));
                return true;
            }

            try
            {
                var (status, body) = await client.SendRawAsync(message).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(body))
                {
                    if (hasId) Write(stdout, ErrorJsonFor(id, -32603, $"Revit returned HTTP {status} without a body."));
                    return true;
                }

                // Re-serialise compactly so the response is exactly one line.
                using (var doc = JsonDocument.Parse(body))
                    Write(stdout, JsonSerializer.Serialize(doc.RootElement));
                return true;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException || ex is JsonException)
            {
                Log($"forward to {client.Url} failed: {ex.Message}");
                if (quiet || !hasId) return false;

                var text = $"{InstanceRouter.NotReachable} ({client.Url}: {ex.Message})";
                if (toolCall)
                    Write(stdout, JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result = new { content = new[] { new { type = "text", text } }, isError = true } }));
                else
                    Write(stdout, ErrorJsonFor(id, -32000, text));
                return false;
            }
        }

        private static JsonObject ToolResult(string text, bool isError) => new JsonObject
        {
            ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } },
            ["isError"] = isError
        };

        private static string ResultJson(JsonNode id, JsonObject result) =>
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result }.ToJsonString();

        private static string ErrorJson(JsonNode id, int code, string message) =>
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
            }.ToJsonString();

        private static string ErrorJsonFor(JsonElement? id, int code, string message) =>
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id.HasValue ? (object)id.Value : null, error = new { code, message } });

        private static void Write(StreamWriter stdout, string line)
        {
            lock (WriteGate) stdout.WriteLine(line);
        }

        internal static void Log(string message) => Console.Error.WriteLine($"[MCP.Companion] {message}");
    }
}
