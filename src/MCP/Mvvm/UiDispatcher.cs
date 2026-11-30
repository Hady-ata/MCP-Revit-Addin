using System;
using System.Windows.Threading;

namespace MCP.Mvvm
{
    /// <summary>
    /// Marshals callbacks onto the UI thread that created the ViewModel. Core services raise events
    /// from background threads (transport) or the Revit main thread (request log); ViewModels wrap
    /// their handlers with <see cref="Post"/> so bound collections are only touched on the UI thread.
    /// </summary>
    public sealed class UiDispatcher
    {
        private readonly Dispatcher _dispatcher;

        public UiDispatcher() : this(Dispatcher.CurrentDispatcher)
        {
        }

        public UiDispatcher(Dispatcher dispatcher) => _dispatcher = dispatcher;

        public void Post(Action action)
        {
            if (action == null) return;
            if (_dispatcher == null || _dispatcher.CheckAccess()) action();
            else _dispatcher.BeginInvoke(action, DispatcherPriority.Background);
        }
    }
}
