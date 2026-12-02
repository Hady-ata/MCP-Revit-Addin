using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace MCP.Core
{
    /// <summary>
    /// Makes Revit process raised ExternalEvents while it is in the background.
    ///
    /// Why: Revit runs pending external events from its idle step, which only happens after its message
    /// loop has processed a window message. When the user works in another app (e.g. Claude Desktop),
    /// Revit receives no messages, so a raised event waits until the mouse moves over Revit – MCP tool
    /// calls then appear to hang and time out, while tools/list (answered off the main thread) works.
    ///
    /// Fix: after each Raise(), post a harmless WM_NULL to Revit's main window, which wakes its message loop
    /// and triggers the idle step. While requests stay pending the nudge repeats every 250 ms.
    /// PostMessage is a thread-safe Win32 call; no Revit API is used off the main thread.
    /// </summary>
    internal sealed class RevitWakeUp : IDisposable
    {
        private const uint WM_NULL = 0x0000;
        private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan SlowWarning = TimeSpan.FromSeconds(10);

        private readonly IntPtr _window;
        private readonly Func<int> _pending;
        private readonly Timer _timer;
        private readonly object _gate = new object();
        private bool _running;
        private DateTime _pendingSinceUtc;
        private bool _warned;

        public RevitWakeUp(IntPtr revitMainWindow, Func<int> pendingCount)
        {
            _window = revitMainWindow;
            _pending = pendingCount;
            _timer = new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
        }

        /// <summary>Call right after ExternalEvent.Raise().</summary>
        public void Nudge()
        {
            Post();
            lock (_gate)
            {
                if (_running) return;
                _running = true;
                _warned = false;
                _pendingSinceUtc = DateTime.UtcNow;
                _timer.Change(Interval, Interval);
            }
        }

        private void Tick()
        {
            if (_pending() == 0)
            {
                lock (_gate)
                {
                    _running = false;
                    _timer.Change(Timeout.Infinite, Timeout.Infinite);
                }
                return;
            }

            Post();

            if (!_warned && DateTime.UtcNow - _pendingSinceUtc > SlowWarning)
            {
                _warned = true;
                Logger.Warn("MCP requests have been waiting for Revit for more than 10 s. " +
                            "A modal dialog, an edit mode (sketch, in-place family) or a running command is blocking the API.");
            }
        }

        private void Post()
        {
            if (_window == IntPtr.Zero || Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            try
            {
                PostMessage(_window, WM_NULL, IntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                // Not on Windows – nothing to wake.
            }
        }

        public void Dispose() => _timer.Dispose();

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    }
}
