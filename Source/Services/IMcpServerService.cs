using System;
using System.Threading.Tasks;
using MCP.Core.Compat;
using MCP.Core;
using MCP.Core.Server;

namespace MCP.Services
{
    /// <summary>
    /// UI-facing façade over the transport + queue. ViewModels depend on this interface only,
    /// which keeps them free of Revit API types and unit-testable.
    /// </summary>
    public interface IMcpServerService
    {
        bool IsRunning { get; }
        string Endpoint { get; }
        int PendingCount { get; }
        string LastError { get; }

        /// <summary>Last MCP client that connected (e.g. "claude-ai 0.12" for Claude Desktop), or null.</summary>
        McpClientInfo ConnectedClient { get; }

        /// <summary>Raised (on any thread) when IsRunning / PendingCount / LastError change.</summary>
        event EventHandler StatusChanged;

        void Start();
        void Stop();

        /// <summary>Submits a command through the same queue used by remote clients.</summary>
        Task<McpResponse> ExecuteAsync(string method, string paramsJson);
    }

    public sealed class McpServerService : IMcpServerService, IDisposable
    {
        private readonly IRequestSource _source;
        private readonly RequestQueue _queue;
        private string _lastError;

        private readonly McpClientTracker _clients;

        public McpServerService(IRequestSource source, RequestQueue queue, McpClientTracker clients)
        {
            _source = source;
            _queue = queue;
            _clients = clients;
            _queue.PendingCountChanged += (s, e) => OnStatusChanged();
            if (_clients != null) _clients.Changed += (s, e) => OnStatusChanged();
        }

        public McpClientInfo ConnectedClient => _clients?.Current;

        public event EventHandler StatusChanged;

        public bool IsRunning => _source.IsRunning;
        public string Endpoint => _source.Endpoint;
        public int PendingCount => _queue.PendingCount;
        public string LastError => _lastError;

        public void Start()
        {
            try
            {
                _lastError = null;
                _source.Start();
                Logger.Info("MCP endpoint listening on " + _source.Endpoint);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                Logger.Error("Failed to start MCP endpoint.", ex);
            }
            OnStatusChanged();
        }

        public void Stop()
        {
            try
            {
                _source.Stop();
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                Logger.Error("Failed to stop MCP endpoint.", ex);
            }
            OnStatusChanged();
        }

        public Task<McpResponse> ExecuteAsync(string method, string paramsJson)
        {
            try
            {
                return _queue.SubmitAsync(method, JsonCompat.Parse(paramsJson), "console");
            }
            catch (Exception ex)
            {
                return Task.FromResult(McpResponse.Fail(null, McpErrorCodes.InvalidParams, ex.Message));
            }
        }

        private void OnStatusChanged() => StatusChanged?.Invoke(this, EventArgs.Empty);

        public void Dispose() => Stop();
    }
}
