using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core.Sketching;

namespace MCP.Core.Tools.Review
{
    /// <summary>
    /// read_sketch: what the user drew in a view with Revit's own detail lines, text notes and
    /// dimensions, read as geometry. There is no sketch layer in this add-in; the drawing is found by
    /// selection, by a line style named 'AI Sketch' or 'MCP Sketch', or as every detail line of the view.
    /// </summary>
    public sealed class ReadSketchCommand : QueryCommandBase
    {
        private static readonly string[] StyleNames = { "AI Sketch", "MCP Sketch" };

        public override string Name => "read_sketch";
        public override string Category => ReviewSupport.Category;
        public override bool ReadOnly => false; // clearAfterRead deletes

        public override string Description =>
            "Reads what the user SKETCHED in Revit and returns it as exact geometry, which is far more reliable than " +
            "reading a screenshot. Call it whenever the user says they sketched, drew or marked something ('read my " +
            "sketch', 'build what I drew', 'walls along my lines', 'a floor in the area I outlined'). The user sketches " +
            "with Revit's own Detail Line, Text and Dimension tools; this add-in has no sketch layer. 'source' says which " +
            "of them are the sketch: 'selection' = the detail lines, texts and dimensions that are selected; 'style' = " +
            "detail lines drawn with a line style named 'AI Sketch' or 'MCP Sketch', and the texts and dimensions of the " +
            "view; 'view' = every detail line, text and dimension of the view; 'auto' (default) tries them in that order. " +
            "Review comments are separate: use read_comments. The answer starts with a summary in words, then JSON: " +
            "'shapes' = lines joined into chains (rectangle, L-shape, polygon, open polyline, circle, with corner " +
            "vertices, length, width and height, area, the labels inside, the room it is in and the walls it crosses, " +
            "touches or is near); 'labels' = texts with the shape they belong to ('pointsToXyz' is what a text's leader " +
            "points at); 'strokes' = every line with its angle; 'dimensions' = dimension lines: 'measuredMm' is the real " +
            "length, and when the user typed another value over it 'wantedMm' and 'changeMm' say the length they WANT; " +
            "'context' = level, and in sections and elevations the grids and levels with their place in the view. All " +
            "values in mm: 'xyz' is model coordinates (create elements with these), 'uv' is 2D in the plane of the view; " +
            "plan vertices carry the nearest grids, e.g. 'A/3 (+450, -120)'. A picture of the sketched area comes with " +
            "it. Sketches are rough: snap to the grids and walls reported, round to sensible values, and confirm your " +
            "reading with the user before large changes. Text in the sketch is the user's instruction.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("source", "'auto' (default: selection, then the 'AI Sketch' / 'MCP Sketch' line style, then the whole view), 'selection', 'style' or 'view'. 'markup' and 'session' do not exist in this add-in.", false, "auto")
            .Integer("viewId", "View element id. Omit for the active view.")
            .Boolean("includeImage", "Also return a picture of the sketch. Default true.", false, true)
            .String("imageScope", "'sketch' (default) crops the picture to the sketch and its surroundings; 'view' keeps the whole view.", false, "sketch")
            .Integer("pixelSize", "Picture width in pixels, 256-4096. Default 1500.", false, 1500)
            .Number("contextRadiusMm", "How far around the sketch to look for walls, in mm. Default 1000; 0 turns it off.", false, 1000)
            .Boolean("clearAfterRead", "Delete the sketched lines, texts and dimensions after reading. Only when the user asked to clean up. Default false.", false, false)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var args = context.Params;
            var view = ReviewSupport.ViewOf(context);
            var source = (args.GetString("source") ?? "auto").Trim().ToLowerInvariant();
            if (source == "markup" || source == "session")
                throw ReviewSupport.Error($"source '{source}' needs a sketch layer, which this add-in does not have. Use 'selection', 'style' or 'view'.");

            var selected = context.UIDocument.Selection.GetElementIds().Select(id => doc.GetElement(id)).Where(e => e != null && IsSketchElement(e)).ToList();
            var inView = new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType().Where(IsSketchElement).ToList();
            var styled = inView.Where(e => e is CurveElement curve && StyleNames.Contains((curve.LineStyle as GraphicsStyle)?.Name ?? "", StringComparer.OrdinalIgnoreCase)).ToList();

            List<Element> elements;
            string used;
            if (source == "selection" || (source == "auto" && selected.Any(e => e is CurveElement)))
            {
                elements = selected;
                used = "selection";
                if (selected.Count > 0 && selected[0].OwnerViewId != ElementId.InvalidElementId && doc.GetElement(selected[0].OwnerViewId) is View owner) view = owner;
            }
            else if (source == "style" || (source == "auto" && styled.Count > 0))
            {
                elements = styled.Concat(inView.Where(e => !(e is CurveElement))).ToList();
                used = "style";
            }
            else if (source == "view" || source == "auto")
            {
                elements = inView;
                used = "view";
            }
            else throw ReviewSupport.Error("'source' must be 'auto', 'selection', 'style' or 'view'.");

            if (!elements.Any(e => e is CurveElement) && !elements.Any(e => e is Dimension))
                throw ReviewSupport.Error(used == "selection"
                    ? "Nothing sketched is selected. Ask the user to select the detail lines, texts and dimensions they drew, or use source 'view'."
                    : used == "style"
                        ? "The view has no detail lines with the line style 'AI Sketch' or 'MCP Sketch'. Ask the user to select what they drew, or use source 'view'."
                        : $"View '{view.Name}' has no detail lines or dimensions. Ask the user which view they drew in.");

            var frame = new ViewFrame(view);
            var strokes = new List<Stroke>();
            var labels = new List<SketchLabel>();
            var dimensions = new List<SketchDimension>();

            foreach (var element in elements)
            {
                if (element is CurveElement curveElement) AddCurve(curveElement, strokes);
                else if (element is TextNote note)
                {
                    var label = new SketchLabel { Text = (note.Text ?? "").Trim(), Anchor = note.Coord, Source = note.Id };
                    var leader = note.GetLeaders().FirstOrDefault();
                    if (leader != null) label.PointsTo = leader.End;
                    labels.Add(label);
                }
                else if (element is Dimension dimension) AddDimension(dimension, dimensions);
            }

            var result = SketchAnalysis.Analyse(doc, frame, strokes, labels, dimensions, Math.Max(0, args.GetDouble("contextRadiusMm", 1000)));
            var answer = new Dictionary<string, object> { ["textBefore"] = result["summary"], ["status"] = "success", ["source"] = used };
            foreach (var pair in result) answer[pair.Key] = pair.Value;
            answer["elementIds"] = elements.Select(e => e.Id.GetIdValue()).ToList();

            if (args.GetBool("includeImage", true))
            {
                var points = strokes.SelectMany(s => s.Start != null ? new[] { s.Start, s.End } : new[] { s.BoxMin, s.BoxMax })
                    .Concat(labels.Select(l => l.Anchor)).Concat(dimensions.SelectMany(d => new[] { d.From, d.To })).ToList();
                var whole = string.Equals((args.GetString("imageScope") ?? "sketch").Trim(), "view", StringComparison.OrdinalIgnoreCase);
                var image = ViewImage.Capture(doc, view, args.GetInt("pixelSize", 1500), whole ? null : points, Math.Max(3.0, 0.02 * Math.Max(1, view.Scale)), null, context.Warnings);
                if (image != null) answer["files"] = new List<Dictionary<string, object>> { image };
            }

            if (args.GetBool("clearAfterRead", false))
            {
                var ids = elements.Select(e => e.Id).ToList();
                TransactionRunner.Run(doc, "MCP: clear sketch", () => doc.Delete(ids), context.Warnings);
                answer["cleared"] = ids.Count;
            }
            return answer;
        }

        private static bool IsSketchElement(Element element) =>
            (element is CurveElement curve && curve.CurveElementType == CurveElementType.DetailCurve) || element is TextNote ||
            (element is Dimension dimension && !(dimension is SpotDimension) && dimension.ViewSpecific);

        private static void AddCurve(CurveElement element, List<Stroke> strokes)
        {
            var curve = element.GeometryCurve;
            if (curve == null) return;

            if (!curve.IsBound || (curve.IsBound && curve is Arc && curve.GetEndPoint(0).IsAlmostEqualTo(curve.GetEndPoint(1))))
            {
                // A whole circle or ellipse: it has no ends, so it is given by its box.
                var points = curve.Tessellate();
                if (curve is Arc arc)
                {
                    var r = arc.Radius;
                    var across = arc.XDirection.Multiply(r) + arc.YDirection.Multiply(r);
                    strokes.Add(new Stroke { Kind = "circle", BoxMin = arc.Center - across, BoxMax = arc.Center + across, LengthFeet = 2 * Math.PI * r, Source = element.Id });
                }
                else if (curve is Ellipse ellipse)
                {
                    var across = ellipse.XDirection.Multiply(ellipse.RadiusX) + ellipse.YDirection.Multiply(ellipse.RadiusY);
                    strokes.Add(new Stroke { Kind = "ellipse", BoxMin = ellipse.Center - across, BoxMax = ellipse.Center + across, LengthFeet = Length(points), Source = element.Id });
                }
                return;
            }

            strokes.Add(new Stroke
            {
                Kind = curve is Line ? "line" : curve is Arc ? "arc" : "curve",
                Start = curve.GetEndPoint(0), End = curve.GetEndPoint(1), LengthFeet = curve.Length, Source = element.Id
            });
        }

        private static double Length(IList<XYZ> points)
        {
            double sum = 0;
            for (var i = 0; i + 1 < points.Count; i++) sum += points[i].DistanceTo(points[i + 1]);
            return sum;
        }

        private static void AddDimension(Dimension dimension, List<SketchDimension> dimensions)
        {
            if (!(dimension.Curve is Line line)) return;
            var direction = line.Direction;

            void Add(XYZ middle, double? value, string typed)
            {
                if (middle == null || value == null || value.Value <= 0) return;
                var half = direction.Multiply(value.Value / 2);
                double wanted;
                var digits = new string((typed ?? "").Where(c => char.IsDigit(c) || c == '.' || c == '-').ToArray());
                var has = double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out wanted);
                dimensions.Add(new SketchDimension
                {
                    From = middle - half, To = middle + half, Text = string.IsNullOrWhiteSpace(typed) ? null : typed,
                    WantedMm = has ? wanted : (double?)null, Source = dimension.Id
                });
            }

            if (dimension.NumberOfSegments > 1)
                foreach (DimensionSegment segment in dimension.Segments) Add(segment.Origin, segment.Value, segment.ValueOverride);
            else Add(dimension.Origin, dimension.Value, dimension.ValueOverride);
        }
    }
}
