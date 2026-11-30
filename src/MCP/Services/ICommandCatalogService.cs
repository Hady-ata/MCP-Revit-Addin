using System.Collections.Generic;
using System.Linq;
using MCP.Core;

namespace MCP.Services
{
    /// <summary>Plain description of a command (no Revit types) for UI and list_commands.</summary>
    public sealed class CommandInfo
    {
        public string Name { get; set; }
        public string Category { get; set; }
        public string Description { get; set; }
        public string ExampleParams { get; set; }
        public bool ModifiesModel { get; set; }
    }

    public interface ICommandCatalogService
    {
        IReadOnlyList<CommandInfo> GetCommands();
    }

    public sealed class CommandCatalogService : ICommandCatalogService
    {
        private readonly CommandRegistry _registry;

        public CommandCatalogService(CommandRegistry registry) => _registry = registry;

        public IReadOnlyList<CommandInfo> GetCommands() => _registry.All.Select(ToInfo).ToList();

        public static CommandInfo ToInfo(ICommandHandler h) => new CommandInfo
        {
            Name = h.Name,
            Category = h.Category,
            Description = h.Description,
            ExampleParams = h.ExampleParams,
            ModifiesModel = h.TransactionMode != TransactionMode.None
        };
    }
}
