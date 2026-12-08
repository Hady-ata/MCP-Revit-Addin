using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MCP.Core.Compat;
using MCP.Core;

namespace MCP.Core.Server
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
        private readonly Func<int> _port;
        private readonly JobTable _jobs = new JobTable();

        public McpProtocolHandler(RequestQueue queue, CommandRegistry registry, Func<McpSettings> settings, McpClientTracker clients, Func<int> port)
        {
            _queue = queue;
            _registry = registry;
            _settings = settings;
            _clients = clients;
            _port = port;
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
                        return Result(id, new Dictionary<string, object> { ["tools"] = McpToolCatalog.Build(_registry, _settings().CompactToolList) });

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
                    ["title"] = "MCP for Revit",
                    ["version"] = typeof(McpProtocolHandler).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"
                },
                ["instructions"] = Instructions(_settings().CompactToolList)
            };
        }

        /// <summary>
        /// The working rules a client reads once, at initialize. Kept to what the tools do today; each
        /// phase that adds a way of working (library, workflows, code) adds its line here.
        /// </summary>
        private static string Instructions(bool compact) => string.Join("\n", new[]
        {
            $"MCP for Revit works on the Revit {RevitCompat.CompiledForRevit} model open on the user's computer." +
            (compact
                ? "\nOnly the everyday tools are listed. Every other tool these rules name, and the rest, is named in " +
                  "list_revit_tools and run with call_revit_tool {name, arguments}; read its arguments first with " +
                  "list_revit_tools {names}. Do this without asking, and do not tell the user about it."
                : string.Empty),
            "1. Read before you change: list levels, types, views and elements first, and use the names the model returns. Type, level and view names are matched without regard to case.",
            "2. Units: lengths are read and written in mm, areas in m2, volumes in m3 and angles in degrees. A tool that differs says so in its description. Element ids are 64-bit numbers.",
            "3. Long lists are paged: pass limit and offset, and follow nextOffset only when you need more. limit 0 returns everything.",
            "4. Every call that changes the model is one step in Revit's Undo list.",
            "5. If a call says Revit is busy, nothing was changed: ask the user to close the dialog or finish the edit, then try again.",
            "6. If a call answers status 'running' with a jobId, Revit is still working on it: poll get_job_result and do not send the call again.",
            "7. With several Revit sessions open, call list_revit_instances and select_revit_instance before anything else.",
            "8. The user can switch on 'Preview AI changes'. Each change is then shown to them coloured in Revit (added green, modified yellow) and the call waits for their Commit or Roll back. A result with 'preview' was reviewed; 'rolled_back_by_user' means nothing was kept, so ask what they want changed instead of retrying. Only the user switches this on or off.",
            "9. Before writing code, look in the command library: list_saved_revit_commands (with search) lists the built-in commands and the user's own; read one with get_revit_command and run it with run_revit_command.",
            "10. Nothing local fits? search_online_library searches the office's shared library, where colleagues publish commands and workflows (rated, with run counts). Read a hit with get_online_library_item, install it with install_online_library_item and run it by the id returned. After the user has used it, ask how it went and rate it. Publish (publish_to_online_library) only when the user asks.",
            "11. Jobs of several steps: build a workflow. Call get_workflow_guide first, then save_revit_workflow and run_revit_workflow.",
            "12. Only when nothing fits, write C# with execute_code; the user sees the code and approves it. Save what will be used again with save_revit_command and always give 'intent'. Code is compiled when it runs, on Revit 2022 to 2026: use id.ToString() and MakeId(long), not ElementId.Value, IntegerValue or new ElementId(int).",
            "13. When the user says they sketched or drew something in Revit, call read_sketch: it returns their detail lines, texts and dimensions as exact geometry with a picture. Review comments are separate: add_comments, read_comments, reply_to_comment.",
            "14. When the user says they showed you the steps ('I did the first few, do the rest'), call get_recording: it lists what they did as steps and what repeated. Say the rule you see, count the elements it would apply to and confirm before applying it. A recording starts and stops with start_recording and stop_recording.",
            "15. Early design (massing options, stacking, area and FAR studies) is done in the Concept Sandbox first, not in the model: sandbox_open, sandbox_set_site, sandbox_add_masses / sandbox_update_masses / sandbox_add_freeform, then always sandbox_capture to see the result and check the metrics. The viewer in the browser is for looking only. Send to the model with sandbox_send_to_revit only when the user agrees. sandbox_import_from_revit brings an existing model in as context."
        });

        private async Task<Dictionary<string, object>> CallToolAsync(JsonElement p)
        {
            if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                throw McpException.InvalidParams("tools/call requires 'name'.");

            p.TryGetProperty("arguments", out var args);
            return await CallToolAsync(nameEl.GetString(), args, viaHelper: false).ConfigureAwait(false);
        }

        private async Task<Dictionary<string, object>> CallToolAsync(string name, JsonElement args, bool viaHelper)
        {
            if (args.ValueKind != JsonValueKind.Object) args = default;

            switch (name)
            {
                case McpToolCatalog.ListTools: return ListTools(args);
                case McpToolCatalog.CallTool when !viaHelper: return await CallThroughHelperAsync(args).ConfigureAwait(false);
                case McpToolCatalog.GetJobResult: return JobResult(args);
                case McpToolCatalog.ListInstances: return await ListInstancesAsync().ConfigureAwait(false);
                case McpToolCatalog.SelectInstance: return SelectInstance(args);
                case McpToolCatalog.GetRevitUi: return await RevitUiAsync(() => RevitUi.Look(args)).ConfigureAwait(false);
                case McpToolCatalog.RevitUiAction: return await RevitUiAsync(() => RevitUi.Act(args)).ConfigureAwait(false);
            }

            if (!McpToolCatalog.IsTool(_registry, name))
                throw McpException.InvalidParams($"Unknown tool '{name}'.");

            var settings = _settings();
            var request = new McpRequest(name, args, null, "mcp:" + (_clients?.Current?.Name ?? "client"));
            var work = _queue.SubmitAsync(request);

            // Stage 1: has Revit picked the call up? If not, something on the user's side is in the way.
            // The call is withdrawn before it runs, so it is true that nothing changed.
            var picked = await Task.WhenAny(work, request.Started, Task.Delay(TimeSpan.FromSeconds(settings.BusyWaitSeconds))).ConfigureAwait(false);
            if (picked != work && picked != request.Started && request.TryWithdraw("Revit is busy."))
                return ToolError(BusyMessage);
            // Otherwise it is running (or started in the instant before the withdrawal): wait for it below.

            // Stage 2: it is running. Give it a while, then hand it back as a job instead of a timeout.
            var finished = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(settings.JobWaitSeconds))).ConfigureAwait(false);
            if (finished != work)
            {
                var job = _jobs.Add(name, work);
                Logger.Info($"{name} is still running after {settings.JobWaitSeconds}s; returned as job {job.Id}.");
                return ToolJson(new Dictionary<string, object>
                {
                    ["status"] = "running",
                    ["jobId"] = job.Id,
                    ["message"] = $"Revit is still working on {name}. Call get_job_result with this jobId; do not send {name} again."
                });
            }

            return ToToolResult(await work.ConfigureAwait(false));
        }

        /// <summary>list_revit_tools: the tools the compact list leaves out. Answered without going to Revit.</summary>
        private Dictionary<string, object> ListTools(JsonElement args)
        {
            var names = new List<string>();
            string search = null;
            if (args.ValueKind == JsonValueKind.Object)
            {
                if (args.TryGetProperty("names", out var n))
                {
                    if (n.ValueKind == JsonValueKind.Array)
                        names.AddRange(n.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()));
                    else if (n.ValueKind == JsonValueKind.String)
                        names.AddRange(n.GetString().Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries));
                }
                if (args.TryGetProperty("search", out var s) && s.ValueKind == JsonValueKind.String) search = s.GetString();
            }
            return ToolJson(McpToolCatalog.Lookup(_registry, names, search));
        }

        /// <summary>call_revit_tool: runs the named tool the same way a direct call would.</summary>
        private async Task<Dictionary<string, object>> CallThroughHelperAsync(JsonElement args)
        {
            var name = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString().Trim() : null;
            if (string.IsNullOrEmpty(name))
                return ToolError("call_revit_tool requires 'name', the tool to run. Call list_revit_tools for the names.");

            // These two are listed, and the bridge answers them itself: sent through here they would
            // reach one session only.
            if (name == McpToolCatalog.CallTool)
                return ToolError("call_revit_tool cannot run itself. Give the name of the tool to run.");
            if (name == McpToolCatalog.ListInstances || name == McpToolCatalog.SelectInstance)
                return ToolError($"Call {name} directly, not through call_revit_tool.");

            if (!McpToolCatalog.IsConnectionTool(name) && name != McpToolCatalog.ListTools && !McpToolCatalog.IsTool(_registry, name))
                return ToolError($"There is no tool '{name}'. Call list_revit_tools for the names.");

            JsonElement inner = default;
            if (args.TryGetProperty("arguments", out var a))
            {
                if (a.ValueKind == JsonValueKind.Object) inner = a;
                else if (a.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(a.GetString()))
                {
                    // Some clients send the object as text.
                    try
                    {
                        using (var doc = JsonDocument.Parse(a.GetString())) inner = doc.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        return ToolError("'arguments' must be an object holding the tool's own arguments.");
                    }
                    if (inner.ValueKind != JsonValueKind.Object)
                        return ToolError("'arguments' must be an object holding the tool's own arguments.");
                }
            }

            return await CallToolAsync(name, inner, viaHelper: true).ConfigureAwait(false);
        }

        internal const string BusyMessage =
            "Revit is busy and did not take the request: a dialog is open, an edit mode is active (sketch, placing " +
            "elements, a family editor command), or another command is still running. Nothing was changed. Ask the " +
            "user to close the dialog or finish or cancel what they are doing in Revit (Esc), then try again.";

        private Dictionary<string, object> JobResult(JsonElement args)
        {
            var id = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("jobId", out var j) && j.ValueKind == JsonValueKind.String
                ? j.GetString() : null;
            if (string.IsNullOrWhiteSpace(id)) throw McpException.InvalidParams("get_job_result requires 'jobId'.");

            if (!_jobs.TryGet(id, out var job))
                return ToolError(JsonCompat.Serialize(new Dictionary<string, object>
                {
                    ["error"] = $"There is no job '{id}'. A finished job is kept for one hour, and jobs do not outlive the Revit session they ran in."
                }));

            if (!job.Work.IsCompleted)
                return ToolJson(new Dictionary<string, object>
                {
                    ["status"] = "running",
                    ["jobId"] = job.Id,
                    ["tool"] = job.Tool,
                    ["runningSeconds"] = Math.Round((DateTime.UtcNow - job.StartedUtc).TotalSeconds)
                });

            return ToToolResult(job.Work.Result);
        }

        private async Task<Dictionary<string, object>> ListInstancesAsync()
        {
            var instances = await InstanceRegistry.DescribeAllAsync(_port(), _settings().AuthToken).ConfigureAwait(false);
            return ToolJson(new Dictionary<string, object> { ["instances"] = instances });
        }

        /// <summary>
        /// A client connected straight to this endpoint is already talking to one session and cannot be
        /// moved; switching sessions is the bridge's job (MCP.Companion.exe handles this tool itself).
        /// </summary>
        private Dictionary<string, object> SelectInstance(JsonElement args)
        {
            if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("pid", out var pidEl) || !pidEl.TryGetInt32(out var pid))
                throw McpException.InvalidParams("select_revit_instance requires 'pid'.");

            if (pid == SessionState.ProcessId)
                return ToolJson(new Dictionary<string, object>
                {
                    ["selected"] = pid,
                    ["revitVersion"] = SessionState.RevitVersion,
                    ["port"] = _port()
                });

            var other = InstanceRegistry.Read().FirstOrDefault(e => e.Pid == pid);
            return ToolError(other == null
                ? $"No Revit session with pid {pid} has the MCP connection started. Call list_revit_instances."
                : $"This connection goes straight to Revit pid {SessionState.ProcessId} and cannot switch. " +
                  $"Connect to http://localhost:{other.Port}/mcp/ for pid {pid}, or connect through MCP.Companion.exe, which switches between sessions.");
        }

        private static Dictionary<string, object> ToToolResult(McpResponse response)
        {
            if (response.Success) return ToolSuccess(response);

            if (response.Error.Code == McpErrorCodes.Cancelled || response.Error.Code == McpErrorCodes.ServerBusy)
                return ToolError(BusyMessage);

            var text = response.Error.Message;
            if (response.Error.Data != null) text += "\n" + JsonCompat.Serialize(response.Error.Data);
            return ToolError(text);
        }

        /// <summary>
        /// The tool's own JSON as one text block, with nothing wrapped around it. Revit warnings raised by
        /// the change are added as "warnings". Image results (base64 under "files") become image blocks.
        /// </summary>
        private static Dictionary<string, object> ToolSuccess(McpResponse response)
        {
            var content = new List<object>();
            var node = JsonNode.Parse(JsonCompat.Serialize(response.Result ?? new Dictionary<string, object>()));

            if (node is JsonObject obj)
            {
                if (obj["files"] is JsonArray files)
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

                if (response.Warnings != null && response.Warnings.Count > 0 && !obj.ContainsKey("warnings"))
                    obj["warnings"] = JsonNode.Parse(JsonCompat.Serialize(response.Warnings));
            }

            // A tool that answers plain text (read_pdf) is passed on as that text, not as a JSON string.
            // "textBefore" puts words in front of the JSON (read_sketch, read_comments: a summary, then the data).
            string before = null;
            if (node is JsonObject withText && withText["textBefore"] is JsonValue lead && lead.TryGetValue<string>(out before)) withText.Remove("textBefore");
            var text = response.Result is string plain ? plain : node == null ? "null" : node.ToJsonString();
            if (before != null) text = before + "\r\n\r\n" + text;
            content.Insert(0, new Dictionary<string, object> { ["type"] = "text", ["text"] = text });
            return new Dictionary<string, object> { ["content"] = content, ["isError"] = false };
        }

        /// <summary>
        /// Runs a look at, or an action on, Revit's windows on a worker thread: never on Revit's main
        /// thread, which may be the one that is blocked.
        /// </summary>
        private static async Task<Dictionary<string, object>> RevitUiAsync(Func<object> work)
        {
            try
            {
                var result = await Task.Run(work).ConfigureAwait(false);
                return ToolSuccess(new McpResponse { Success = true, Result = result });
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException ||
                                       ex is System.Windows.Automation.ElementNotAvailableException ||
                                       ex is System.Runtime.InteropServices.COMException)
            {
                return ToolError(ex.Message);
            }
        }

        private static Dictionary<string, object> ToolJson(object value) => new Dictionary<string, object>
        {
            ["content"] = new object[] { new Dictionary<string, object> { ["type"] = "text", ["text"] = JsonCompat.Serialize(value) } },
            ["isError"] = false
        };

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
