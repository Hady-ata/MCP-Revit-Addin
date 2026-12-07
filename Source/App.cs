using System;
using Autodesk.Revit.UI;
using MCP.Compat;
using MCP.Core;
using MCP.Ribbon;

namespace MCP
{
    /// <summary>
    /// Revit entry point, registered through a standard .addin manifest
    /// (&lt;AddIn Type="Application"&gt; with FullClassName "MCP.App").
    ///
    /// ARCHITECTURE OVERVIEW
    /// ─────────────────────
    /// Revit's API is single-threaded: it may only be used on Revit's main thread, from inside an
    /// API context (a command, an event handler, or an external event). Requests from MCP clients
    /// arrive on background threads, so the add-in uses the ExternalEvent pattern:
    ///
    ///   1. Transport (Transport/)       – background threads receive JSON-RPC requests.
    ///   2. RequestQueue (Core/)         – thread-safe queue + ExternalEvent.Raise().
    ///   3. McpExternalEventHandler      – Revit calls it on the main thread when idle; it drains the
    ///                                     queue and hands each request to the dispatcher.
    ///   4. CommandDispatcher            – finds the ICommandHandler and applies its TransactionMode
    ///                                     (model changes → one named, undoable Transaction).
    ///   5. Commands/                    – small, stateless handlers grouped by concern
    ///                                     (Query, Parameters, Create, Modify, Views, Batch, Export).
    ///   6. MVVM UI (Mvvm/, ViewModels/, Views/, Resources/) – optional console window; talks to the
    ///                                     core only through Services/ interfaces.
    ///
    /// Multi-version: one code base compiled per Revit year (see MCP.csproj); API differences live in
    /// Compat/RevitCompat.cs.
    /// </summary>
    public sealed class App : IExternalApplication
    {
        public Result OnStartup(UIControlledApplication application)
        {
            // Debug builds only: optional "attach a debugger now" hook (see Core/DebugAttach.cs).
            DebugAttach.AttachIfRequested();

            try
            {
                Logger.Info($"MCP starting – built for Revit {RevitCompat.CompiledForRevit}, running in Revit " +
                            $"{application.ControlledApplication.VersionNumber} on {RevitCompat.RuntimeDescription}.");

                McpHost.Initialise(application);
                RibbonBuilder.Build(application);
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Logger.Error("MCP failed to start.", ex);
                return Result.Failed;
            }
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            try
            {
                if (McpHost.IsInitialised) McpHost.Current.Dispose();
                Logger.Info("MCP shut down.");
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Logger.Error("MCP shutdown error.", ex);
                return Result.Failed;
            }
        }
    }
}
