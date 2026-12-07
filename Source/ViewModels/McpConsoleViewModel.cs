using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;
using MCP.Core.Compat;
using MCP.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MCP.UI;
using MCP.Services;

namespace MCP.ViewModels
{
    /// <summary>
    /// ViewModel of the MCP console window.
    ///
    /// Depends only on service interfaces (no Revit API, no WPF controls), so it can be unit tested
    /// with fakes. Events from the core arrive on background / Revit threads and are marshalled to
    /// the UI thread with <see cref="UiDispatcher"/>.
    ///
    /// Sections:
    ///   * Assistant – LLM combo box (Claude now; DeepSeek / ChatGPT later) and Claude connection
    ///   * Status    – endpoint, running state, pending queue length, Start/Stop
    ///   * Activity  – live request log
    ///   * Commands  – catalog of every registered command (+ example params)
    ///   * Run       – execute any command from the UI through the same ExternalEvent queue
    /// </summary>
    public sealed class McpConsoleViewModel : ViewModelBase, IDisposable
    {
        private const int MaxLogRows = 500;

        private readonly IMcpServerService _server;
        private readonly IRequestLogService _log;
        private readonly UiDispatcher _ui = new UiDispatcher();

        private bool _isRunning;
        private string _endpoint;
        private int _pending;
        private string _statusText;
        private string _runMethod;
        private string _runParams = "{}";
        private string _runResult;
        private bool _runSucceeded;
        private bool _isBusy;
        private readonly McpSettings _settings;

        public McpConsoleViewModel(IMcpServerService server, IRequestLogService log, ICommandCatalogService catalog,
                                   AssistantViewModel assistant = null, McpSettings settings = null)
        {
            Assistant = assistant;
            _settings = settings;
            _server = server ?? throw new ArgumentNullException(nameof(server));
            _log = log ?? throw new ArgumentNullException(nameof(log));
            Catalog = new CommandCatalogViewModel(catalog ?? throw new ArgumentNullException(nameof(catalog)));

            LogItems = new ObservableCollection<RequestLogItemViewModel>(
                _log.Snapshot().Reverse().Take(MaxLogRows).Select(e => new RequestLogItemViewModel(e)));

            StartCommand = Command(() => _server.Start(), () => !IsRunning);
            StopCommand = Command(() => _server.Stop(), () => IsRunning);
            ClearLogCommand = Command(() => { _log.Clear(); LogItems.Clear(); }, () => LogItems.Count > 0);
            UseExampleCommand = Command(UseSelectedExample, () => Catalog.Selected != null);
            RunCommand = AsyncCommand(RunAsync, () => !string.IsNullOrWhiteSpace(RunMethod));
            CopyEndpointCommand = Command(() => System.Windows.Clipboard.SetText(Endpoint ?? string.Empty));
            RequestCloseCommand = Command(() => CloseRequested?.Invoke(this, EventArgs.Empty));

            _server.StatusChanged += OnServerStatusChanged;
            _log.EntryAdded += OnEntryAdded;
            RefreshStatus();
        }

        // ───────────────────────────── status ─────────────────────────────

        public bool IsRunning { get => _isRunning; private set => SetProperty(ref _isRunning, value); }
        public string Endpoint { get => _endpoint; private set => SetProperty(ref _endpoint, value); }
        public int PendingCount { get => _pending; private set => SetProperty(ref _pending, value); }
        public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }

        /// <summary>
        /// "Preview AI changes": every model change is shown coloured and waits for Commit or Roll back.
        /// Only this checkbox changes it; no tool can.
        /// </summary>
        public bool PreviewChanges
        {
            get => _settings != null && _settings.PreviewChanges;
            set
            {
                if (_settings == null || _settings.PreviewChanges == value) return;
                _settings.PreviewChanges = value;
                _settings.Save();
                OnPropertyChanged();
            }
        }

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand CopyEndpointCommand { get; }

        /// <summary>Asks the View to close (the View subscribes to <see cref="CloseRequested"/>).</summary>
        public ICommand RequestCloseCommand { get; }

        public event EventHandler CloseRequested;

        /// <summary>True while a Run request waits for Revit; drives the busy overlay.</summary>
        public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }

        /// <summary>LLM selection + Claude connection (Assistant tab).</summary>
        public AssistantViewModel Assistant { get; }

        // ───────────────────────────── activity ─────────────────────────────

        public ObservableCollection<RequestLogItemViewModel> LogItems { get; }
        public ICommand ClearLogCommand { get; }

        // ───────────────────────────── catalog ─────────────────────────────

        public CommandCatalogViewModel Catalog { get; }
        public ICommand UseExampleCommand { get; }

        // ───────────────────────────── run ─────────────────────────────

        public string RunMethod { get => _runMethod; set => SetProperty(ref _runMethod, value); }
        public string RunParams { get => _runParams; set => SetProperty(ref _runParams, value); }
        public string RunResult { get => _runResult; private set => SetProperty(ref _runResult, value); }
        public bool RunSucceeded { get => _runSucceeded; private set => SetProperty(ref _runSucceeded, value); }
        public ICommand RunCommand { get; }

        private void UseSelectedExample()
        {
            var c = Catalog.Selected;
            if (c == null) return;
            RunMethod = c.Name;
            RunParams = Pretty(c.ExampleParams);
        }

        private async Task RunAsync()
        {
            RunResult = "Waiting for Revit…";
            IsBusy = true;
            McpResponse response;
            try
            {
                response = await _server.ExecuteAsync(RunMethod?.Trim(), RunParams);
            }
            finally
            {
                IsBusy = false;
            }
            RunSucceeded = response.Success;
            RunResult = JsonCompat.Serialize(new
            {
                success = response.Success,
                result = response.Result,
                error = response.Error,
                warnings = response.Warnings,
                durationMs = response.DurationMs
            }, indented: true);
        }

        // ───────────────────────────── event plumbing ─────────────────────────────

        private void OnServerStatusChanged(object sender, EventArgs e) => _ui.Post(RefreshStatus);

        private void OnEntryAdded(object sender, RequestLogEntry entry) => _ui.Post(() =>
        {
            LogItems.Insert(0, new RequestLogItemViewModel(entry));
            while (LogItems.Count > MaxLogRows) LogItems.RemoveAt(LogItems.Count - 1);
        });

        private void RefreshStatus()
        {
            IsRunning = _server.IsRunning;
            Endpoint = _server.Endpoint;
            PendingCount = _server.PendingCount;
            StatusText = IsRunning
                ? $"Listening · {PendingCount} pending"
                : "Stopped" + (string.IsNullOrEmpty(_server.LastError) ? string.Empty : " · " + _server.LastError);
            CommandManager.InvalidateRequerySuggested();
        }

        private static string Pretty(string json)
        {
            try
            {
                return JsonCompat.Serialize(JsonCompat.Parse(json), indented: true);
            }
            catch (JsonException)
            {
                return json;
            }
        }

        public void Dispose()
        {
            _server.StatusChanged -= OnServerStatusChanged;
            _log.EntryAdded -= OnEntryAdded;
            ReleaseCommands();
            Assistant?.Dispose();
        }
    }
}
