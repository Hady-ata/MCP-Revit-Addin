using System;

namespace MCP.Core.Server
{
    /// <summary>Last MCP client that talked to the endpoint (shown in the console, e.g. "Claude Desktop").</summary>
    public sealed class McpClientInfo
    {
        public string Name { get; set; }
        public string Version { get; set; }
        public string ProtocolVersion { get; set; }
        public DateTime LastSeenUtc { get; set; }

        public string DisplayName => string.IsNullOrWhiteSpace(Version) ? Name : $"{Name} {Version}";
    }

    /// <summary>Thread-safe holder for the most recent MCP client; raises <see cref="Changed"/> on any thread.</summary>
    public sealed class McpClientTracker
    {
        private readonly object _gate = new object();
        private McpClientInfo _current;

        public event EventHandler Changed;

        public McpClientInfo Current
        {
            get { lock (_gate) return _current; }
        }

        internal void Initialized(string name, string version, string protocolVersion)
        {
            lock (_gate)
                _current = new McpClientInfo
                {
                    Name = string.IsNullOrWhiteSpace(name) ? "MCP client" : name,
                    Version = version,
                    ProtocolVersion = protocolVersion,
                    LastSeenUtc = DateTime.UtcNow
                };
            Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void Touch()
        {
            var raise = false;
            lock (_gate)
            {
                if (_current != null)
                {
                    // Avoid flooding the UI: only notify when a minute has passed.
                    raise = DateTime.UtcNow - _current.LastSeenUtc > TimeSpan.FromMinutes(1);
                    _current.LastSeenUtc = DateTime.UtcNow;
                }
            }
            if (raise) Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
