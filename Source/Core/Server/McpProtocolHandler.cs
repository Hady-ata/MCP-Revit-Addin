using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MCP.Compat;
using MCP.Core;

namespace MCP.Transport
{
    /// <summary>
    /// Model Context Protocol (MCP) server logic for the Streamable HTTP transport.
    ///
    /// Lets standard MCP clients – Claude Code (HTTP), Claude Desktop (through MCP.Companion.exe as a
    /// stdio bridge) and the in-Revit chat companion – discover and call every Revit command:
    ///
    ///   initialize            → protocol version negotiation, server info, tools capability
    ///   notifications/*       → accepted (HTTP 202, no body)
    ///   ping                  → {}
    ///   tools/list            → <see cref="McpToolCatalog"/>
    ///   tools/call            → RequestQueue (ExternalEvent → Revit main thread, one undo step)
    ///   resources/list, prompts/list → empty lists (some clients probe them)
    ///
    /// No Revit API is used here; tool calls go through the same queue as every other request.
    /// </summary>
    internal sealed class McpProtocolHandler
    {
        public const string LatestProtocolVersion = "2025-06-18";
        private static readonly string[] SupportedVersions = { "2025-06-18", "2025-03-26", "2024-11-05" };

        private readonly RequestQueue _queue;
        private readonly CommandRegistry _registry;
        private readonly Func<McpSettings> _settings;
        private readonly McpClientTracker _clients;

        public McpProtocolHandler(RequestQueue queue, CommandRegistry registry, Func<McpSettings> settings, McpClientTracker clients)
        {
            _queue = queue;
            _registry = registry;
            _settings = settings;
            _clients = clients;
        }

        public static bool IsProtocolMethod(string method) =>
            method == "initialize" || method == "ping" ||
            method.StartsWith("notifications/", StringComparison.Ordinal) ||
            method.StartsWith("tools/", StringComparison.Ordinal) ||
            method.StartsWith("resources/", StringComparison.Ordinal) ||
            method.StartsWith("prompts/", StringComparison.Ordinal);

        /// <summary>
        /// Handles one MCP message. Returns null for notifications (no response body), otherwise a
        /// JSON-RPC response object. <paramref name="sessionId"/> is set when a session starts.
        /// </summary>
        public async Task<object> HandleAsync(string method, object id, bool isNotification, JsonElement parameters, Action<string> sessionId)
        {
            _clients?.Touch();
            if (isNotification) return null;

            try
            {
                switch (method)
                {
                    case "initialize":
                        sessionId?.Invoke(Guid.NewGuid().ToString("N"));
                        return Result(id, Initialize(parameters));

                    case "ping":
                        return Result(id, new Dictionary<string, object>());

                    case "tools/list":
                        return Result(id, new Dictionary<string, object> { ["tools"] = McpToolCatalog.Build(_registry) });

                    case "tools/call":
                        return Result(id, await CallToolAsync(parameters).ConfigureAwait(false));

                    case "resources/list":
                        return Result(id, new Dictionary<string, object> { ["resources"] = new object[0] });

                    case "resources/templates/list":
                        return Result(id, new Dictionary<string, object> { ["resourceTemplates"] = new object[0] });

                    case "prompts/list":
                        return Result(id, new Dictionary<string, object> { ["prompts"] = new object[0] });

                    default:
                        return Error(id, McpErrorCodes.MethodNotFound, $"Method '{method}' is not supported.");
                }
            }
            catch (McpException ex)
            {
                return Error(id, ex.Code, ex.Message);
            }
        }

        private Dictionary<string, object> Initialize(JsonElement p)
        {
            var requested = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("protocolVersion", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;
            var version = SupportedVersions.Contains(requested) ? requested : LatestProtocolVersion;

            string clientName = null, clientVersion = null;
            if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("clientInfo", out var info) && info.ValueKind == JsonValueKind.Object)
            {
                if (info.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) clientName = n.GetString();
                if (info.TryGetProperty("version", out var cv) && cv.ValueKind == JsonValueKind.String) clientVersion = cv.GetString();
            }
            _clients?.Initialized(clientName, clientVersion, version);
            Logger.Info($"MCP client initialised: {clientName} {clientVersion} (protocol {version}).");

            return new Dictionary<string, object>
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new Dictionary<string, object>
                {
                    ["tools"] = new Dictionary<string, object> { ["listChanged"] = false }
                },
                ["serverInfo"] = new Dictionary<string, object>
                {
                    ["name"] = "revit-mcp",
                    ["title"] = "ATA MCP for Revit",
                    ["version"] = typeof(McpProtocolHandler).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"
                },
                ["instructions"] =
                    $"Tools operate on the Revit {RevitCompat.CompiledForRevit} model that is open on the user's machine. " +
                    "Lengths and points default to millimetres (pass \"units\" to change). Inspect with get_document_info, " +
                    "get_levels, get_types and get_elements before modifying. Every modifying call is one undo step in Revit; " +
                    "use the batch tool to group several steps into one undo step."
            };
        }

        private async Task<Dictionary<string, object>> CallToolAsync(JsonElement p)
        {
            if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                throw McpException.InvalidParams("tools/call requires 'name'.");

            var name = nameEl.GetString();
            if (!McpToolCatalog.IsTool(_registry, name))
                throw McpException.InvalidParams($"Unknown tool '{name}'.");

            p.TryGetProperty("arguments", out var args);
            if (args.ValueKind != JsonValueKind.Object) args = default;

            var request = new McpRequest(name, args, null, "mcp:" + (_clients?.Current?.Name ?? "client"));
            var timeoutSeconds = _settings().RequestTimeoutSeconds;
            var work = _queue.SubmitAsync(request);
            var finished = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds))).ConfigureAwait(false);
            if (finished != work)
            {
                request.Cancel("Timed out waiting for Revit.");
                return ToolError($"Revit did not process the call within {timeoutSeconds}s. A modal dialog or edit mode may be open in Revit.");
            }

            var response = await work.ConfigureAwait(false);
            if (!response.Success)
            {
                var text = $"Error {response.Error.Code}: {response.Error.Message}";
                if (response.Error.Data != null) text += "\n" + JsonCompat.Serialize(response.Error.Data);
                return ToolError(text);
            }

            return ToolSuccess(response);
        }

        /// <summary>Text block with the JSON result; image results (export_view_image base64) become image blocks.</summary>
        private static Dictionary<string, object> ToolSuccess(McpResponse response)
        {
            var content = new List<object>();
            var node = JsonNode.Parse(JsonCompat.Serialize(response.Result ?? new Dictionary<string, object>()));

            if (node is JsonObject obj && obj["files"] is JsonArray files)
            {
                foreach (var file in files.OfType<JsonObject>())
                {
                    var data = file["base64"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(data)) continue;
                    content.Add(new Dictionary<string, object>
                    {
                        ["type"] = "image",
                        ["data"] = data,
                        ["mimeType"] = file["mimeType"]?.GetValue<string>() ?? "image/png"
                    });
                    file.Remove("base64"); // keep the text block small
                }
            }

            var payload = new JsonObject { ["result"] = node };
            if (response.Warnings != null && response.Warnings.Count > 0)
                payload["warnings"] = JsonNode.Parse(JsonCompat.Serialize(response.Warnings));

            content.Insert(0, new Dictionary<string, object> { ["type"] = "text", ["text"] = payload.ToJsonString() });
            return new Dictionary<string, object> { ["content"] = content, ["isError"] = false };
        }

        private static Dictionary<string, object> ToolError(string message) => new Dictionary<string, object>
        {
            ["content"] = new object[] { new Dictionary<string, object> { ["type"] = "text", ["text"] = message } },
            ["isError"] = true
        };

        private static Dictionary<string, object> Result(object id, object result) =>
            new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

        internal static Dictionary<string, object> Error(object id, int code, string message) =>
            new Dictionary<string, object>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["error"] = new Dictionary<string, object> { ["code"] = code, ["message"] = message }
            };
    }
}
