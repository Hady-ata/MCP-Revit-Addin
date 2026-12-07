namespace MCP.Core
{
    /// <summary>
    /// How the dispatcher wraps a handler in Revit transactions.
    /// </summary>
    public enum TransactionMode
    {
        /// <summary>Read-only: never opens a transaction (queries, exports, image capture).</summary>
        None,

        /// <summary>
        /// The dispatcher opens ONE named <c>Transaction</c> around <see cref="ICommandHandler.Execute"/>,
        /// commits on success and rolls back on any exception. Each request therefore shows up as a
        /// single, undoable entry ("MCP: create_wall") in Revit's Undo list.
        /// </summary>
        Auto,

        /// <summary>
        /// The handler manages transactions itself (e.g. <c>StairsEditScope</c>, <c>TransactionGroup</c>,
        /// changing the active view which must happen outside any transaction). Handlers using this mode
        /// MUST still wrap every model change in a Transaction they own.
        /// </summary>
        Manual
    }

    /// <summary>
    /// Contract for every command the add-in exposes.
    ///
    /// Adding a command:
    ///   1. Create a class deriving from <see cref="QueryCommandBase"/> (read-only) or
    ///      <see cref="ModelCommandBase"/> (modifies the model).
    ///   2. Give it a unique snake_case <see cref="Name"/>.
    ///   3. That's it – <see cref="CommandRegistry"/> discovers it by reflection at startup.
    ///
    /// Implementations must be stateless (one instance serves every request) and must only touch
    /// the Revit API inside <see cref="Execute"/>, which always runs on Revit's main thread.
    /// </summary>
    public interface ICommandHandler
    {
        /// <summary>Unique command name used by clients, e.g. "create_wall".</summary>
        string Name { get; }

        /// <summary>Human/LLM readable description including the accepted parameters.</summary>
        string Description { get; }

        /// <summary>Example "params" object (JSON) – surfaced by list_commands and the console UI.</summary>
        string ExampleParams { get; }

        /// <summary>Grouping used by the catalog ("Query", "Create", "Modify", ...).</summary>
        string Category { get; }

        TransactionMode TransactionMode { get; }

        /// <summary>
        /// JSON Schema of the arguments, published as the tool's <c>inputSchema</c>. Build it with
        /// <see cref="ToolSchema"/>.
        /// </summary>
        object InputSchema { get; }

        /// <summary>True when the tool can delete or overwrite model content (the <c>destructiveHint</c> annotation).</summary>
        bool Destructive { get; }

        /// <summary>Runs the command. Return value is serialised to JSON as the response "result".</summary>
        object Execute(CommandContext context);
    }
}
