using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;

namespace MCP.Companion
{
    /// <summary>
    /// "Type in Revit" chat: the Claude API tool-use loop, with the Revit commands as tools.
    ///
    /// Protocol with the add-in (newline-delimited JSON):
    ///   stdin  ← {"type":"send","text":"..."} | {"type":"reset"} | {"type":"cancel"} | {"type":"exit"}
    ///   stdout → {"type":"ready",...} {"type":"text","text":..} {"type":"tool_call","name":..,"input":..}
    ///            {"type":"tool_result","name":..,"isError":..,"text":..} {"type":"done","stopReason":..}
    ///            {"type":"error","message":..}
    ///
    /// Tools are fetched from and executed by the add-in over MCP (tools/list, tools/call), so every
    /// call runs on Revit's main thread inside its own undoable transaction.
    /// The API key comes from the ANTHROPIC_API_KEY environment variable set by the add-in.
    /// </summary>
    internal sealed class ChatAgent
    {
        private const int MaxIterations = 25;
        private const int MaxToolResultChars = 60_000;

        private const string SystemPrompt =
            "You are a BIM modeling assistant working inside Autodesk Revit. Your tools act directly on the model the user has open. " +
            "Use them to answer questions about the model and to create or modify elements when asked.\n" +
            "- Lengths and coordinates are in millimetres unless you pass \"units\".\n" +
            "- Inspect before changing: use get_document_info, get_levels, get_types and get_elements, and use real level and type names from the model.\n" +
            "- Each modifying tool call is one undoable step in Revit (Ctrl+Z). Use the batch tool when several steps belong together.\n" +
            "- If a tool fails, read the error, correct the arguments and retry once; if it still fails, explain the problem.\n" +
            "- Ask before deleting elements the user did not explicitly name.\n" +
            "- When you finish, summarise briefly what you created or changed, including element ids.";

        // API key from the environment set by the add-in (the SDK sends it as "Authorization: Bearer").
        private readonly AnthropicClient _client = new AnthropicClient { ApiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") };
        private readonly McpHttpClient _mcp;
        private readonly string _model;
        private readonly StreamWriter _out;
        private readonly object _writeGate = new object();
        private readonly List<BetaMessageParam> _history = new List<BetaMessageParam>();
        private List<BetaToolUnion> _tools;
        private CancellationTokenSource _turnCts;

        private ChatAgent(McpHttpClient mcp, string model, StreamWriter output)
        {
            _mcp = mcp;
            _model = model;
            _out = output;
        }

        public static async Task<int> RunAsync(string url, string model)
        {
            var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
            {
                Emit(stdout, new { type = "error", message = "No Anthropic API key was provided." });
                return 2;
            }

            using (var mcp = new McpHttpClient(url))
            {
                var agent = new ChatAgent(mcp, model, stdout);
                await agent.ConnectAsync().ConfigureAwait(false);

                Task turn = Task.CompletedTask;
                string line;
                while ((line = await stdin.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    string type, text = null;
                    try
                    {
                        using (var doc = JsonDocument.Parse(line))
                        {
                            type = doc.RootElement.GetProperty("type").GetString();
                            if (doc.RootElement.TryGetProperty("text", out var t)) text = t.GetString();
                        }
                    }
                    catch (Exception ex) when (ex is JsonException || ex is KeyNotFoundException || ex is InvalidOperationException)
                    {
                        agent.Emit(new { type = "error", message = "Malformed command: " + ex.Message });
                        continue;
                    }

                    switch (type)
                    {
                        case "send":
                            if (!turn.IsCompleted)
                            {
                                agent.Emit(new { type = "error", message = "Claude is still working on the previous message." });
                                break;
                            }
                            turn = Task.Run(() => agent.SendAsync(text ?? string.Empty));
                            break;
                        case "cancel":
                            agent._turnCts?.Cancel();
                            break;
                        case "reset":
                            agent._turnCts?.Cancel();
                            await turn.ConfigureAwait(false);
                            agent._history.Clear();
                            agent.Emit(new { type = "reset" });
                            break;
                        case "exit":
                            agent._turnCts?.Cancel();
                            return 0;
                    }
                }
            }
            return 0;
        }

        private async Task ConnectAsync()
        {
            try
            {
                await _mcp.CallAsync("initialize", new
                {
                    protocolVersion = "2025-06-18",
                    capabilities = new { },
                    clientInfo = new { name = "MCP for Revit Chat (Claude)", version = typeof(ChatAgent).Assembly.GetName().Version?.ToString(3) }
                }).ConfigureAwait(false);
                await _mcp.NotifyAsync("notifications/initialized").ConfigureAwait(false);

                var list = await _mcp.CallAsync("tools/list", new { }).ConfigureAwait(false);
                _tools = list.GetProperty("tools").EnumerateArray().Select(ToTool).ToList();
                Emit(new { type = "ready", model = _model, tools = _tools.Count });
            }
            catch (Exception ex)
            {
                _tools = new List<BetaToolUnion>();
                Emit(new { type = "error", message = $"Could not load the Revit tools from {_mcp.Url}: {ex.Message}" });
            }
        }

        /// <summary>MCP tool definition → Claude API tool (same name, description and JSON schema).</summary>
        private static BetaToolUnion ToTool(JsonElement t)
        {
            var schema = t.GetProperty("inputSchema");
            var properties = new Dictionary<string, JsonElement>();
            if (schema.TryGetProperty("properties", out var props))
                foreach (var p in props.EnumerateObject()) properties[p.Name] = p.Value.Clone();

            return new BetaTool
            {
                Name = t.GetProperty("name").GetString(),
                Description = t.TryGetProperty("description", out var d) ? d.GetString() : null,
                InputSchema = new InputSchema { Properties = properties }
            };
        }

        private async Task SendAsync(string userText)
        {
            _turnCts = new CancellationTokenSource();
            var ct = _turnCts.Token;

            // Work on a copy; commit to history only when the turn ends consistently (no dangling tool_use).
            var messages = new List<BetaMessageParam>(_history) { new BetaUserMessageParam { Content = userText } };

            try
            {
                for (var iteration = 0; iteration < MaxIterations; iteration++)
                {
                    var response = await _client.Beta.Messages.Create(new MessageCreateParams
                    {
                        Model = _model,
                        MaxTokens = 16000,
                        System = SystemPrompt,
                        Tools = _tools,
                        Messages = messages,
                        OutputConfig = new BetaOutputConfig { Effort = Effort.Medium },
                        // Server-side refusal fallback: a declined request is retried on a fallback model in the same call.
                        Betas = ["server-side-fallback-2026-07-01"],
                        Fallbacks = new Default(),
                    }, ct).ConfigureAwait(false);

                    var assistant = new List<BetaContentBlockParam>();
                    var toolUses = new List<BetaToolUseBlock>();
                    foreach (var block in response.Content)
                    {
                        if (block.TryPickText(out var text))
                        {
                            assistant.Add(new BetaTextBlockParam { Text = text.Text });
                            if (!string.IsNullOrWhiteSpace(text.Text)) Emit(new { type = "text", text = text.Text });
                        }
                        else if (block.TryPickThinking(out var thinking))
                        {
                            assistant.Add(new BetaThinkingBlockParam { Thinking = thinking.Thinking, Signature = thinking.Signature });
                        }
                        else if (block.TryPickRedactedThinking(out var redacted))
                        {
                            assistant.Add(new BetaRedactedThinkingBlockParam { Data = redacted.Data });
                        }
                        else if (block.TryPickToolUse(out var toolUse))
                        {
                            assistant.Add(new BetaToolUseBlockParam { ID = toolUse.ID, Name = toolUse.Name, Input = toolUse.Input });
                            toolUses.Add(toolUse);
                        }
                    }

                    messages.Add(new BetaAssistantMessageParam { Content = assistant });

                    if (response.StopReason == BetaStopReason.Refusal)
                    {
                        Emit(new { type = "text", text = "Claude declined this request." });
                        Finish(messages, "refusal");
                        return;
                    }

                    if (toolUses.Count == 0 || response.StopReason != BetaStopReason.ToolUse)
                    {
                        if (response.StopReason == BetaStopReason.MaxTokens)
                            Emit(new { type = "text", text = "(The reply was cut off at the output limit.)" });
                        Finish(messages, StopReasonName(response.StopReason));
                        return;
                    }

                    // Run every requested tool and return ALL results in one user message.
                    var results = new List<BetaContentBlockParam>();
                    foreach (var toolUse in toolUses)
                    {
                        ct.ThrowIfCancellationRequested();
                        Emit(new { type = "tool_call", name = toolUse.Name, input = toolUse.Input });
                        var (resultText, isError) = await CallToolAsync(toolUse, ct).ConfigureAwait(false);
                        Emit(new { type = "tool_result", name = toolUse.Name, isError, text = Truncate(resultText, 2000) });
                        results.Add(new BetaToolResultBlockParam { ToolUseID = toolUse.ID, Content = Truncate(resultText, MaxToolResultChars), IsError = isError });
                    }
                    messages.Add(new BetaUserMessageParam { Content = results });
                }

                Emit(new { type = "text", text = $"Stopped after {MaxIterations} tool rounds. Ask me to continue if needed." });
                Finish(messages, "max_iterations");
            }
            catch (OperationCanceledException)
            {
                Emit(new { type = "done", stopReason = "cancelled" });
            }
            catch (AnthropicUnauthorizedException)
            {
                Emit(new { type = "error", message = "The Anthropic API key was rejected (401). Check or replace it." });
            }
            catch (AnthropicRateLimitException)
            {
                Emit(new { type = "error", message = "Rate limited by the Anthropic API (429). Wait a moment and try again." });
            }
            catch (Anthropic5xxException ex)
            {
                Emit(new { type = "error", message = "The Anthropic API is temporarily unavailable: " + ex.Message });
            }
            catch (AnthropicApiException ex)
            {
                Emit(new { type = "error", message = "Anthropic API error: " + ex.Message });
            }
            catch (AnthropicIOException ex)
            {
                Emit(new { type = "error", message = "Could not reach the Anthropic API (network/proxy): " + ex.Message });
            }
            catch (Exception ex)
            {
                Emit(new { type = "error", message = ex.Message });
            }
        }

        private void Finish(List<BetaMessageParam> messages, string stopReason)
        {
            _history.Clear();
            _history.AddRange(messages);
            Emit(new { type = "done", stopReason });
        }

        private async Task<(string Text, bool IsError)> CallToolAsync(BetaToolUseBlock toolUse, CancellationToken ct)
        {
            try
            {
                var arguments = JsonSerializer.SerializeToElement(toolUse.Input);
                var result = await _mcp.CallAsync("tools/call", new { name = toolUse.Name, arguments }, ct).ConfigureAwait(false);

                var isError = result.TryGetProperty("isError", out var e) && e.ValueKind == JsonValueKind.True;
                var text = new StringBuilder();
                if (result.TryGetProperty("content", out var content))
                {
                    foreach (var item in content.EnumerateArray())
                    {
                        var kind = item.TryGetProperty("type", out var k) ? k.GetString() : null;
                        if (kind == "text") text.AppendLine(item.GetProperty("text").GetString());
                        else if (kind == "image") text.AppendLine("[image returned – saved file path is in the result above]");
                    }
                }
                return (text.ToString().Trim(), isError);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ($"Tool call failed: {ex.Message}", true);
            }
        }

        /// <summary>Wire name of the stop reason ("end_turn", "max_tokens", ...).</summary>
        private static string StopReasonName(object stopReason) =>
            stopReason == null ? "end_turn" : stopReason.ToString().Trim('"');

        private static string Truncate(string s, int max) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max) + $"… [truncated, {s.Length - max} more characters]";

        private void Emit(object evt) => Emit(_out, evt, _writeGate);

        private static void Emit(StreamWriter output, object evt, object gate = null)
        {
            var line = JsonSerializer.Serialize(evt);
            lock (gate ?? output) output.WriteLine(line);
        }
    }
}
