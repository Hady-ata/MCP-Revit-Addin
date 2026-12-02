using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using MCP.Core;
using MCP.Llm;
using MCP.Mvvm;
using MCP.Services;

namespace MCP.ViewModels
{
    /// <summary>
    /// "Assistant" tab: choose the LLM and how it reaches Revit.
    ///
    ///   LLM combo box   Claude (this sprint) | DeepSeek, ChatGPT (listed, disabled – future sprints)
    ///   Claude modes    • MCP  – Claude Desktop / Claude Code connect to the add-in's MCP endpoint.
    ///                   • Chat – type in Revit; the Claude API runs the same tools (needs an API key).
    ///
    /// No Revit API and no WPF controls here; dialogs go through <see cref="IUserPrompt"/>,
    /// background events are marshalled with <see cref="UiDispatcher"/>.
    /// </summary>
    public sealed class AssistantViewModel : ObservableObject, IDisposable
    {
        public const string ModeMcp = "mcp";
        public const string ModeChat = "chat";

        private readonly IMcpServerService _server;
        private readonly ISecretStore _secrets;
        private readonly IClaudeSetupService _setup;
        private readonly IAssistantSettings _settings;
        private readonly IUserPrompt _prompt;
        private readonly Func<IChatAssistant> _assistantFactory;
        private readonly UiDispatcher _ui = new UiDispatcher();

        private LlmProviderInfo _selectedProvider;
        private string _mode;
        private string _connectionText;
        private string _apiKeyInput;
        private bool _hasApiKey;
        private bool _isEditingKey;
        private string _chatInput;
        private bool _isChatBusy;
        private string _chatStatus;
        private IChatAssistant _assistant;
        private ChatItemViewModel _currentAssistantBubble;

        public AssistantViewModel(IMcpServerService server, ISecretStore secrets, IClaudeSetupService setup,
                                  IAssistantSettings settings, IUserPrompt prompt, Func<IChatAssistant> assistantFactory)
        {
            _server = server ?? throw new ArgumentNullException(nameof(server));
            _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
            _setup = setup ?? throw new ArgumentNullException(nameof(setup));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _prompt = prompt ?? throw new ArgumentNullException(nameof(prompt));
            _assistantFactory = assistantFactory ?? throw new ArgumentNullException(nameof(assistantFactory));

            Providers = LlmProviders.All;
            _selectedProvider = LlmProviders.Find(_settings.SelectedLlm);
            _mode = _settings.ClaudeMode == ModeChat ? ModeChat : ModeMcp;
            _hasApiKey = _secrets.HasApiKey;

            ChatItems = new ObservableCollection<ChatItemViewModel>();

            CopyClaudeCodeCommand = new RelayCommand(() => CopyToClipboard(ClaudeCodeCommand, "Claude Code command copied."));
            CopyDesktopConfigCommand = new RelayCommand(() => CopyToClipboard(ClaudeDesktopSnippet, "Claude Desktop configuration copied."));
            AddToClaudeDesktopCommand = new RelayCommand(AddToClaudeDesktop);
            TestConnectionCommand = new AsyncRelayCommand(TestConnectionAsync, () => !IsTesting);
            TestSteps = new ObservableCollection<ConnectionStepViewModel>();
            SaveApiKeyCommand = new RelayCommand(SaveApiKey, () => !string.IsNullOrWhiteSpace(ApiKeyInput));
            ChangeApiKeyCommand = new RelayCommand(() => IsEditingKey = true);
            ClearApiKeyCommand = new RelayCommand(ClearApiKey, () => HasApiKey);
            SendCommand = new AsyncRelayCommand(SendAsync, () => CanChat && !IsChatBusy && !string.IsNullOrWhiteSpace(ChatInput));
            CancelCommand = new RelayCommand(() => _assistant?.Cancel(), () => IsChatBusy);
            NewChatCommand = new RelayCommand(NewChat, () => !IsChatBusy);

            _server.StatusChanged += OnServerStatusChanged;
            RefreshConnection();
        }

        // ───────────────────────────── provider + mode ─────────────────────────────

        public IReadOnlyList<LlmProviderInfo> Providers { get; }

        public LlmProviderInfo SelectedProvider
        {
            get => _selectedProvider;
            set
            {
                // Providers planned for later sprints cannot be selected yet.
                if (value == null || !value.IsAvailable)
                {
                    if (value != null) _prompt.Info("MCP", $"{value.DisplayName} support is planned for a future sprint. Claude is available now.");
                    OnPropertyChanged();
                    return;
                }
                if (SetProperty(ref _selectedProvider, value))
                {
                    _settings.SelectedLlm = value.Id;
                    _settings.Save();
                    OnPropertyChanged(nameof(IsClaude));
                    RaiseModeProperties();
                }
            }
        }

        public bool IsClaude => SelectedProvider?.Id == LlmProviders.Claude;

        public bool UseMcpMode
        {
            get => _mode == ModeMcp;
            set { if (value) SetMode(ModeMcp); }
        }

        public bool UseChatMode
        {
            get => _mode == ModeChat;
            set { if (value) SetMode(ModeChat); }
        }

        public bool ShowMcpPanel => IsClaude && UseMcpMode;
        public bool ShowChatPanel => IsClaude && UseChatMode;

        private void SetMode(string mode)
        {
            if (_mode == mode) return;
            _mode = mode;
            _settings.ClaudeMode = mode;
            _settings.Save();
            RaiseModeProperties();
        }

        private void RaiseModeProperties()
        {
            OnPropertyChanged(nameof(UseMcpMode));
            OnPropertyChanged(nameof(UseChatMode));
            OnPropertyChanged(nameof(ShowMcpPanel));
            OnPropertyChanged(nameof(ShowChatPanel));
            OnPropertyChanged(nameof(CanChat));
        }

        // ───────────────────────────── MCP (Claude Desktop / Claude Code) ─────────────────────────────

        public string ConnectionText { get => _connectionText; private set => SetProperty(ref _connectionText, value); }

        public string ClaudeCodeCommand => _setup.ClaudeCodeCommand;

        public string ClaudeDesktopSnippet => _setup.ClaudeDesktopSnippet;

        public ICommand CopyClaudeCodeCommand { get; }
        public ICommand CopyDesktopConfigCommand { get; }
        public ICommand AddToClaudeDesktopCommand { get; }
        public ICommand TestConnectionCommand { get; }

        /// <summary>Results of the last connection test (one row per step).</summary>
        public ObservableCollection<ConnectionStepViewModel> TestSteps { get; }

        private bool _isTesting;
        public bool IsTesting
        {
            get => _isTesting;
            private set { if (SetProperty(ref _isTesting, value)) CommandManager.InvalidateRequerySuggested(); }
        }

        private string _testSummary;
        public string TestSummary { get => _testSummary; private set => SetProperty(ref _testSummary, value); }

        private async Task TestConnectionAsync()
        {
            IsTesting = true;
            TestSteps.Clear();
            TestSummary = "Testing the same path Claude Desktop uses… (the last step waits for Revit, up to the request timeout)";
            try
            {
                var steps = await _setup.TestConnectionAsync();
                foreach (var step in steps) TestSteps.Add(new ConnectionStepViewModel(step));

                var failed = steps.FirstOrDefault(st => !st.Ok);
                TestSummary = failed == null
                    ? "Everything works. If Claude Desktop still fails, quit it completely (system tray) and start it again."
                    : "Problem found at: " + failed.Name + ". See the details below.";
            }
            catch (Exception ex)
            {
                TestSummary = "The test could not run: " + ex.Message;
            }
            finally
            {
                IsTesting = false;
            }
        }

        private void AddToClaudeDesktop()
        {
            var paths = _setup.ClaudeDesktopConfigPaths;
            if (!_prompt.Confirm("Add to Claude Desktop",
                    "This adds a \"revit\" MCP server to Claude Desktop's configuration:\n\n" +
                    string.Join("\n", paths.Take(3)) +
                    "\n\nA backup (.bak) of the existing file is kept. Continue?"))
                return;

            try
            {
                var written = _setup.AddToClaudeDesktop();
                _prompt.Info("Add to Claude Desktop",
                    "Claude Desktop is configured.\n\n" +
                    "1. Quit Claude Desktop completely (also from the system tray) and start it again.\n" +
                    "2. Keep Revit open with the MCP endpoint running.\n" +
                    "3. In a Claude chat, the Revit tools appear under the tools (hammer / connectors) menu.\n\n" +
                    "Updated: " + string.Join(", ", written));
            }
            catch (Exception ex)
            {
                Logger.Error("Claude Desktop configuration failed.", ex);
                _prompt.Error("Add to Claude Desktop", ex.Message);
            }
        }

        private void RefreshConnection()
        {
            var client = _server.ConnectedClient;
            var endpoint = _server.IsRunning ? _server.Endpoint : "stopped – press Start";
            ConnectionText = client == null
                ? $"Endpoint: {endpoint}  ·  No MCP client has connected yet."
                : $"Endpoint: {endpoint}  ·  Last client: {client.DisplayName} ({Ago(client.LastSeenUtc)})";
            OnPropertyChanged(nameof(ClaudeCodeCommand));
            OnPropertyChanged(nameof(ClaudeDesktopSnippet));
        }

        private static string Ago(DateTime utc)
        {
            var span = DateTime.UtcNow - utc;
            if (span.TotalMinutes < 1) return "just now";
            if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} min ago";
            return utc.ToLocalTime().ToString("HH:mm");
        }

        // ───────────────────────────── chat in Revit (API key) ─────────────────────────────

        public bool HasApiKey
        {
            get => _hasApiKey;
            private set
            {
                if (SetProperty(ref _hasApiKey, value))
                {
                    OnPropertyChanged(nameof(ShowKeyEntry));
                    OnPropertyChanged(nameof(CanChat));
                }
            }
        }

        public bool IsEditingKey
        {
            get => _isEditingKey;
            set { if (SetProperty(ref _isEditingKey, value)) OnPropertyChanged(nameof(ShowKeyEntry)); }
        }

        /// <summary>Key entry box visible when no key is stored, or the user chose "Change key".</summary>
        public bool ShowKeyEntry => !HasApiKey || IsEditingKey;

        /// <summary>Bound to the PasswordBox through PasswordBoxAssist; cleared right after saving.</summary>
        public string ApiKeyInput { get => _apiKeyInput; set => SetProperty(ref _apiKeyInput, value); }

        public string Model => _settings.ClaudeModel;

        public bool CanChat => ShowChatPanel && HasApiKey;

        public ObservableCollection<ChatItemViewModel> ChatItems { get; }

        public string ChatInput { get => _chatInput; set => SetProperty(ref _chatInput, value); }

        public bool IsChatBusy
        {
            get => _isChatBusy;
            private set { if (SetProperty(ref _isChatBusy, value)) CommandManager.InvalidateRequerySuggested(); }
        }

        public string ChatStatus { get => _chatStatus; private set => SetProperty(ref _chatStatus, value); }

        public ICommand SaveApiKeyCommand { get; }
        public ICommand ChangeApiKeyCommand { get; }
        public ICommand ClearApiKeyCommand { get; }
        public ICommand SendCommand { get; }
        public ICommand CancelCommand { get; }
        public ICommand NewChatCommand { get; }

        private void SaveApiKey()
        {
            var key = ApiKeyInput?.Trim();
            ApiKeyInput = null;
            if (string.IsNullOrEmpty(key)) return;

            if (!key.StartsWith("sk-ant-", StringComparison.Ordinal) &&
                !_prompt.Confirm("API key", "This doesn't look like an Anthropic API key (they start with \"sk-ant-\"). Save it anyway?"))
                return;

            try
            {
                _secrets.SaveApiKey(key);
                HasApiKey = true;
                IsEditingKey = false;
                RestartAssistant();
                ChatStatus = "API key saved (encrypted for your Windows account).";
            }
            catch (Exception ex)
            {
                Logger.Error("Saving the API key failed.", ex);
                _prompt.Error("API key", "The key could not be saved: " + ex.Message);
            }
        }

        private void ClearApiKey()
        {
            if (!_prompt.Confirm("API key", "Remove the saved Anthropic API key from this computer?")) return;
            _secrets.ClearApiKey();
            HasApiKey = _secrets.HasApiKey; // may still come from ANTHROPIC_API_KEY
            RestartAssistant();
            ChatStatus = HasApiKey ? "Saved key removed; using the ANTHROPIC_API_KEY environment variable." : "API key removed.";
        }

        private async Task SendAsync()
        {
            var text = ChatInput?.Trim();
            if (string.IsNullOrEmpty(text)) return;
            ChatInput = string.Empty;

            ChatItems.Add(new ChatItemViewModel(ChatRole.User, "You", text));
            _currentAssistantBubble = null;
            IsChatBusy = true;
            ChatStatus = "Claude is working…";

            try
            {
                EnsureAssistant();
                await _assistant.SendAsync(text);
            }
            catch (Exception ex)
            {
                ChatItems.Add(new ChatItemViewModel(ChatRole.Error, "Error", ex.Message) { IsError = true });
            }
            finally
            {
                IsChatBusy = false;
                if (ChatStatus == "Claude is working…") ChatStatus = null;
            }
        }

        private void NewChat()
        {
            _assistant?.Reset();
            ChatItems.Clear();
            _currentAssistantBubble = null;
            ChatStatus = "New conversation.";
        }

        private void EnsureAssistant()
        {
            if (_assistant != null) return;
            _assistant = _assistantFactory();
            _assistant.EventReceived += OnChatEvent;
        }

        private void RestartAssistant()
        {
            if (_assistant == null) return;
            _assistant.EventReceived -= OnChatEvent;
            _assistant.Dispose();
            _assistant = null;
        }

        private void OnChatEvent(object sender, ChatEvent e) => _ui.Post(() =>
        {
            switch (e.Kind)
            {
                case ChatEventKind.Ready:
                    ChatStatus = e.Text;
                    break;

                case ChatEventKind.AssistantText:
                    // Consecutive text blocks of one reply go into the same bubble.
                    if (_currentAssistantBubble == null)
                    {
                        _currentAssistantBubble = new ChatItemViewModel(ChatRole.Assistant, "Claude", e.Text);
                        ChatItems.Add(_currentAssistantBubble);
                    }
                    else
                    {
                        _currentAssistantBubble.Text += "\n\n" + e.Text;
                    }
                    break;

                case ChatEventKind.ToolCall:
                    _currentAssistantBubble = null;
                    ChatItems.Add(new ChatItemViewModel(ChatRole.Tool, "Revit · " + e.ToolName, "Running…") { Detail = e.Text });
                    ChatStatus = $"Running {e.ToolName} in Revit…";
                    break;

                case ChatEventKind.ToolResult:
                    var bubble = ChatItems.LastOrDefault(i => i.Role == ChatRole.Tool && i.Text == "Running…");
                    if (bubble != null)
                    {
                        bubble.Text = e.IsError ? "Failed" : "Done";
                        bubble.IsError = e.IsError;
                        bubble.Detail = e.Text;
                    }
                    ChatStatus = "Claude is working…";
                    break;

                case ChatEventKind.Error:
                    ChatItems.Add(new ChatItemViewModel(ChatRole.Error, "Error", e.Text) { IsError = true });
                    ChatStatus = null;
                    break;

                case ChatEventKind.Done:
                    _currentAssistantBubble = null;
                    if (e.Text == "cancelled") ChatItems.Add(new ChatItemViewModel(ChatRole.Info, "Stopped", "The request was cancelled."));
                    break;
            }
        });

        // ───────────────────────────── helpers ─────────────────────────────

        private void CopyToClipboard(string text, string status)
        {
            try
            {
                System.Windows.Clipboard.SetText(text ?? string.Empty);
                ChatStatus = status;
                _prompt.Info("MCP", status);
            }
            catch (Exception ex)
            {
                _prompt.Error("MCP", "Could not copy to the clipboard: " + ex.Message);
            }
        }

        private void OnServerStatusChanged(object sender, EventArgs e) => _ui.Post(RefreshConnection);

        public void Dispose()
        {
            _server.StatusChanged -= OnServerStatusChanged;
            RestartAssistant();
        }
    }
}
