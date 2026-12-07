using System;
using System.Collections.Generic;
using MCP.Core;

namespace MCP.Services
{
    /// <summary>Immutable record of a processed request (UI-friendly, contains no Revit objects).</summary>
    public sealed class RequestLogEntry
    {
        public DateTime Timestamp { get; set; }
        public string RequestId { get; set; }
        public string Method { get; set; }
        public string Source { get; set; }
        public bool Success { get; set; }
        public double DurationMs { get; set; }
        public string ErrorMessage { get; set; }
        public int WarningCount { get; set; }
    }

    /// <summary>Observable history of processed requests, consumed by the console ViewModel.</summary>
    public interface IRequestLogService
    {
        /// <summary>Raised on the thread that processed the request (Revit main thread).</summary>
        event EventHandler<RequestLogEntry> EntryAdded;

        IReadOnlyList<RequestLogEntry> Snapshot();

        void Clear();
    }

    /// <summary>Bounded in-memory ring buffer + file log.</summary>
    public sealed class RequestLogService : IRequestLogService
    {
        private const int Capacity = 1000;
        private readonly LinkedList<RequestLogEntry> _entries = new LinkedList<RequestLogEntry>();
        private readonly object _gate = new object();

        public event EventHandler<RequestLogEntry> EntryAdded;

        internal void Record(McpRequest request, McpResponse response)
        {
            var entry = new RequestLogEntry
            {
                Timestamp = DateTime.Now,
                RequestId = request.Id?.ToString(),
                Method = request.Method,
                Source = request.Source,
                Success = response.Success,
                DurationMs = response.DurationMs,
                ErrorMessage = response.Error?.Message,
                WarningCount = response.Warnings?.Count ?? 0
            };

            lock (_gate)
            {
                _entries.AddLast(entry);
                while (_entries.Count > Capacity) _entries.RemoveFirst();
            }

            Logger.Info($"{entry.Source}:{entry.Method} → {(entry.Success ? "OK" : "FAIL " + entry.ErrorMessage)} ({entry.DurationMs} ms)");
            EntryAdded?.Invoke(this, entry);
        }

        public IReadOnlyList<RequestLogEntry> Snapshot()
        {
            lock (_gate) return new List<RequestLogEntry>(_entries);
        }

        public void Clear()
        {
            lock (_gate) _entries.Clear();
        }
    }
}
