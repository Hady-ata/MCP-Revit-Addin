namespace MCP.Core
{
    /// <summary>Common plumbing for all handlers.</summary>
    public abstract class CommandBase : ICommandHandler
    {
        public abstract string Name { get; }
        public abstract string Description { get; }
        public virtual string ExampleParams => "{}";
        public abstract string Category { get; }
        public abstract TransactionMode TransactionMode { get; }
        public virtual object InputSchema => ToolSchema.Open;
        public virtual bool Destructive => false;

        /// <summary>Published as readOnlyHint. A tool that needs no transaction but still acts on Revit (selection, the open view) says false.</summary>
        public virtual bool ReadOnly => TransactionMode == TransactionMode.None && !Destructive;
        public abstract object Execute(CommandContext context);
    }

    /// <summary>
    /// Base for read-only commands. No transaction is opened, so these handlers must never
    /// modify the document (Revit would throw "modification outside of transaction").
    /// </summary>
    public abstract class QueryCommandBase : CommandBase
    {
        public override string Category => "Query";
        public override TransactionMode TransactionMode => TransactionMode.None;
    }

    /// <summary>
    /// Base for model-modifying commands. The dispatcher wraps <see cref="ICommandHandler.Execute"/> in a single
    /// named Transaction (see <see cref="TransactionRunner"/>), so implementations only contain the
    /// Revit API calls – no Start/Commit/RollBack boilerplate – and every request is one undo step.
    /// </summary>
    public abstract class ModelCommandBase : CommandBase
    {
        public override TransactionMode TransactionMode => TransactionMode.Auto;

        /// <summary>Name shown in Revit's Undo/Redo drop-down.</summary>
        public virtual string TransactionName => "MCP: " + Name;
    }
}
