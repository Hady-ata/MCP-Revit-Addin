using System;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using MCP.Core;
using MCP.Services;
using MCP.Services.Llm;
using MCP.ViewModels;
using MCP.UI;

namespace MCP.Commands
{
    /// <summary>
    /// Opens (or re-activates) the modeless MCP console. The window is the View, its DataContext is
    /// a <see cref="McpConsoleViewModel"/> built from service interfaces – no Revit API in the UI.
    /// </summary>
    [Transaction(Autodesk.Revit.Attributes.TransactionMode.ReadOnly)]
    [Regeneration(RegenerationOption.Manual)]
    public sealed class ShowConsoleCommand : IExternalCommand
    {
        private static McpConsoleWindow _window;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                if (_window != null)
                {
                    if (_window.WindowState == System.Windows.WindowState.Minimized)
                        _window.WindowState = System.Windows.WindowState.Normal;
                    _window.Activate();
                    return Result.Succeeded;
                }

                var host = McpHost.Current;
                McpConsoleWindow window = null;
                var prompt = new WpfDialogService(() => window);
                var assistant = new AssistantViewModel(host.Server, host.Secrets, host.ClaudeSetup, host.Settings, prompt,
                    () => new ClaudeCompanionAssistant(
                        host.ClaudeSetup.CompanionPath,
                        host.Secrets.GetApiKey,
                        () => host.Server.Endpoint,
                        () => host.Settings.ClaudeModel,
                        () => host.Settings.AuthToken));
                var viewModel = new McpConsoleViewModel(host.Server, host.RequestLog, host.Catalog, assistant, host.Settings);
                window = new McpConsoleWindow(viewModel);
                _window = window;

                // Parent the WPF window to Revit so it minimises / stays on top with Revit.
                new WindowInteropHelper(_window) { Owner = commandData.Application.MainWindowHandle };
                _window.Closed += (s, e) =>
                {
                    viewModel.Dispose();
                    _window = null;
                };
                _window.Show();
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Logger.Error("Could not open MCP console.", ex);
                message = ex.Message;
                return Result.Failed;
            }
        }
    }

    /// <summary>Starts or stops the local endpoint.</summary>
    [Transaction(Autodesk.Revit.Attributes.TransactionMode.ReadOnly)]
    [Regeneration(RegenerationOption.Manual)]
    public sealed class ToggleServerCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                var server = McpHost.Current.Server;
                if (server.IsRunning) server.Stop();
                else server.Start();

                TaskDialog.Show("MCP", server.IsRunning
                    ? $"MCP endpoint is running at {server.Endpoint}"
                    : "MCP endpoint is stopped." + (server.LastError != null ? "\n\n" + server.LastError : string.Empty));
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Logger.Error("Toggle server failed.", ex);
                message = ex.Message;
                return Result.Failed;
            }
        }
    }
}
