using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MCP.Core;

namespace MCP.ViewModels
{
    /// <summary>
    /// Base for view-models that own commands (CommunityToolkit.Mvvm, as in the other ATA add-ins).
    ///
    /// Toolkit commands do not listen to WPF's <see cref="CommandManager.RequerySuggested"/>, so a
    /// button bound to one would keep its enabled state until told otherwise. Commands made with
    /// <see cref="Command"/> / <see cref="AsyncCommand"/> are re-queried whenever WPF suggests it
    /// (focus, input, <see cref="CommandManager.InvalidateRequerySuggested"/>), so can-execute lambdas
    /// simply read current state.
    /// </summary>
    public abstract class ViewModelBase : ObservableObject
    {
        private readonly List<IRelayCommand> _commands = new List<IRelayCommand>();

        // RequerySuggested holds its handlers weakly: the field keeps this one alive.
        private readonly EventHandler _requery;

        protected ViewModelBase()
        {
            _requery = (s, e) =>
            {
                foreach (var command in _commands) command.NotifyCanExecuteChanged();
            };
            CommandManager.RequerySuggested += _requery;
        }

        protected IRelayCommand Command(Action execute, Func<bool> canExecute = null)
        {
            var command = canExecute == null ? new RelayCommand(execute) : new RelayCommand(execute, canExecute);
            _commands.Add(command);
            return command;
        }

        /// <summary>
        /// Async command that is disabled while it runs. Exceptions are logged and never reach the WPF
        /// dispatcher, where an unhandled one would take Revit down.
        /// </summary>
        protected IAsyncRelayCommand AsyncCommand(Func<Task> execute, Func<bool> canExecute = null)
        {
            if (execute == null) throw new ArgumentNullException(nameof(execute));

            async Task Guarded()
            {
                try
                {
                    await execute();
                }
                catch (Exception ex)
                {
                    Logger.Error("UI command failed.", ex);
                }
            }

            var command = canExecute == null ? new AsyncRelayCommand(Guarded) : new AsyncRelayCommand(Guarded, canExecute);
            _commands.Add(command);
            return command;
        }

        /// <summary>Call from Dispose: stops re-querying the commands.</summary>
        protected void ReleaseCommands()
        {
            CommandManager.RequerySuggested -= _requery;
            _commands.Clear();
        }
    }
}
