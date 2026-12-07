using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core.Recording;

namespace MCP.Core.Sketching
{
    /// <summary>One drawn line or curve of a sketch or of a comment's mark. Points are in Revit's feet.</summary>
    public sealed class Stroke
    {
        public string Tag, Kind = "line", Color;
        public XYZ Start, End;

        /// <summary>For closed curves with no ends (circle, ellipse): the two opposite corners of their box.</summary>
        public XYZ BoxMin, BoxMax;

        public double LengthFeet;
        public int? Comment;

        /// <summary>Strokes with the same group are one shape that is already known (a comment's mark).</summary>
        public string Group, GroupShape;

        public ElementId Source;
    }

    public sealed class SketchLabel
    {
        public string Tag, Text;
        public XYZ Anchor, PointsTo;
        public int? Comment;
        public ElementId Source;
    }

    public sealed class SketchDimension
    {
        public XYZ From, To;
        public double? WantedMm;
        public string Text;
        public int? Comment;
        public ElementId Source;
    }

    /// <summary>The plane of a view: a model point as (u, v) millimetres along its right and up directions.</summary>
    public sealed class ViewFrame
    {
        public readonly View View;
        public readonly XYZ Origin, Right, Up, Normal;

        public ViewFrame(View view)
        {
            View = view;
            if (view is ViewSheet)
            {
                Origin = XYZ.Zero;
                Right = XYZ.BasisX;
                Up = XYZ.BasisY;
                Normal = XYZ.BasisZ;
            }
            else
            {
                Origin = view.Origin ?? XYZ.Zero;
                Right = view.RightDirection ?? XYZ.BasisX;
                Up = view.UpDirection ?? XYZ.BasisY;
                Normal = view.ViewDirection ?? XYZ.BasisZ;
            }
        }

        /// <summary>True when the view looks straight down or up: u, v are then model x, y.</summary>
        public bool IsPlan => Math.Abs(Normal.Z) > 0.999;

        public P2 Uv(XYZ point)
        {
            var d = point - Origin;
            return new P2(d.DotProduct(Right) * 304.8, d.DotProduct(Up) * 304.8);
        }

        /// <summary>The point moved onto the plane of the view, where detail lines can be drawn.</summary>
        public XYZ OnPlane(XYZ point) => point - Normal.Multiply((point - Origin).DotProduct(Normal));
    }

    public struct P2
    {
        public readonly double U, V;

        public P2(double u, double v)
        {
            U = u;
            V = v;
        }

        public double DistanceTo(P2 other) => Math.Sqrt((U - other.U) * (U - other.U) + (V - other.V) * (V - other.V));
        public double[] ToArray() => new[] { Math.Round(U, 1), Math.Round(V, 1) };
    }

    /// <summary>
    /// Turns strokes, labels and dimensions into what was meant: strokes joined into shapes, the label
    /// each shape carries, and what of the model lies at or near a shape. All output is in mm.
    /// </summary>
    public static class SketchAnalysis
    {
        private sealed class Shape
        {
            public string Tag, Kind, Description;
            public int? Comment;
            public List<Stroke> Strokes = new List<Stroke>();
            public List<XYZ> Vertices = new List<XYZ>();
            public List<P2> Uv = new List<P2>();
            public bool Closed;
            public readonly List<string> Labels = new List<string>();
            public Dictionary<string, object> Row;
        }

        public static double[] Mm(XYZ p) => new[] { Math.Round(p.X * 304.8, 1), Math.Round(p.Y * 304.8, 1), Math.Round(p.Z * 304.8, 1) };

        /// <param name="commentLines">One summary line per comment, given the shapes it owns; null for a sketch.</param>
        public static Dictionary<string, object> Analyse(Document doc, ViewFrame frame, List<Stroke> strokes, List<SketchLabel> labels,
            List<SketchDimension> dimensions, double contextRadiusMm, Func<Dictionary<int, List<string>>, List<string>> commentLines = null)
        {
            var view = frame.View;
            var scale = view is ViewSheet ? 1 : Math.Max(1, view.Scale);
            var tolerance = Math.Max(50.0, 2.0 * scale); // 2 mm on paper

            for (var i = 0; i < strokes.Count; i++) strokes[i].Tag = "S" + (i + 1);
            for (var i = 0; i < labels.Count; i++) labels[i].Tag = "T" + (i + 1);

            var shapes = Shapes(frame, strokes, tolerance);
            for (var i = 0; i < shapes.Count; i++) shapes[i].Tag = "C" + (i + 1);

            var grids = frame.IsPlan && !(view is ViewSheet);
            var walls = grids && contextRadiusMm > 0 ? Walls(doc, frame) : new List<WallLine>();

            foreach (var shape in shapes) shape.Row = Describe(doc, frame, shape, walls, grids, tolerance, contextRadiusMm);

            // A label belongs to the shape it sits in, else to the nearest one.
            var labelRows = new List<object>();
            foreach (var label in labels)
            {
                var at = frame.Uv(label.Anchor);
                var owner = shapes.FirstOrDefault(s => s.Closed && Inside(s.Uv, at) && (label.Comment == null || s.Comment == label.Comment))
                            ?? shapes.Where(s => label.Comment == null || s.Comment == label.Comment).OrderBy(s => Distance(s.Uv, at)).FirstOrDefault();
                owner?.Labels.Add(label.Tag);

                var row = new Dictionary<string, object> { ["tag"] = label.Tag, ["text"] = label.Text, ["uv"] = at.ToArray(), ["xyz"] = Mm(label.Anchor) };
                if (label.Comment != null) row["comment"] = label.Comment;
                if (label.PointsTo != null)
                {
                    row["pointsToUv"] = frame.Uv(label.PointsTo).ToArray();
                    row["pointsToXyz"] = Mm(label.PointsTo);
                    if (grids) row["pointsToGrid"] = StepRecorder.GridPosition(doc, label.PointsTo);
                }
                if (owner != null) row["shape"] = owner.Tag;
                labelRows.Add(row);
            }
            foreach (var shape in shapes.Where(s => s.Labels.Count > 0)) shape.Row["labels"] = shape.Labels;

            List<object> dimensionRows = null;
            if (dimensions.Count > 0)
            {
                dimensionRows = new List<object>();
                foreach (var dimension in dimensions)
                {
                    var measured = Math.Round(dimension.From.DistanceTo(dimension.To) * 304.8, 1);
                    var row = new Dictionary<string, object>
                    {
                        ["fromUv"] = frame.Uv(dimension.From).ToArray(), ["toUv"] = frame.Uv(dimension.To).ToArray(),
                        ["fromXyz"] = Mm(dimension.From), ["toXyz"] = Mm(dimension.To), ["measuredMm"] = measured
                    };
                    if (dimension.Comment != null) row["comment"] = dimension.Comment;
                    if (!string.IsNullOrWhiteSpace(dimension.Text)) row["text"] = dimension.Text;
                    if (dimension.WantedMm != null)
                    {
                        row["wantedMm"] = dimension.WantedMm;
                        row["changeMm"] = Math.Round(dimension.WantedMm.Value - measured, 1);
                    }
                    dimensionRows.Add(row);
                }
            }

            var strokeRows = strokes.Select(s => StrokeRow(frame, s)).ToList();

            var level = view.GenLevel;
            var context = new Dictionary<string, object> { ["joinToleranceMm"] = tolerance };
            if (level != null) context["level"] = new Dictionary<string, object> { ["name"] = level.Name, ["elevationMm"] = Math.Round(level.Elevation * 304.8, 1) };
            if (!frame.IsPlan && !(view is ViewSheet)) Vertical(doc, frame, context);

            // ── the summary, in words ──
            var lines = new List<string>
            {
                $"Sketch in view '{view.Name}' ({view.ViewType}, 1:{scale}{(level == null ? "" : $", level '{level.Name}'")}): " +
                $"{strokes.Count} stroke(s), {shapes.Count} shape(s), {labels.Count} label(s). Coordinates in mm; 'uv' = 2D in the view plane, 'xyz' = model."
            };
            if (commentLines != null)
            {
                var owned = shapes.Where(s => s.Comment != null).GroupBy(s => s.Comment.Value)
                    .ToDictionary(g => g.Key, g => g.Select(s => s.Tag + " " + s.Description).ToList());
                lines.AddRange(commentLines(owned));
            }
            foreach (var shape in shapes) lines.Add(Sentence(shape, labels));
            foreach (var label in labels.Where(l => !shapes.Any(s => s.Labels.Contains(l.Tag))))
                lines.Add($"{label.Tag}: text \"{label.Text}\"" + (label.PointsTo == null ? "" : " with an arrow"));
            if (dimensionRows != null)
                foreach (var row in dimensionRows.Cast<Dictionary<string, object>>())
                    lines.Add("Dimension: measures " + F(row["measuredMm"]) + " mm" + (row.ContainsKey("wantedMm") ? ", wanted " + F(row["wantedMm"]) + " mm (change " + F(row["changeMm"]) + ")" : ""));

            return new Dictionary<string, object>
            {
                ["summary"] = string.Join("\r\n", lines),
                ["view"] = new Dictionary<string, object>
                {
                    ["id"] = view.Id.GetIdValue(), ["name"] = view.Name, ["type"] = view.ViewType.ToString(), ["scale"] = scale,
                    ["rightDirection"] = new[] { frame.Right.X, frame.Right.Y, frame.Right.Z },
                    ["upDirection"] = new[] { frame.Up.X, frame.Up.Y, frame.Up.Z },
                    ["originXyz"] = Mm(frame.Origin)
                },
                ["shapes"] = shapes.Select(s => (object)s.Row).ToList(),
                ["labels"] = labelRows,
                ["dimensions"] = dimensionRows,
                ["strokes"] = strokeRows,
                ["context"] = context
            };
        }

        private static string F(object number) => Convert.ToDouble(number, CultureInfo.InvariantCulture).ToString("0.#", CultureInfo.InvariantCulture);

        private static object StrokeRow(ViewFrame frame, Stroke s)
        {
            var row = new Dictionary<string, object> { ["tag"] = s.Tag, ["kind"] = s.Kind, ["lengthMm"] = Math.Round(s.LengthFeet * 304.8, 1) };
            if (s.Start != null)
            {
                P2 a = frame.Uv(s.Start), b = frame.Uv(s.End);
                row["startUv"] = a.ToArray();
                row["endUv"] = b.ToArray();
                row["startXyz"] = Mm(s.Start);
                row["endXyz"] = Mm(s.End);
                var angle = Math.Atan2(b.V - a.V, b.U - a.U) * 180.0 / Math.PI;
                if (angle < 0) angle += 180;
                if (angle >= 179.95) angle = 0;
                row["angleDeg"] = Math.Round(angle, 1);
                row["orientation"] = angle < 5 || angle > 175 ? "horizontal" : Math.Abs(angle - 90) < 5 ? "vertical" : "diagonal";
            }
            else
            {
                row["boxMinXyz"] = Mm(s.BoxMin);
                row["boxMaxXyz"] = Mm(s.BoxMax);
            }
            if (s.Comment != null) row["comment"] = s.Comment;
            if (s.Color != null) row["color"] = s.Color;
            if (s.Source != null) row["elementId"] = s.Source.GetIdValue();
            return row;
        }

        // ───────────────────────────── strokes into shapes ─────────────────────────────

        private static List<Shape> Shapes(ViewFrame frame, List<Stroke> strokes, double tolerance)
        {
            var shapes = new List<Shape>();

            // Marks of comments: the shape is known.
            foreach (var group in strokes.Where(s => s.Group != null).GroupBy(s => s.Group))
            {
                var first = group.First();
                var shape = new Shape { Comment = first.Comment, Description = first.GroupShape, Strokes = group.ToList() };
                if (first.Start == null) Box(shape, frame, first);
                else
                {
                    shape.Vertices.Add(first.Start);
                    foreach (var stroke in group) shape.Vertices.Add(stroke.End);
                    shape.Closed = group.Count() > 2 && shape.Vertices[0].DistanceTo(shape.Vertices[shape.Vertices.Count - 1]) * 304.8 < 1;
                    if (shape.Closed) shape.Vertices.RemoveAt(shape.Vertices.Count - 1);
                }
                Finish(shape, frame);
                shapes.Add(shape);
            }

            var loose = strokes.Where(s => s.Group == null).ToList();
            foreach (var round in loose.Where(s => s.Start == null))
            {
                var shape = new Shape { Description = round.Kind, Strokes = { round } };
                Box(shape, frame, round);
                Finish(shape, frame);
                shapes.Add(shape);
            }

            // The rest: join ends that meet. A node is a cluster of ends within the tolerance.
            var open = loose.Where(s => s.Start != null).ToList();
            var nodes = new List<P2>();
            int Node(XYZ point)
            {
                var at = frame.Uv(point);
                for (var i = 0; i < nodes.Count; i++)
                    if (nodes[i].DistanceTo(at) <= tolerance) return i;
                nodes.Add(at);
                return nodes.Count - 1;
            }

            var ends = open.Select(s => new[] { Node(s.Start), Node(s.End) }).ToList();
            var used = new bool[open.Count];
            for (var start = 0; start < open.Count; start++)
            {
                if (used[start]) continue;

                // Everything connected to this stroke.
                var members = new List<int> { start };
                used[start] = true;
                for (var i = 0; i < members.Count; i++)
                    for (var other = 0; other < open.Count; other++)
                        if (!used[other] && ends[other].Intersect(ends[members[i]]).Any())
                        {
                            used[other] = true;
                            members.Add(other);
                        }

                var degree = new Dictionary<int, int>();
                foreach (var m in members)
                    foreach (var n in ends[m]) degree[n] = degree.TryGetValue(n, out var d) ? d + 1 : 1;

                var shape = new Shape { Strokes = members.Select(m => open[m]).ToList() };
                var tips = degree.Where(d => d.Value == 1).Select(d => d.Key).ToList();
                var simple = degree.Values.All(d => d <= 2) && (tips.Count == 0 || tips.Count == 2);

                if (simple)
                {
                    // Walk it from one end (or from anywhere, when it closes).
                    shape.Closed = tips.Count == 0;
                    var left = members.ToList();
                    var at = shape.Closed ? ends[left[0]][0] : tips[0];
                    var ordered = new List<Stroke>();
                    while (left.Count > 0)
                    {
                        var next = left.FirstOrDefault(m => ends[m][0] == at || ends[m][1] == at);
                        if (!left.Contains(next) || (ends[next][0] != at && ends[next][1] != at)) break;
                        left.Remove(next);
                        var forward = ends[next][0] == at;
                        var stroke = open[next];
                        if (ordered.Count == 0) shape.Vertices.Add(forward ? stroke.Start : stroke.End);
                        shape.Vertices.Add(forward ? stroke.End : stroke.Start);
                        at = forward ? ends[next][1] : ends[next][0];
                        ordered.Add(stroke);
                    }
                    shape.Strokes = ordered;
                    if (shape.Closed && shape.Vertices.Count > 1) shape.Vertices.RemoveAt(shape.Vertices.Count - 1);
                }
                else
                {
                    foreach (var m in members)
                    {
                        shape.Vertices.Add(open[m].Start);
                        shape.Vertices.Add(open[m].End);
                    }
                    shape.Description = $"connected lines that branch ({members.Count} strokes)";
                }

                Finish(shape, frame);
                shapes.Add(shape);
            }
            return shapes;
        }

        private static void Box(Shape shape, ViewFrame frame, Stroke round)
        {
            P2 a = frame.Uv(round.BoxMin), b = frame.Uv(round.BoxMax);
            var z = round.BoxMin;
            XYZ At(double u, double v) => z + frame.Right.Multiply((u - a.U) / 304.8) + frame.Up.Multiply((v - a.V) / 304.8);
            shape.Vertices = new List<XYZ> { At(a.U, a.V), At(b.U, a.V), At(b.U, b.V), At(a.U, b.V) };
            shape.Closed = true;
        }

        private static void Finish(Shape shape, ViewFrame frame)
        {
            shape.Uv = shape.Vertices.Select(frame.Uv).ToList();
            shape.Kind = shape.Closed ? "closed" : "open";
            if (shape.Comment == null) shape.Comment = shape.Strokes.Select(s => s.Comment).FirstOrDefault(c => c != null);
            if (shape.Description != null) return;

            // Corners only: points on a straight run are not corners.
            var corners = Corners(shape.Uv, shape.Closed);
            if (shape.Closed)
            {
                var square = corners.Count >= 4 && RightAngles(corners);
                shape.Description = corners.Count == 3 ? "triangle"
                    : corners.Count == 4 && square ? "rectangle"
                    : corners.Count == 6 && square ? "L-shape"
                    : $"polygon ({corners.Count} corners)";
            }
            else shape.Description = corners.Count <= 2 ? "line" : $"open polyline ({corners.Count - 1} segments)";
        }

        private static List<P2> Corners(List<P2> points, bool closed)
        {
            var corners = new List<P2>();
            for (var i = 0; i < points.Count; i++)
            {
                if (!closed && (i == 0 || i == points.Count - 1))
                {
                    corners.Add(points[i]);
                    continue;
                }
                P2 before = points[(i - 1 + points.Count) % points.Count], at = points[i], after = points[(i + 1) % points.Count];
                var cross = (at.U - before.U) * (after.V - at.V) - (at.V - before.V) * (after.U - at.U);
                var size = before.DistanceTo(at) * at.DistanceTo(after);
                if (size > 0 && Math.Abs(cross) / size > 0.087) corners.Add(at); // more than 5 degrees
            }
            return corners;
        }

        private static bool RightAngles(List<P2> corners)
        {
            for (var i = 0; i < corners.Count; i++)
            {
                P2 before = corners[(i - 1 + corners.Count) % corners.Count], at = corners[i], after = corners[(i + 1) % corners.Count];
                var dot = (at.U - before.U) * (after.U - at.U) + (at.V - before.V) * (after.V - at.V);
                var size = before.DistanceTo(at) * at.DistanceTo(after);
                if (size <= 0 || Math.Abs(dot) / size > 0.17) return false; // within 10 degrees of square: sketches are rough
            }
            return true;
        }

        // ───────────────────────────── a shape, described ─────────────────────────────

        private sealed class WallLine
        {
            public long Id;
            public string Type;
            public P2 A, B;
        }

        private static List<WallLine> Walls(Document doc, ViewFrame frame)
        {
            var walls = new List<WallLine>();
            foreach (var wall in new FilteredElementCollector(doc, frame.View.Id).OfClass(typeof(Wall)).Cast<Wall>())
            {
                if (!(wall.Location is LocationCurve location) || !location.Curve.IsBound) continue;
                walls.Add(new WallLine
                {
                    Id = wall.Id.GetIdValue(), Type = wall.WallType?.Name,
                    A = frame.Uv(location.Curve.GetEndPoint(0)), B = frame.Uv(location.Curve.GetEndPoint(1))
                });
            }
            return walls;
        }

        private static Dictionary<string, object> Describe(Document doc, ViewFrame frame, Shape shape, List<WallLine> walls, bool grids, double tolerance, double radius)
        {
            var uv = shape.Uv;
            var length = shape.Strokes.Sum(s => s.LengthFeet) * 304.8;
            double minU = uv.Min(p => p.U), maxU = uv.Max(p => p.U), minV = uv.Min(p => p.V), maxV = uv.Max(p => p.V);

            var vertices = new List<object>();
            for (var i = 0; i < shape.Vertices.Count; i++)
            {
                var vertex = new Dictionary<string, object> { ["uv"] = uv[i].ToArray(), ["xyz"] = Mm(shape.Vertices[i]) };
                if (grids)
                {
                    var grid = StepRecorder.GridPosition(doc, shape.Vertices[i]);
                    if (grid != null) vertex["grid"] = grid;
                }
                vertices.Add(vertex);
            }

            var row = new Dictionary<string, object> { ["tag"] = shape.Tag };
            if (shape.Comment != null) row["comment"] = shape.Comment;
            row["kind"] = shape.Kind;
            row["shape"] = shape.Description;
            row["strokes"] = shape.Strokes.Select(s => s.Tag).ToList();
            row["lengthMm"] = Math.Round(length, 1);
            row["vertices"] = vertices;
            row["widthMm"] = Math.Round(maxU - minU, 1);
            row["heightMm"] = Math.Round(maxV - minV, 1);

            var centre = shape.Closed && uv.Count > 2 ? Centroid(uv) : new P2(uv.Average(p => p.U), uv.Average(p => p.V));
            row["centroidUv"] = centre.ToArray();
            if (shape.Closed && uv.Count > 2) row["areaM2"] = Math.Round(Math.Abs(Area(uv)) / 1e6, 2);

            if (grids)
            {
                var first = shape.Vertices[0];
                var centreXyz = first + frame.Right.Multiply((centre.U - uv[0].U) / 304.8) + frame.Up.Multiply((centre.V - uv[0].V) / 304.8);
                var room = doc.GetRoomAtPoint(centreXyz);
                if (room != null) row["room"] = new Dictionary<string, object> { ["id"] = room.Id.GetIdValue(), ["name"] = room.Name, ["number"] = room.Number };
            }

            if (walls.Count > 0)
            {
                var near = new List<Dictionary<string, object>>();
                foreach (var wall in walls)
                {
                    string relation;
                    double distance;
                    var edges = Edges(uv, shape.Closed).ToList();
                    if (edges.Any(e => Crosses(e.Item1, e.Item2, wall.A, wall.B)))
                    {
                        relation = "crosses";
                        distance = 0;
                    }
                    else if (shape.Closed && uv.Count > 2 && Inside(uv, new P2((wall.A.U + wall.B.U) / 2, (wall.A.V + wall.B.V) / 2)))
                    {
                        relation = "inside";
                        distance = 0;
                    }
                    else
                    {
                        distance = edges.Count == 0
                            ? ToSegment(uv[0], wall.A, wall.B)
                            : edges.Min(e => Math.Min(Math.Min(ToSegment(e.Item1, wall.A, wall.B), ToSegment(e.Item2, wall.A, wall.B)),
                                Math.Min(ToSegment(wall.A, e.Item1, e.Item2), ToSegment(wall.B, e.Item1, e.Item2))));
                        if (distance > radius) continue;
                        relation = distance <= tolerance ? "touches" : "near";
                    }
                    near.Add(new Dictionary<string, object> { ["id"] = wall.Id, ["type"] = wall.Type, ["relation"] = relation, ["distanceMm"] = Math.Round(distance, 1) });
                }
                if (near.Count > 0) row["walls"] = near.OrderBy(w => (double)w["distanceMm"]).Take(20).ToList();
            }
            return row;
        }

        private static string Sentence(Shape shape, List<SketchLabel> labels)
        {
            var row = shape.Row;
            var text = $"{shape.Tag}: {shape.Description}";
            text += shape.Closed ? $", {F(row["widthMm"])} × {F(row["heightMm"])} mm" : $", {F(row["lengthMm"])} mm long";
            if (row.ContainsKey("areaM2")) text += ", area " + Convert.ToDouble(row["areaM2"], CultureInfo.InvariantCulture).ToString("0.00", CultureInfo.InvariantCulture) + " m²";
            if (shape.Labels.Count > 0) text += "; labelled " + string.Join(", ", labels.Where(l => shape.Labels.Contains(l.Tag)).Select(l => "\"" + l.Text + "\""));
            if (row.TryGetValue("room", out var room)) text += "; in room '" + ((Dictionary<string, object>)room)["name"] + "'";
            if (row.TryGetValue("walls", out var walls))
                text += "; walls: " + string.Join(", ", ((List<Dictionary<string, object>>)walls).Take(6).Select(w => $"{w["relation"]} {w["id"]} ({w["type"]})"));
            return text;
        }

        /// <summary>In a section or elevation: the grids the view cuts across and the levels, each with where it is in the view.</summary>
        private static void Vertical(Document doc, ViewFrame frame, Dictionary<string, object> context)
        {
            var grids = new List<object>();
            foreach (var grid in new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>().Where(g => g.Curve is Line))
            {
                var line = (Line)grid.Curve;
                if (Math.Abs(line.Direction.DotProduct(frame.Right)) > 0.3) continue; // runs along the view, not across it
                grids.Add(new Dictionary<string, object> { ["name"] = grid.Name, ["uMm"] = Math.Round(frame.Uv(line.Origin).U, 1) });
            }
            if (grids.Count > 0) context["gridsInView"] = grids.OrderBy(g => (double)((Dictionary<string, object>)g)["uMm"]).ToList();

            context["levels"] = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation)
                .Select(l => (object)new Dictionary<string, object>
                {
                    ["name"] = l.Name, ["elevationMm"] = Math.Round(l.Elevation * 304.8, 1),
                    ["vMm"] = Math.Round(frame.Uv(new XYZ(frame.Origin.X, frame.Origin.Y, l.Elevation)).V, 1)
                }).ToList();
        }

        // ───────────────────────────── plane geometry ─────────────────────────────

        private static IEnumerable<Tuple<P2, P2>> Edges(List<P2> points, bool closed)
        {
            for (var i = 0; i + 1 < points.Count; i++) yield return Tuple.Create(points[i], points[i + 1]);
            if (closed && points.Count > 2) yield return Tuple.Create(points[points.Count - 1], points[0]);
        }

        private static double Area(List<P2> p)
        {
            double sum = 0;
            for (var i = 0; i < p.Count; i++)
            {
                var next = p[(i + 1) % p.Count];
                sum += p[i].U * next.V - next.U * p[i].V;
            }
            return sum / 2;
        }

        private static P2 Centroid(List<P2> p)
        {
            var area = Area(p);
            if (Math.Abs(area) < 1e-6) return new P2(p.Average(q => q.U), p.Average(q => q.V));
            double u = 0, v = 0;
            for (var i = 0; i < p.Count; i++)
            {
                var next = p[(i + 1) % p.Count];
                var cross = p[i].U * next.V - next.U * p[i].V;
                u += (p[i].U + next.U) * cross;
                v += (p[i].V + next.V) * cross;
            }
            return new P2(u / (6 * area), v / (6 * area));
        }

        public static bool Inside(List<P2> polygon, P2 point)
        {
            var inside = false;
            for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
                if (polygon[i].V > point.V != polygon[j].V > point.V &&
                    point.U < (polygon[j].U - polygon[i].U) * (point.V - polygon[i].V) / (polygon[j].V - polygon[i].V) + polygon[i].U)
                    inside = !inside;
            return inside;
        }

        private static double Distance(List<P2> points, P2 to) => points.Count == 0 ? double.MaxValue : points.Min(p => p.DistanceTo(to));

        private static double ToSegment(P2 p, P2 a, P2 b)
        {
            double du = b.U - a.U, dv = b.V - a.V;
            var size = du * du + dv * dv;
            var t = size < 1e-9 ? 0 : Math.Max(0, Math.Min(1, ((p.U - a.U) * du + (p.V - a.V) * dv) / size));
            return p.DistanceTo(new P2(a.U + t * du, a.V + t * dv));
        }

        private static bool Crosses(P2 a, P2 b, P2 c, P2 d)
        {
            double Side(P2 p, P2 q, P2 r) => (q.U - p.U) * (r.V - p.V) - (q.V - p.V) * (r.U - p.U);
            double d1 = Side(c, d, a), d2 = Side(c, d, b), d3 = Side(a, b, c), d4 = Side(a, b, d);
            return d1 * d2 < 0 && d3 * d4 < 0;
        }
    }
}
