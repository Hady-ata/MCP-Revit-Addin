using System;
using Autodesk.Revit.UI;
using MCP.Services;

namespace MCP.Core
{
    /// <summary>
    /// The ONLY place where queued requests touch the Revit API.
    ///
    /// Revit calls <see cref="Execute"/> on its main thread, in a valid API context, some time after
    /// <c>ExternalEvent.Raise()</c> – as soon as Revit is idle (no modal dialog open, not in a
    /// sketch/edit mode, no other command running). Within this callback the add-in is allowed to
    /// read the model, start Transactions, change the active view, etc.
    ///
    /// Design notes:
    ///   * Requests are processed sequentially, preserving arrival order.
    ///   * At most <c>MaxRequestsPerCycle</c> requests are handled per callback; if more remain the
    ///     event re-raises itself so Revit can repaint / handle user input in between.
    ///   * Nothing may escape this method: Revit swallows exceptions from external events and the
    ///     waiting client would hang. <see cref="CommandDispatcher"/> already converts handler
    ///     exceptions; the outer catch is a last line of defence.
    /// </summary>
    public sealed class McpExternalEventHandler : IExternalEventHandler
    {
        private readonly RequestQueue _queue;
        private readonly CommandDispatcher _dispatcher;
        private readonly RequestLogService _log;
        private readonly Func<int> _maxPerCycle;

        public McpExternalEventHandler(RequestQueue queue, CommandDispatcher dispatcher, RequestLogService log, Func<int> maxPerCycle)
        {
            _queue = queue;
            _dispatcher = dispatcher;
            _log = log;
            _maxPerCycle = maxPerCycle ?? (() => 25);
        }

        public string GetName() => "MCP request processor";

        public void Execute(UIApplication app)
        {
            var processed = 0;
            var limit = _maxPerCycle();
            SessionState.Update(app);

            while (processed < limit && _queue.TryDequeue(out var request))
            {
                processed++;
                if (request.IsCancelled || !request.MarkStarted()) continue; // producer already gave up

                McpResponse response;
                SessionState.Executing = true;
                try
                {
                    response = _dispatcher.Dispatch(app, request);
                }
                catch (Exception ex)
                {
                    response = CommandDispatcher.ToErrorResponse(request.Id, request.Method, ex);
                }
                finally
                {
                    SessionState.Executing = false;
                }

                request.Completion.TrySetResult(response);
                SafeLog(request, response);
            }

            if (processed > 0) SessionState.Update(app);

            // More work than one cycle allows → ask Revit to call us again on the next idle.
            if (_queue.PendingCount > 0) _queue.RaiseAgain();
        }

        private void SafeLog(McpRequest request, McpResponse response)
        {
            try
            {
                _log?.Record(request, response);
            }
            catch (Exception ex)
            {
                Logger.Error("Request log failure.", ex);
            }
        }
    }
}
