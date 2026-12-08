using System;
using Autodesk.Revit.UI;
using MCP.Core;
using MCP.Services;
using MCP.Core.Server;

namespace MCP
{
    /// <summary>
    /// Composition root. Builds and owns every long-lived object of the add-in and exposes them to
    /// the few places Revit instantiates for us (IExternalCommand ribbon buttons) which cannot receive
    /// constructor arguments.
    ///
    ///   ┌──────────────────── McpHost ──────────────────────┐
    ///   │ McpSettings                                       │
    ///   │ CommandRegistry ──▶ CommandDispatcher             │
    ///   │ RequestQueue ◀── LocalHttpRequestSource (bg)      │
    ///   │      │                                            │
    ///   │      └─▶ ExternalEvent ─▶ McpExternalEventHandler │ (Revit main thread)
    ///   │ RequestLogService / McpServerService /            │
    ///   │ CommandCatalogService  ──▶ ViewModels (WPF/MVVM)  │
    ///   └───────────────────────────────────────────────────┘
    /// </summary>
    public sealed class McpHost : IDisposable
    {
        private static McpHost _current;

        /// <summary>The running host. Throws if the add-in failed to start.</summary>
        public static McpHost Current =>
            _current ?? throw new InvalidOperationException("MCP add-in is not initialised.");

        public static bool IsInitialised => _current != null;

        public McpSettings Settings { get; }
        public CommandRegistry Registry { get; }
        public CommandDispatcher Dispatcher { get; }
        public RequestQueue Queue { get; }
        public RequestLogService RequestLog { get; }
        public McpServerService Server { get; }
        public CommandCatalogService Catalog { get; }
        public McpClientTracker Clients { get; }
        public SecretStore Secrets { get; }
        public ClaudeSetupService ClaudeSetup { get; }

        private readonly ExternalEvent _externalEvent;
        private readonly LocalHttpRequestSource _http;

        private McpHost(UIControlledApplication application)
        {
            Settings = McpSettings.Load();
            Core.Scripting.SharedLibrary.ConfiguredFolder = () => Settings.SharedLibraryPath;
            SessionState.Attach(application);

            Registry = new CommandRegistry();
            var count = Registry.DiscoverFrom(typeof(McpHost).Assembly);
            Logger.Info($"Registered {count} MCP commands.");

            Dispatcher = new CommandDispatcher(Registry, () => Settings.DefaultUnits, () => Settings.PreviewChanges);
            Queue = new RequestQueue(() => Settings.MaxQueueLength);
            RequestLog = new RequestLogService();

            // ExternalEvent.Create must be called from a valid Revit API context – OnStartup is one.
            var handler = new McpExternalEventHandler(Queue, Dispatcher, RequestLog, () => Settings.MaxRequestsPerCycle);
            _externalEvent = ExternalEvent.Create(handler);
            Queue.Attach(_externalEvent);

            Clients = new McpClientTracker();
            _http = new LocalHttpRequestSource(Queue, () => Settings, Registry, Clients);
            Server = new McpServerService(_http, Queue, Clients);
            Catalog = new CommandCatalogService(Registry);
            Secrets = new SecretStore();
            ClaudeSetup = new ClaudeSetupService(() => Settings.AuthToken);
        }

        internal static McpHost Initialise(UIControlledApplication application)
        {
            if (_current != null) return _current;
            _current = new McpHost(application);
            if (_current.Settings.AutoStart) _current.Server.Start();

            // Claude setup is part of starting the add-in. It only touches files and Claude's own
            // command line (no Revit API), so it runs beside start-up and never delays Revit.
            if (_current.Settings.RegisterWithClaude)
            {
                var setup = _current.ClaudeSetup;
                System.Threading.Tasks.Task.Run(() => setup.EnsureRegistered());
            }
            return _current;
        }

        public void Dispose()
        {
            try { Server.Stop(); } catch (Exception ex) { Logger.Error("Stop failed.", ex); }
            try { Queue.Close(); } catch (Exception ex) { Logger.Error("Queue close failed.", ex); }
            try { _externalEvent?.Dispose(); } catch (Exception ex) { Logger.Error("ExternalEvent dispose failed.", ex); }
            _current = null;
        }
    }
}
