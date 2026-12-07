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
    /// Adds the "AI" panel to the shared ATA "BIM Tools" ribbon tab. Buttons are thin <see cref="IExternalCommand"/>s that only open
    /// the console window or toggle the endpoint – all real work is done by the core.
    /// Icons are drawn at runtime in the company palette, so no image resources are needed.
    /// </summary>
    internal static class RibbonBuilder
    {
        private const string TabName = "BIM Tools";
        private const string PanelName = "AI";

        public static void Build(UIControlledApplication app)
        {
            try
            {
                try { app.CreateRibbonTab(TabName); }
                catch (Autodesk.Revit.Exceptions.ArgumentException) { /* another ATA add-in already made the tab: reuse it */ }

                var panel = app.GetRibbonPanels(TabName).FirstOrDefault(p => p.Name == PanelName)
                            ?? app.CreateRibbonPanel(TabName, PanelName);
                var assemblyPath = Assembly.GetExecutingAssembly().Location;

                AddButton(panel, "MCP_Console", "MCP\nConsole", typeof(ShowConsoleCommand), assemblyPath,
                    "Open the MCP console: endpoint status, request log, command catalog and a test runner.", "C");

                AddButton(panel, "MCP_Toggle", "MCP\nStart / Stop", typeof(ToggleServerCommand), assemblyPath,
                    "Start or stop the local MCP endpoint (http://localhost:PORT/mcp/).", "⏻");
            }
            catch (Exception ex)
            {
                // A ribbon failure must not prevent the endpoint from working.
                Logger.Error("Ribbon creation failed.", ex);
            }
        }

        private static void AddButton(RibbonPanel panel, string id, string text, Type command, string assemblyPath,
                                      string tooltip, string glyph)
        {
            var data = new PushButtonData(id, text, assemblyPath, command.FullName)
            {
                ToolTip = tooltip,
                LargeImage = Icon(glyph, 32),
                Image = Icon(glyph, 16),
                AvailabilityClassName = typeof(AlwaysAvailable).FullName
            };
            panel.AddItem(data);
        }

        /// <summary>Rounded square in Primary (#233744) with a glyph in Surface (#D1D3D4).</summary>
        internal static ImageSource Icon(string glyph, int size)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var primary = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#233744"));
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
