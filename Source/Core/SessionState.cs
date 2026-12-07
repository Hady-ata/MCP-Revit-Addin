using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace MCP.Core
{
    /// <summary>
    /// What this Revit session looks like from outside: its documents, active view and whether it can
    /// take a request right now. Background threads (the HTTP listener, the health check that other
    /// sessions and the bridge call) read it without touching the Revit API.
    ///
    /// <see cref="Update"/> runs on Revit's main thread only: when a view is activated, when a document
    /// opens or closes, and around every request.
    /// </summary>
    public static class SessionState
    {
        private sealed class Snapshot
        {
            public string ActiveDocument;
            public string ActiveDocumentPath;
            public string ActiveView;
            public string[] OpenDocuments = new string[0];
        }

        private static volatile Snapshot _snapshot = new Snapshot();
        private static IntPtr _mainWindow;

        public static int ProcessId { get; } = Process.GetCurrentProcess().Id;

        public static string RevitVersion { get; private set; } = string.Empty;

        public static string AddinVersion { get; } =
            typeof(SessionState).Assembly.GetName().Version?.ToString() ?? "1.0.0.0";

        /// <summary>True while a request is running on Revit's main thread.</summary>
        public static volatile bool Executing;

        /// <summary>Called once from OnStartup.</summary>
        public static void Attach(UIControlledApplication application)
        {
            _mainWindow = application.MainWindowHandle;
            RevitVersion = application.ControlledApplication.VersionNumber;

            application.ViewActivated += (s, e) => Update(s as UIApplication);
            application.ControlledApplication.DocumentOpened += (s, e) => UpdateFrom(s);
            application.ControlledApplication.DocumentCreated += (s, e) => UpdateFrom(s);
            application.ControlledApplication.DocumentClosed += (s, e) => UpdateFrom(s);
        }

        /// <summary>
        /// True when Revit's main window is disabled, which is what Windows does to it while a modal
        /// dialog is open. Edit modes (sketch, placing elements) do not disable the window, so they
        /// are only seen as a request that Revit never picks up.
        /// </summary>
        /// <summary>Handle of Revit's main window; zero before startup.</summary>
        public static IntPtr MainWindow => _mainWindow;

        public static bool MainWindowBlocked => _mainWindow != IntPtr.Zero && !IsWindowEnabled(_mainWindow);

        public static bool Busy => MainWindowBlocked || Executing;

        /// <summary>Refreshes the snapshot. Main thread only; never throws.</summary>
        public static void Update(UIApplication app)
        {
            if (app == null) return;
            try
            {
                var active = app.ActiveUIDocument?.Document;
                var open = new List<string>();
                foreach (Document doc in app.Application.Documents)
                    if (!doc.IsLinked) open.Add(doc.Title);

                _snapshot = new Snapshot
                {
                    ActiveDocument = active?.Title,
                    ActiveDocumentPath = active?.PathName ?? string.Empty,
                    ActiveView = active?.ActiveView?.Name,
                    OpenDocuments = open.ToArray()
                };
            }
            catch (Exception ex)
            {
                // A document that is closing can refuse to be read; the next update corrects the snapshot.
                Logger.Warn("Session state not refreshed: " + ex.Message);
            }
        }

        private static void UpdateFrom(object sender)
        {
            try
            {
                if (sender is UIApplication ui) Update(ui);
                else if (sender is Autodesk.Revit.ApplicationServices.Application application) Update(new UIApplication(application));
            }
            catch (Exception ex)
            {
                Logger.Warn("Session state not refreshed: " + ex.Message);
            }
        }

        /// <summary>The entry this session contributes to list_revit_instances and to /health.</summary>
        public static Dictionary<string, object> Describe(int port, bool selected)
        {
            var s = _snapshot;
            var entry = new Dictionary<string, object>
            {
                ["pid"] = ProcessId,
                ["revitVersion"] = RevitVersion,
                ["port"] = port,
                ["selected"] = selected
            };
            if (s.ActiveDocument != null)
            {
                entry["activeDocument"] = s.ActiveDocument;
                entry["activeDocumentPath"] = s.ActiveDocumentPath;
                if (s.ActiveView != null) entry["activeView"] = s.ActiveView;
            }
            if (s.OpenDocuments.Length > 0) entry["openDocuments"] = s.OpenDocuments.ToArray();
            entry["busy"] = Busy;
            entry["addinVersion"] = AddinVersion;
            return entry;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowEnabled(IntPtr hWnd);
    }
}
