using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.UI;

namespace MCP.Core
{
    /// <summary>
    /// Executes one request against its handler. MUST be called on Revit's main thread
    /// (only <see cref="McpExternalEventHandler"/> does so).
    ///
    /// Responsibilities:
    ///   * resolve the handler by name;
    ///   * build the <see cref="CommandContext"/>;
    ///   * apply the handler's <see cref="TransactionMode"/> (Auto → one undoable Transaction);
    ///   * convert every exception into a structured <see cref="McpResponse"/> – nothing escapes,
    ///     because an exception leaking out of IExternalEventHandler.Execute is swallowed by Revit
    ///     and the client would wait until timeout.
    /// </summary>
    public sealed class CommandDispatcher
    {
        private readonly CommandRegistry _registry;
        private readonly Func<string> _defaultUnits;

        public CommandDispatcher(CommandRegistry registry, Func<string> defaultUnits)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _defaultUnits = defaultUnits ?? (() => "mm");
        }

        public CommandRegistry Registry => _registry;

        public McpResponse Dispatch(UIApplication app, McpRequest request)
        {
            var sw = Stopwatch.StartNew();
            var warnings = new List<string>();
            McpResponse response;
            try
            {
                var context = new CommandContext(app, request.Params, _defaultUnits(), this, warnings, insideBatch: false);
                var result = ExecuteHandler(request.Method, context);
                response = McpResponse.Ok(request.Id, result, warnings);
            }
            catch (Exception ex)
            {
                response = ToErrorResponse(request.Id, request.Method, ex);
                if (warnings.Count > 0) response.Warnings = warnings;
            }

            response.DurationMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
            return response;
        }

        /// <summary>
        /// Resolves and runs a handler inside the transaction mode it declares. Also used by the
        /// batch command to run its steps (each step becomes a Transaction inside the batch's
        /// TransactionGroup).
        /// </summary>
        internal object ExecuteHandler(string method, CommandContext context)
        {
            if (!_registry.TryGet(method, out var handler))
            {
                throw new McpException(McpErrorCodes.MethodNotFound, $"Unknown command '{method}'.",
                    new { availableCommands = _registry.All.Select(h => h.Name).ToList() });
            }

            switch (handler.TransactionMode)
            {
                case TransactionMode.Auto:
                    var name = (handler as ModelCommandBase)?.TransactionName ?? "MCP: " + handler.Name;
                    return TransactionRunner.Run(context.Document, name, () => handler.Execute(context), context.Warnings);

                case TransactionMode.Manual:
                case TransactionMode.None:
                default:
                    return handler.Execute(context);
            }
        }

        internal static McpResponse ToErrorResponse(object id, string method, Exception ex)
        {
            switch (ex)
            {
                case McpException mcp:
                    Logger.Warn($"{method}: {mcp.Message}");
                    return McpResponse.Fail(id, mcp.Code, mcp.Message, mcp.Data2);

                case Autodesk.Revit.Exceptions.ApplicationException revit:
                    // ArgumentException, InvalidOperationException, ... thrown by the Revit API.
                    Logger.Warn($"{method}: Revit API error {revit.GetType().Name}: {revit.Message}");
                    return McpResponse.Fail(id, McpErrorCodes.RevitApiError, revit.Message, new { exception = revit.GetType().Name });

                case JsonException json:
                    return McpResponse.Fail(id, McpErrorCodes.InvalidParams, "Invalid JSON parameters: " + json.Message);

                case ArgumentException arg:
                    return McpResponse.Fail(id, McpErrorCodes.InvalidParams, arg.Message);

                default:
                    Logger.Error($"{method}: unhandled exception.", ex);
                    return McpResponse.Fail(id, McpErrorCodes.InternalError, ex.Message, new { exception = ex.GetType().Name });
            }
        }
    }
}
