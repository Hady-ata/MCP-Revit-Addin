using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;

namespace MCP.Core.Sketching
{
    /// <summary>
    /// A picture of a view with temporary things in it: a crop around some points and marks drawn as
    /// detail lines. Both are made inside a transaction that is rolled back, so the model is not changed.
    /// </summary>
    public static class ViewImage
    {
        /// <param name="cropTo">Points the picture should be cut around; null or empty for the whole view.</param>
        /// <param name="draw">Draws into the view before the picture is taken; may be null.</param>
        /// <returns>The file as path, bytes, mimeType and base64; null when the view cannot be exported.</returns>
        public static Dictionary<string, object> Capture(Document doc, View view, int pixels, IList<XYZ> cropTo, double marginFeet, Action draw, IList<string> warnings)
        {
            if (view.IsTemplate || !view.CanBePrinted || doc.IsModifiable || doc.IsReadOnly) return null;

            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "MCP", "Captures")).FullName;
            var prefix = Path.Combine(folder, "marks_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            var options = new ImageExportOptions
            {
                ExportRange = ExportRange.SetOfViews,
                FilePath = prefix,
                ZoomType = ZoomFitType.FitToPage,
                FitDirection = FitDirectionType.Horizontal,
                PixelSize = Math.Max(256, Math.Min(pixels, 4096)),
                HLRandWFViewsFileType = ImageFileType.PNG,
                ShadowViewsFileType = ImageFileType.PNG,
                ImageResolution = ImageResolution.DPI_150
            };
            options.SetViewsAndSheets(new List<ElementId> { view.Id });

            using (var transaction = new Transaction(doc, "MCP: picture of marks"))
            {
                transaction.Start();
                try
                {
                    if (cropTo != null && cropTo.Count > 0 && !(view is ViewSheet)) Crop(view, cropTo, marginFeet, warnings);
                    draw?.Invoke();
                    doc.Regenerate();
                    doc.ExportImage(options);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    warnings?.Add("No picture: " + ex.Message);
                    return null;
                }
                finally
                {
                    if (transaction.HasStarted() && !transaction.HasEnded()) transaction.RollBack();
                }
            }

            var file = new DirectoryInfo(folder).GetFiles(Path.GetFileName(prefix) + "*").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            if (file == null) return null;
            return new Dictionary<string, object>
            {
                ["path"] = file.FullName, ["bytes"] = file.Length, ["mimeType"] = "image/png", ["base64"] = Convert.ToBase64String(File.ReadAllBytes(file.FullName))
            };
        }

        private static void Crop(View view, IList<XYZ> points, double margin, IList<string> warnings)
        {
            try
            {
                var box = view.CropBox;
                if (box == null) return;
                var local = points.Select(p => box.Transform.Inverse.OfPoint(p)).ToList();
                view.CropBox = new BoundingBoxXYZ
                {
                    Transform = box.Transform,
                    Min = new XYZ(local.Min(p => p.X) - margin, local.Min(p => p.Y) - margin, box.Min.Z),
                    Max = new XYZ(local.Max(p => p.X) + margin, local.Max(p => p.Y) + margin, box.Max.Z)
                };
                view.CropBoxActive = true;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                warnings?.Add("The picture shows the whole view: it could not be cropped (" + ex.Message + ").");
            }
        }

        /// <summary>
        /// Draws strokes and labels into the view as detail lines and text, in the given colour. Call it
        /// inside <see cref="Capture"/>. What the view cannot take (a 3D view takes no detail lines) is skipped.
        /// </summary>
        public static void Draw(Document doc, ViewFrame frame, IEnumerable<Stroke> strokes, IEnumerable<Tuple<XYZ, string>> texts, Color color)
        {
            var view = frame.View;
            var settings = new OverrideGraphicSettings();
            settings.SetProjectionLineColor(color);
            settings.SetProjectionLineWeight(5);
            var textType = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);

            foreach (var stroke in strokes)
                try
                {
                    Curve curve;
                    if (stroke.Start != null)
                    {
                        XYZ a = frame.OnPlane(stroke.Start), b = frame.OnPlane(stroke.End);
                        if (a.DistanceTo(b) < doc.Application.ShortCurveTolerance) continue;
                        curve = Line.CreateBound(a, b);
                    }
                    else
                    {
                        XYZ min = frame.OnPlane(stroke.BoxMin), max = frame.OnPlane(stroke.BoxMax);
                        var across = max - min;
                        double rx = Math.Abs(across.DotProduct(frame.Right)) / 2, ry = Math.Abs(across.DotProduct(frame.Up)) / 2;
                        if (rx < 0.01 || ry < 0.01) continue;
                        curve = Ellipse.CreateCurve((min + max) / 2.0, rx, ry, frame.Right, frame.Up, 0, 2 * Math.PI);
                    }
                    var drawn = doc.Create.NewDetailCurve(view, curve);
                    view.SetElementOverrides(drawn.Id, settings);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // This view takes no detail lines here; the picture simply lacks this mark.
                }

            if (textType == ElementId.InvalidElementId) return;
            foreach (var text in texts)
                try
                {
                    var note = TextNote.Create(doc, view.Id, frame.OnPlane(text.Item1), text.Item2, textType);
                    view.SetElementOverrides(note.Id, settings);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // As above.
                }
        }
    }
}
