using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.UI;
using MCP.Core;
using MCP.Commands;

namespace MCP
{
    /// <summary>
    /// Adds the "AI" panel to the "BIM Tools" ribbon tab. Buttons are thin <see cref="IExternalCommand"/>s that only open
    /// the console window or toggle the endpoint – all real work is done by the core.
    /// The Start / Stop button shows what a click will do: the start picture while the endpoint is
    /// stopped, the stop picture while it runs. The console button carries the product mark.
    /// </summary>
    internal static class RibbonBuilder
    {
        private const string TabName = "BIM Tools";
        private const string PanelName = "AI";

        private static PushButton _toggle;
        private static System.Windows.Threading.Dispatcher _ui;

        public static void Build(UIControlledApplication app)
        {
            try
            {
                try { app.CreateRibbonTab(TabName); }
                catch (Autodesk.Revit.Exceptions.ArgumentException) { /* the tab is already there: reuse it */ }

                var panel = app.GetRibbonPanels(TabName).FirstOrDefault(p => p.Name == PanelName)
                            ?? app.CreateRibbonPanel(TabName, PanelName);
                var assemblyPath = Assembly.GetExecutingAssembly().Location;

                AddButton(panel, "MCP_Console", "MCP\nConsole", typeof(ShowConsoleCommand), assemblyPath,
                    "Open the MCP console: endpoint status, request log, command catalog and a test runner.", "C", "HadyMark");

                _toggle = AddButton(panel, "MCP_Toggle", "MCP\nStart", typeof(ToggleServerCommand), assemblyPath,
                    "Start or stop the local MCP endpoint (http://localhost:PORT/mcp/).", "⏻");

                // Keep the button in step with the endpoint, whoever starts or stops it (ribbon or console).
                _ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                ShowState();
                if (McpHost.IsInitialised) McpHost.Current.Server.StatusChanged += (s, e) => _ui.BeginInvoke(new Action(ShowState));
            }
            catch (Exception ex)
            {
                // A ribbon failure must not prevent the endpoint from working.
                Logger.Error("Ribbon creation failed.", ex);
            }
        }

        /// <summary>Running: stop picture and "Stop". Stopped: start picture and "Start".</summary>
        private static void ShowState()
        {
            try
            {
                if (_toggle == null || !McpHost.IsInitialised) return;
                var server = McpHost.Current.Server;
                var running = server.IsRunning;
                var name = running ? "stop-sign" : "debug-start";

                var text = running ? "MCP\nStop" : "MCP\nStart";
                if (_toggle.ItemText != text) _toggle.ItemText = text;
                _toggle.ToolTip = running
                    ? $"Stop the local MCP endpoint ({server.Endpoint}). Assistants can no longer reach this Revit session."
                    : "Start the local MCP endpoint, so an assistant can reach this Revit session.";

                var large = Picture(name, 32);
                var small = Picture(name, 16);
                if (large != null) _toggle.LargeImage = large;
                if (small != null) _toggle.Image = small;
            }
            catch (Exception ex)
            {
                Logger.Error("Could not update the Start / Stop ribbon button.", ex);
            }
        }

        /// <summary>
        /// A picture from the DLL (Resources/&lt;name&gt;.png), scaled to the ribbon size and centred.
        /// Null when it cannot be read, so the drawn icon stays.
        /// </summary>
        private static ImageSource Picture(string name, int size)
        {
            try
            {
                using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("MCP.Ribbon." + name + ".png"))
                {
                    if (stream == null) return null;
                    var source = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);

                    var visual = new DrawingVisual();
                    RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
                    using (var dc = visual.RenderOpen())
                    {
                        var scale = Math.Min((double)size / source.PixelWidth, (double)size / source.PixelHeight);
                        double w = source.PixelWidth * scale, h = source.PixelHeight * scale;
                        dc.DrawImage(source, new Rect((size - w) / 2, (size - h) / 2, w, h));
                    }

                    var bmp = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
                    bmp.Render(visual);
                    bmp.Freeze();
                    return bmp;
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Ribbon picture '{name}' could not be read.", ex);
                return null;
            }
        }

        private static PushButton AddButton(RibbonPanel panel, string id, string text, Type command, string assemblyPath,
                                      string tooltip, string glyph, string picture = "none")
        {
            var data = new PushButtonData(id, text, assemblyPath, command.FullName)
            {
                ToolTip = tooltip,
                LargeImage = Picture(picture + "32", 32) ?? Icon(glyph, 32),
                Image = Picture(picture + "16", 16) ?? Icon(glyph, 16),
                AvailabilityClassName = typeof(AlwaysAvailable).FullName
            };
            var button = panel.AddItem(data) as PushButton;

            // F1 on the button opens the help page that ships beside the DLL.
            var help = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(assemblyPath) ?? string.Empty, "help.html");
            if (button != null && System.IO.File.Exists(help))
                button.SetContextualHelp(new ContextualHelp(ContextualHelpType.Url, help));
            return button;
        }

        /// <summary>Fallback icon: rounded square in Primary (#14213D) with a glyph in Surface (#D1D3D4).</summary>
        internal static ImageSource Icon(string glyph, int size)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var primary = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#14213D"));
                var surface = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D1D3D4"));
                var accent = new Pen(new SolidColorBrush((Color)ColorConverter.ConvertFromString("#C5CFD6")), size / 16.0);

                dc.DrawRoundedRectangle(primary, accent, new Rect(0.5, 0.5, size - 1, size - 1), size / 6.0, size / 6.0);

                var text = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                    size * 0.6, surface, 1.0);
                dc.DrawText(text, new Point((size - text.Width) / 2, (size - text.Height) / 2));
            }

            var bmp = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(visual);
            bmp.Freeze();
            return bmp;
        }
    }

    /// <summary>Keeps the buttons enabled even when no document is open (zero-document state).</summary>
    public sealed class AlwaysAvailable : IExternalCommandAvailability
    {
        public bool IsCommandAvailable(UIApplication applicationData, Autodesk.Revit.DB.CategorySet selectedCategories) => true;
    }
}
