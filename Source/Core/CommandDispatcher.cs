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
        private readonly Func<bool> _previewChanges;

        public CommandDispatcher(CommandRegistry registry, Func<string> defaultUnits, Func<bool> previewChanges = null)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _defaultUnits = defaultUnits ?? (() => "mm");
            _previewChanges = previewChanges ?? (() => false);
        }

        public CommandRegistry Registry => _registry;

        /// <summary>True while a request is being executed: model changes made now are the assistant's, not the user's.</summary>
        public static bool Dispatching { get; private set; }

        public McpResponse Dispatch(UIApplication app, McpRequest request)
        {
            var sw = Stopwatch.StartNew();
            var warnings = new List<string>();
            McpResponse response;
            Dispatching = true;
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
            finally
            {
                Dispatching = false;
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
                    return RunInTransaction(context, name, () => handler.Execute(context));

                case TransactionMode.Manual:
                case TransactionMode.None:
                default:
                    return handler.Execute(context);
            }
        }

        /// <summary>
        /// Runs work as one undoable change, under 'Preview AI changes' when the user has it on. For
        /// handlers that decide at run time whether they need a transaction (library commands).
        /// </summary>
        internal object RunInTransaction(CommandContext context, string name, Func<object> work)
        {
            // Steps of a batch are reviewed as one change by whoever owns the batch, not one by one.
            var preview = _previewChanges() && !context.InsideBatch;
            ChangePreview.Begin();
            try
            {
                var result = TransactionRunner.Run(context.Document, name, work, context.Warnings, preview);
                return ChangePreview.Decorate(result);
            }
            catch (PreviewRolledBackException rolledBack)
            {
                return ChangePreview.RolledBack(rolledBack.Outcome);
            }
        }

        /// <summary>True when the user has 'Preview AI changes' on and this call is reviewed on its own.</summary>
        internal bool PreviewWanted(CommandContext context) => _previewChanges() && !context.InsideBatch;

        /// <summary>
        /// Runs work that opens its own transactions (a workflow) as one reviewed change when 'Preview AI
        /// changes' is on, else just runs it.
        /// </summary>
        internal object RunReviewed(CommandContext context, string name, Func<object> work)
        {
            if (!PreviewWanted(context) || context.Document.IsModifiable) return work();
            ChangePreview.Begin();
            try
            {
                return ChangePreview.Decorate(ChangePreview.Run(context.Document, name, work));
            }
            catch (PreviewRolledBackException rolledBack)
            {
                return ChangePreview.RolledBack(rolledBack.Outcome);
            }
        }

        /// <summary>Runs one of the compiled built-in commands with its own JSON arguments, as a call of its own.</summary>
        /// <param name="asStep">True when it is one step of a larger change (a workflow), which is reviewed as a whole.</param>
        internal object ExecuteBuiltIn(string method, CommandContext context, JsonElement arguments, bool asStep = false) =>
            ExecuteHandler(method, new CommandContext(context.UIApplication, arguments, context.DefaultUnits, this, context.Warnings, insideBatch: asStep));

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
