using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MCP.Core.Compat;
using MCP.Core;

namespace MCP.Services.Llm
{
    /// <summary>
    /// Claude chat for "Type in Revit". The Claude API loop runs in MCP.Companion.exe (out of process,
    /// because the Anthropic SDK's dependencies conflict with the ones Revit loads). This class starts
    /// the companion, passes the API key through its environment (never the command line or a file),
    /// sends user messages over stdin and turns the JSON lines on stdout into <see cref="ChatEvent"/>s.
    ///
    /// The companion calls back into Revit through the add-in's own MCP endpoint, so every tool call goes
    /// through the ExternalEvent queue and is one undoable transaction – exactly like Claude Desktop.
    /// </summary>
    public sealed class ClaudeCompanionAssistant : IChatAssistant
    {
        private readonly string _companionPath;
        private readonly Func<string> _apiKey;
        private readonly Func<string> _endpoint;
        private readonly Func<string> _model;
        private readonly Func<string> _token;
        private readonly object _gate = new object();

        private Process _process;
        private TaskCompletionSource<bool> _turn;

        public ClaudeCompanionAssistant(string companionPath, Func<string> apiKey, Func<string> endpoint, Func<string> model, Func<string> token)
        {
            _companionPath = companionPath;
            _apiKey = apiKey;
            _endpoint = endpoint;
            _model = model;
            _token = token;
        }

        public event EventHandler<ChatEvent> EventReceived;

        public Task SendAsync(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return Task.CompletedTask;

            TaskCompletionSource<bool> turn;
            lock (_gate)
            {
                EnsureStarted();
                turn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _turn = turn;
                Write(new { type = "send", text });
            }
            return turn.Task;
        }

        public void Cancel()
        {
            lock (_gate)
            {
                if (IsAlive) Write(new { type = "cancel" });
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                if (IsAlive) Write(new { type = "reset" });
                CompleteTurn();
            }
        }

        private bool IsAlive => _process != null && !_process.HasExited;

        private void EnsureStarted()
        {
            if (IsAlive) return;

            if (!File.Exists(_companionPath))
                throw new FileNotFoundException("Companion\\MCP.Companion.exe is missing next to the add-in. Rebuild the solution.", _companionPath);

            var key = _apiKey();
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Enter your Anthropic API key first.");

            var start = new ProcessStartInfo
            {
                FileName = _companionPath,
                Arguments = $"chat --url \"{_endpoint()}\" --model \"{_model()}\" --parent-pid {Process.GetCurrentProcess().Id}",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(_companionPath)
            };
            start.EnvironmentVariables["ANTHROPIC_API_KEY"] = key;
            var token = _token();
            if (!string.IsNullOrEmpty(token)) start.EnvironmentVariables["MCP_TOKEN"] = token;

            var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            process.OutputDataReceived += (s, e) => { if (e.Data != null) OnLine(e.Data); };
            process.ErrorDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Logger.Info("[companion] " + e.Data); };
            process.Exited += (s, e) =>
            {
                Logger.Info($"Chat companion exited (code {SafeExitCode(process)}).");
                lock (_gate)
                {
                    if (_turn != null)
                    {
                        Raise(new ChatEvent { Kind = ChatEventKind.Error, Text = "The chat companion stopped unexpectedly. Send the message again to restart it." });
                        CompleteTurn();
                    }
                }
            };

            process.Start();
            // UTF-8 without BOM on the companion's stdin.
            _stdin = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;
            Logger.Info("Chat companion started (model " + _model() + ").");
        }

        private StreamWriter _stdin;

        private void Write(object command) => _stdin.WriteLine(JsonCompat.Serialize(command));

        private void OnLine(string line)
        {
            ChatEvent evt;
            try
            {
                using (var doc = JsonDocument.Parse(line))
                {
                    var root = doc.RootElement;
                    var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                    string Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

                    switch (type)
                    {
                        case "ready":
                            evt = new ChatEvent { Kind = ChatEventKind.Ready, Text = $"Connected to {Str("model")}." };
                            break;
                        case "text":
                            evt = new ChatEvent { Kind = ChatEventKind.AssistantText, Text = Str("text") };
                            break;
                        case "tool_call":
                            evt = new ChatEvent
                            {
                                Kind = ChatEventKind.ToolCall,
                                ToolName = Str("name"),
                                Text = root.TryGetProperty("input", out var input) ? input.GetRawText() : null
                            };
                            break;
                        case "tool_result":
                            evt = new ChatEvent
                            {
                                Kind = ChatEventKind.ToolResult,
                                ToolName = Str("name"),
                                Text = Str("text"),
                                IsError = root.TryGetProperty("isError", out var e) && e.ValueKind == JsonValueKind.True
                            };
                            break;
                        case "done":
                            evt = new ChatEvent { Kind = ChatEventKind.Done, Text = Str("stopReason") };
                            break;
                        case "reset":
                            evt = new ChatEvent { Kind = ChatEventKind.Reset };
                            break;
                        case "error":
                            evt = new ChatEvent { Kind = ChatEventKind.Error, Text = Str("message"), IsError = true };
                            break;
                        default:
                            return;
                    }
                }
            }
            catch (JsonException)
            {
                Logger.Warn("[companion] unexpected output: " + line);
                return;
            }

            Raise(evt);
            if (evt.Kind == ChatEventKind.Done || evt.Kind == ChatEventKind.Error)
                lock (_gate) CompleteTurn();
        }

        private void CompleteTurn()
        {
            var turn = _turn;
            _turn = null;
            turn?.TrySetResult(true);
        }

        private void Raise(ChatEvent evt)
        {
            try
            {
                EventReceived?.Invoke(this, evt);
            }
            catch (Exception ex)
            {
                Logger.Error("Chat event handler failed.", ex);
            }
        }

        private static string SafeExitCode(Process p)
        {
            try { return p.ExitCode.ToString(); }
            catch (InvalidOperationException) { return "?"; }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                try
                {
                    if (IsAlive)
                    {
                        Write(new { type = "exit" });
                        if (!_process.WaitForExit(2000)) _process.Kill();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn("Stopping the chat companion failed: " + ex.Message);
                }
                finally
                {
                    _process?.Dispose();
                    _process = null;
                    CompleteTurn();
                }
            }
        }
    }
}
