using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace MCP.Core
{
    /// <summary>
    /// Name → handler lookup. At startup <see cref="DiscoverFrom"/> instantiates every concrete
    /// <see cref="ICommandHandler"/> with a public parameterless constructor found in the assembly,
    /// so adding a new command is a matter of adding a new class file.
    /// External assemblies (plug-ins of the plug-in) can call <see cref="Register"/>.
    /// </summary>
    public sealed class CommandRegistry
    {
        private readonly Dictionary<string, ICommandHandler> _handlers =
            new Dictionary<string, ICommandHandler>(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new object();

        public void Register(ICommandHandler handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            lock (_gate)
            {
                if (_handlers.ContainsKey(handler.Name))
                    throw new InvalidOperationException($"A command named '{handler.Name}' is already registered.");
                _handlers[handler.Name] = handler;
            }
        }

        public int DiscoverFrom(Assembly assembly)
        {
            var count = 0;
            var types = assembly.GetTypes()
                .Where(t => typeof(ICommandHandler).IsAssignableFrom(t) && t.IsClass && !t.IsAbstract &&
                            t.GetConstructor(Type.EmptyTypes) != null)
                // Tools first: an older command that shares a tool's name gives way to it.
                .OrderBy(t => IsLegacyNamespace(t.Namespace)).ThenBy(t => t.FullName);

            foreach (var type in types)
            {
                try
                {
                    var handler = (ICommandHandler)Activator.CreateInstance(type);
                    if (IsLegacyNamespace(type.Namespace) && TryGet(handler.Name, out _)) continue;
                    Register(handler);
                    count++;
                }
                catch (Exception ex)
                {
                    // One broken handler must not prevent the others from loading.
                    Logger.Error($"Failed to register command handler {type.FullName}.", ex);
                }
            }
            return count;
        }

        /// <summary>
        /// The first generation of commands (get_elements, create_wall, batch, ...). They are no longer
        /// MCP tools: the tool surface follows docs/reference. They stay registered so the console's Run
        /// tab can still call them until they move into the command library.
        /// </summary>
        public static bool IsLegacy(ICommandHandler handler) => handler != null && IsLegacyNamespace(handler.GetType().Namespace);

        private static readonly string[] LegacyNamespaces =
        {
            "MCP.Core.Tools.Query", "MCP.Core.Tools.Create", "MCP.Core.Tools.Modify", "MCP.Core.Tools.Parameters",
            "MCP.Core.Tools.Views", "MCP.Core.Tools.Batch", "MCP.Core.Tools.Export"
        };

        private static bool IsLegacyNamespace(string ns) =>
            ns != null && LegacyNamespaces.Any(l => ns == l || ns.StartsWith(l + ".", StringComparison.Ordinal));

        public bool TryGet(string name, out ICommandHandler handler)
        {
            lock (_gate) return _handlers.TryGetValue(name ?? string.Empty, out handler);
        }

        public IReadOnlyList<ICommandHandler> All
        {
            get
            {
                lock (_gate)
                    return _handlers.Values.OrderBy(h => h.Category).ThenBy(h => h.Name).ToList();
            }
        }
    }
}
