using System;
using System.Diagnostics;

namespace MCP.Core
{
    /// <summary>
    /// Debug-only helper: lets a debugger attach to Revit at add-in startup without Visual Studio having
    /// to pick the debug engine up front.
    ///
    /// Why: when VS launches Revit with F5 it must decide in advance between the .NET Framework and
    /// the CoreCLR debugger. If that decision does not match the Revit year (Revit 2025+ = .NET 8), VS
    /// aborts with "the target process loaded the CoreCLR runtime". With <see cref="Debugger.Launch"/>
    /// the process asks for a debugger once it is running, and VS detects the loaded runtime itself.
    ///
    /// Usage: start Revit with environment variable MCP_ATTACH_DEBUGGER=1 (the launch profile
    /// "Revit (attach at startup)" in Properties/launchSettings.json does this with Ctrl+F5), then pick
    /// the open Visual Studio instance in the "Choose Just-In-Time Debugger" dialog.
    /// Compiled out of Release builds.
    /// </summary>
    internal static class DebugAttach
    {
        public const string EnvironmentVariable = "MCP_ATTACH_DEBUGGER";

        [Conditional("DEBUG")]
        public static void AttachIfRequested()
        {
            try
            {
                if (Debugger.IsAttached) return;
                var flag = Environment.GetEnvironmentVariable(EnvironmentVariable);
                if (!string.Equals(flag, "1", StringComparison.Ordinal) &&
                    !string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase))
                    return;

                Logger.Info($"{EnvironmentVariable} is set – requesting a debugger (Debugger.Launch).");
                Debugger.Launch();
            }
            catch (Exception ex)
            {
                // Never block Revit startup because of the debugging aid.
                Logger.Warn("Debugger.Launch failed: " + ex.Message);
            }
        }
    }
}
