using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Structural
{
    // Geometry for structural analysis models (ETABS and similar). These three answer in METRES,
    // unlike the rest of the tools: analysis software works in metres and the reference does too.

    internal static class StructuralSupport
    {
        public const string Category = "Structural";

        /// <summary>Points along a curve: its two ends for a line, a polyline for anything curved.</summary>
        public static List<XYZ> Along(Curve curve)
        {
            if (curve is Line || !curve.IsBound) return new List<XYZ> { curve.GetEndPoint(0), curve.GetEndPoint(1) };
            return curve.Tessellate().ToList();
        }

        public static double Value(Element e, BuiltInParameter parameter)
        {
            var p = e.get_Parameter(parameter);
            return p != null && p.HasValue && p.StorageType == StorageType.Double ? p.AsDouble() : 0.0;
        }

        public static Level LevelOf(Element e, BuiltInParameter parameter)
        {
            var p = e.get_Parameter(parameter);
            return p == null ? null : e.Document.GetElement(p.AsElementId()) as Level;
        }
    }

    public sealed class GetWallPointsCommand : QueryCommandBase
    {
        public override string Name => "get_wall_points";
        public override string Category => StructuralSupport.Category;

        public override string Description =>
            "Returns the outline of walls in elevation, in METRES, for structural analysis models: level, elevationM (base), " +
            "topElevationM, and points {x, y, z} running along the bottom of the wall path and then back along the top. " +
            "Straight and curved walls. An element that is not a wall gets an error row with errorCode NOT_WALL.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("elementIds", "Wall element ids.", "integer", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var results = new List<Dictionary<string, object>>();

            foreach (var id in ToolSupport.RequireIds(context.Params))
            {
                var wall = doc.GetElement(id) as Wall;
                var curve = (wall?.Location as LocationCurve)?.Curve;
                if (wall == null || curve == null)
                {
                    results.Add(ToolSupport.ElementError(id.GetIdValue(), "NOT_WALL", "Element is not a wall with a location line."));
                    continue;
                }

                var level = doc.GetElement(wall.LevelId) as Level;
                var baseZ = (level?.Elevation ?? 0) + StructuralSupport.Value(wall, BuiltInParameter.WALL_BASE_OFFSET);
                var height = StructuralSupport.Value(wall, BuiltInParameter.WALL_USER_HEIGHT_PARAM);
                if (height <= 0)
                {
                    var box = wall.get_BoundingBox(null);
                    if (box != null) height = box.Max.Z - baseZ;
                }
                var topZ = baseZ + height;

                var path = StructuralSupport.Along(curve);
                var points = path.Select(p => new XYZ(p.X, p.Y, baseZ))
                    .Concat(Enumerable.Reverse(path).Select(p => new XYZ(p.X, p.Y, topZ)))
                    .Select(ToolSupport.PointM).ToList();

                results.Add(new Dictionary<string, object>
                {
                    ["elementId"] = id.GetIdValue(),
                    ["level"] = level?.Name,
                    ["elevationM"] = Metric.Metres(baseZ),
                    ["topElevationM"] = Metric.Metres(topZ),
                    ["pointCount"] = points.Count,
                    ["points"] = points
                });
            }

            return new Dictionary<string, object> { ["status"] = "success", ["count"] = results.Count, ["results"] = results };
        }
    }

    public sealed class GetSlabPointsCommand : QueryCommandBase
    {
        public override string Name => "get_slab_points";
        public override string Category => StructuralSupport.Category;

        public override string Description =>
            "Returns the boundary of floors and slabs, in METRES, for structural analysis models: level, elevationM, and " +
            "the outline points {x, y, z} in order. Only the outer boundary is returned; openings are not. An element that " +
            "is not a floor gets an error row with errorCode NOT_FLOOR.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("elementIds", "Floor element ids.", "integer", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var results = new List<Dictionary<string, object>>();

            foreach (var id in ToolSupport.RequireIds(context.Params))
            {
                var floor = doc.GetElement(id) as Floor;
                var outline = floor == null ? null : Outline(doc, floor);
                if (outline == null)
                {
                    results.Add(ToolSupport.ElementError(id.GetIdValue(), "NOT_FLOOR", "Element is not a floor with a readable boundary."));
                    continue;
                }

                var level = doc.GetElement(floor.LevelId) as Level;
                var z = (level?.Elevation ?? 0) + StructuralSupport.Value(floor, BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
                var points = outline.Select(p => ToolSupport.PointM(new XYZ(p.X, p.Y, z))).ToList();

                results.Add(new Dictionary<string, object>
                {
                    ["elementId"] = id.GetIdValue(),
                    ["level"] = level?.Name,
                    ["elevationM"] = Metric.Metres(z),
                    ["pointCount"] = points.Count,
                    ["points"] = points
                });
            }

            return new Dictionary<string, object> { ["status"] = "success", ["count"] = results.Count, ["results"] = results };
        }

        /// <summary>
        /// The largest loop of the floor's sketch, as the end point of each edge in drawing order. Curved
        /// edges are broken into short straight ones.
        /// </summary>
        private static List<XYZ> Outline(Document doc, Floor floor)
        {
            var sketch = doc.GetElement(floor.SketchId) as Sketch;
            if (sketch == null) return null;

            List<XYZ> best = null;
            double bestArea = -1;
            foreach (CurveArray loop in sketch.Profile)
            {
                var points = new List<XYZ>();
                foreach (Curve curve in loop)
                {
                    var along = StructuralSupport.Along(curve);
                    points.AddRange(along.Skip(1)); // the start of an edge is the end of the one before
                }
                if (points.Count < 3) continue;

                var area = Math.Abs(SignedArea(points));
                if (area > bestArea)
                {
                    bestArea = area;
                    best = points;
                }
            }
            return best;
        }

        private static double SignedArea(IList<XYZ> points)
        {
            double sum = 0;
            for (var i = 0; i < points.Count; i++)
            {
                var a = points[i];
                var b = points[(i + 1) % points.Count];
                sum += a.X * b.Y - b.X * a.Y;
            }
            return sum / 2.0;
        }
    }

    public sealed class GetColumnDataCommand : QueryCommandBase
    {
        public override string Name => "get_column_data_by_element_ids";
        public override string Category => StructuralSupport.Category;

        public override string Description =>
            "Returns structural column geometry in METRES for structural analysis models: section (the type name), start and " +
            "end points, baseLevel, topLevel, levelsSpanned, and whether the column crosses a level and so needs splitting " +
            "per storey (needsSplit, segmentsRequired). An element that is not a column gets an error row with errorCode " +
            "NOT_COLUMN.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("elementIds", "Column element ids.", "integer", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var elevations = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .Select(l => l.Elevation).OrderBy(e => e).ToList();
            var results = new List<Dictionary<string, object>>();

            foreach (var id in ToolSupport.RequireIds(context.Params))
            {
                var column = doc.GetElement(id) as FamilyInstance;
                var category = column?.Category?.GetBuiltInCategory();
                if (column == null || (category != BuiltInCategory.OST_StructuralColumns && category != BuiltInCategory.OST_Columns))
                {
                    results.Add(ToolSupport.ElementError(id.GetIdValue(), "NOT_COLUMN", "Element is not a column."));
                    continue;
                }

                var baseLevel = StructuralSupport.LevelOf(column, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM);
                var topLevel = StructuralSupport.LevelOf(column, BuiltInParameter.FAMILY_TOP_LEVEL_PARAM);

                XYZ start, end;
                if ((column.Location as LocationCurve)?.Curve is Curve axis)
                {
                    // slanted column: its own axis
                    start = axis.GetEndPoint(0);
                    end = axis.GetEndPoint(1);
                }
                else
                {
                    var point = (column.Location as LocationPoint)?.Point ?? XYZ.Zero;
                    var baseZ = (baseLevel?.Elevation ?? point.Z) + StructuralSupport.Value(column, BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM);
                    var topZ = (topLevel?.Elevation ?? baseZ) + StructuralSupport.Value(column, BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM);
                    start = new XYZ(point.X, point.Y, baseZ);
                    end = new XYZ(point.X, point.Y, topZ);
                }

                // Levels strictly between the two ends are where an analysis model needs a joint.
                const double tolerance = 1e-6;
                var low = Math.Min(start.Z, end.Z);
                var high = Math.Max(start.Z, end.Z);
                var crossed = elevations.Count(e => e > low + tolerance && e < high - tolerance);
                var spanned = crossed + 1;

                results.Add(new Dictionary<string, object>
                {
                    ["elementId"] = id.GetIdValue(),
                    ["section"] = column.Symbol?.Name,
                    ["start"] = ToolSupport.PointM(start),
                    ["end"] = ToolSupport.PointM(end),
                    ["baseLevel"] = baseLevel?.Name,
                    ["topLevel"] = topLevel?.Name,
                    ["levelsSpanned"] = spanned,
                    ["segmentsRequired"] = crossed > 0 ? spanned : 0,
                    ["needsSplit"] = crossed > 0
                });
            }

            return new Dictionary<string, object> { ["status"] = "success", ["count"] = results.Count, ["results"] = results };
        }
    }
}
