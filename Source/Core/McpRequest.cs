using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MCP.Core
{
    /// <summary>
    /// A unit of work travelling from a request source (HTTP transport, console window, tests)
    /// to the Revit main thread.
    ///
    /// Thread-safety contract:
    ///   * Created on any thread.
    ///   * Executed exactly once, on Revit's main thread, by <see cref="McpExternalEventHandler"/>.
    ///   * The producer awaits <see cref="Completion"/>; the completion source is created with
    ///     <see cref="TaskCreationOptions.RunContinuationsAsynchronously"/> so the producer's
    ///     continuation never runs inline on (and blocks) Revit's main thread.
    /// </summary>
    public sealed class McpRequest
    {
        private int _cancelled;

        public McpRequest(string method, JsonElement parameters, object id = null, string source = "unknown")
        {
            if (string.IsNullOrWhiteSpace(method))
                throw new ArgumentException("Method is required.", nameof(method));

            Method = method.Trim();
            // Clone detaches the element from its (disposable) JsonDocument so it can cross threads.
            Params = parameters.ValueKind == JsonValueKind.Undefined ? EmptyObject() : parameters.Clone();
            Id = id ?? Guid.NewGuid().ToString("N");
            Source = source;
            ReceivedUtc = DateTime.UtcNow;
            Completion = new TaskCompletionSource<McpResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>Client correlation id (JSON-RPC "id"). Echoed back in the response.</summary>
        public object Id { get; }

        /// <summary>Command name, e.g. "create_wall".</summary>
        public string Method { get; }

        /// <summary>Command parameters (always a JSON object, possibly empty).</summary>
        public JsonElement Params { get; }

        /// <summary>Where the request came from ("http", "console", ...). Used for logging only.</summary>
        public string Source { get; }

        public DateTime ReceivedUtc { get; }

        public TaskCompletionSource<McpResponse> Completion { get; }

        private readonly TaskCompletionSource<bool> _started =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Completes when Revit picks the request up on its main thread. While it is pending, Revit has
        /// not become idle since the request was queued: a dialog, an edit mode or another command is in the way.
        /// </summary>
        public Task Started => _started.Task;

        // 0 = queued, 1 = picked up by Revit, 2 = withdrawn before Revit picked it up.
        private int _state;

        /// <summary>Called on Revit's main thread. False when the request was withdrawn first: skip it.</summary>
        internal bool MarkStarted()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return false;
            _started.TrySetResult(true);
            return true;
        }

        /// <summary>
        /// Takes the request back if Revit has not picked it up yet. True means it will never run, so
        /// the caller may say that nothing was changed. False means it is running or has finished.
        /// </summary>
        public bool TryWithdraw(string reason)
        {
            if (Interlocked.CompareExchange(ref _state, 2, 0) != 0) return false;
            Interlocked.Exchange(ref _cancelled, 1);
            Completion.TrySetResult(McpResponse.Fail(Id, McpErrorCodes.Cancelled, reason));
            _started.TrySetResult(false);
            return true;
        }

        /// <summary>True when the producer gave up (timeout / shutdown) before execution started.</summary>
        public bool IsCancelled => Volatile.Read(ref _cancelled) == 1;

        /// <summary>
        /// Marks the request as abandoned. If it has not started yet the handler will skip it;
        /// if it is already running on the main thread it completes normally and the result is dropped.
        /// </summary>
        public void Cancel(string reason)
        {
            if (Interlocked.Exchange(ref _cancelled, 1) == 0)
            {
                Completion.TrySetResult(McpResponse.Fail(Id, McpErrorCodes.Cancelled, reason));
                _started.TrySetResult(false);
            }
        }

        private static JsonElement EmptyObject()
        {
            using (var doc = JsonDocument.Parse("{}"))
                return doc.RootElement.Clone();
        }
    }
}
