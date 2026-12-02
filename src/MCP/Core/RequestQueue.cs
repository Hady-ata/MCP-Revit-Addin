using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Tasks;
using Autodesk.Revit.UI;

namespace MCP.Core
{
    /// <summary>
    /// The bridge between "any thread" and "Revit's main thread".
    ///
    ///   producer thread(s)                         Revit main thread
    ///   ──────────────────                         ─────────────────
    ///   SubmitAsync(request)
    ///     ├─ ConcurrentQueue.Enqueue ───────┐
    ///     └─ ExternalEvent.Raise()          │      (Revit becomes idle)
    ///                                       └────▶ McpExternalEventHandler.Execute(uiapp)
    ///                                                ├─ TryDequeue …
    ///                                                ├─ CommandDispatcher.Dispatch
    ///   await request.Completion  ◀──────────────────└─ Completion.TrySetResult(response)
    ///
    /// <c>ExternalEvent.Raise()</c> is the only Revit API member that is safe to call from a
    /// non-Revit thread. Raising while an event is already pending is harmless: the handler drains
    /// the whole queue (in bounded batches) each time it runs.
    /// </summary>
    public sealed class RequestQueue
    {
        private readonly ConcurrentQueue<McpRequest> _queue = new ConcurrentQueue<McpRequest>();
        private readonly Func<int> _maxLength;
        private ExternalEvent _externalEvent;
        private RevitWakeUp _wakeUp;
        private volatile bool _closed;

        public RequestQueue(Func<int> maxLength)
        {
            _maxLength = maxLength ?? (() => 500);
        }

        /// <summary>Raised (on the producer's thread) whenever the number of pending requests changes.</summary>
        public event EventHandler PendingCountChanged;

        public int PendingCount => _queue.Count;

        /// <summary>Wires the ExternalEvent. Must be created on Revit's main thread (OnStartup).</summary>
        public void Attach(ExternalEvent externalEvent) => _externalEvent = externalEvent;

        /// <summary>Wakes Revit's message loop after each Raise so background requests run promptly.</summary>
        public void AttachWakeUp(IntPtr revitMainWindow) => _wakeUp = new RevitWakeUp(revitMainWindow, () => _queue.Count);

        /// <summary>
        /// Enqueues a request and returns a task that completes with its response. The task never
        /// faults: failures are returned as error responses.
        /// </summary>
        public Task<McpResponse> SubmitAsync(McpRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));

            if (_closed || _externalEvent == null)
                return Task.FromResult(McpResponse.Fail(request.Id, McpErrorCodes.ServerBusy, "MCP is shutting down."));

            if (_queue.Count >= _maxLength())
                return Task.FromResult(McpResponse.Fail(request.Id, McpErrorCodes.ServerBusy,
                    "Too many pending requests – Revit is busy. Retry later."));

            _queue.Enqueue(request);
            PendingCountChanged?.Invoke(this, EventArgs.Empty);

            var raise = _externalEvent.Raise();
            if (raise == ExternalEventRequest.Denied || raise == ExternalEventRequest.TimedOut)
            {
                // The event will be retried by the next Raise() or by the handler re-raising itself;
                // log it so a stuck Revit (modal dialog, edit mode) is diagnosable.
                Logger.Warn($"ExternalEvent.Raise returned {raise}; request {request.Method} stays queued.");
            }

            // Revit only runs raised events when its message loop wakes up – nudge it (see RevitWakeUp).
            _wakeUp?.Nudge();

            return request.Completion.Task;
        }

        /// <summary>Convenience overload used by the console UI and tests.</summary>
        public Task<McpResponse> SubmitAsync(string method, JsonElement parameters, string source) =>
            SubmitAsync(new McpRequest(method, parameters, null, source));

        internal bool TryDequeue(out McpRequest request)
        {
            var ok = _queue.TryDequeue(out request);
            if (ok) PendingCountChanged?.Invoke(this, EventArgs.Empty);
            return ok;
        }

        internal void RaiseAgain()
        {
            _externalEvent?.Raise();
            _wakeUp?.Nudge();
        }

        /// <summary>Stops accepting work and fails everything still queued (Revit is closing).</summary>
        public void Close()
        {
            _closed = true;
            _wakeUp?.Dispose();
            while (_queue.TryDequeue(out var pending))
                pending.Cancel("Revit is shutting down.");
            PendingCountChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
