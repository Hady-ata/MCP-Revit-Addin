using System.Collections.Generic;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using MCP.Core.Utilities;

namespace MCP.Core
{
    /// <summary>
    /// Everything a handler needs for one execution. Created by <see cref="CommandDispatcher"/> on
    /// Revit's main thread; never stored beyond the call (Revit API objects are only valid inside
    /// the API context that produced them).
    /// </summary>
    public sealed class CommandContext
    {
        internal CommandContext(UIApplication uiApplication, JsonElement parameters, string defaultUnits,
                                CommandDispatcher dispatcher, IList<string> warnings, bool insideBatch)
        {
            UIApplication = uiApplication;
            Dispatcher = dispatcher;
            Warnings = warnings ?? new List<string>();
            InsideBatch = insideBatch;

            // "units" may be given per request; otherwise the configured default is used.
            var probe = new ParamReader(parameters, new UnitConverter("ft"));
            Units = new UnitConverter(probe.GetString("units", defaultUnits));
            Params = new ParamReader(parameters, Units);
            DefaultUnits = defaultUnits;
        }

        public UIApplication UIApplication { get; }

        public UIDocument UIDocument => UIApplication?.ActiveUIDocument;

        public bool HasDocument => UIDocument?.Document != null;

        /// <summary>Active document. Throws a "no active document" McpException when none is open.</summary>
        public Document Document => UIDocument?.Document ?? throw McpException.NoDocument();

        public ParamReader Params { get; }

        public UnitConverter Units { get; }

        /// <summary>Warnings collected from Revit's failure processing; returned with the response.</summary>
        public IList<string> Warnings { get; }

        internal CommandDispatcher Dispatcher { get; }

        internal string DefaultUnits { get; }

        /// <summary>True when executing as a step of the batch command (nested batches are refused).</summary>
        public bool InsideBatch { get; }

        /// <summary>Creates a context for a nested command (used by the batch command).</summary>
        internal CommandContext CreateChild(JsonElement parameters) =>
            new CommandContext(UIApplication, parameters, Units.Symbol, Dispatcher, Warnings, insideBatch: true);
    }
}
