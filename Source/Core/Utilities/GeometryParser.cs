using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using MCP.Core;

namespace MCP.Core.Utilities
{
    /// <summary>
    /// Converts JSON geometry descriptions into Revit geometry (internal units).
    ///
    /// Supported curve objects:
    ///   {"type":"line","start":[x,y,z],"end":[x,y,z]}
    ///   {"type":"arc","start":[..],"end":[..],"mid":[..]}               (3-point arc)
    ///   {"type":"arc","center":[..],"radius":r,"startAngle":0,"endAngle":90}  (degrees, XY plane)
    ///   {"type":"circle","center":[..],"radius":r}                      (closed, as two arcs)
    ///
    /// Supported profiles (closed loops):
    ///   [[x,y,z], [x,y,z], ...]           polygon – closed automatically
    ///   [{curve}, {curve}, ...]           curve chain – must be contiguous and closed
    ///   {"type":"rectangle","min":[..],"max":[..]}  axis-aligned rectangle at min.Z
    ///   {"type":"circle",...}
    /// </summary>
    public static class GeometryParser
    {
        private const double Tolerance = 1e-6;

        public static Curve ParseCurve(ParamReader p, JsonElement json)
        {
            if (json.ValueKind != JsonValueKind.Object)
                throw McpException.InvalidParams("A curve must be an object with a 'type'.");

            var c = p.For(json);
            var type = (c.GetString("type", c.Has("mid") ? "arc" : "line") ?? "line").ToLowerInvariant();

            switch (type)
            {
                case "line":
                    return CreateLine(c.RequireXyz("start"), c.RequireXyz("end"));

                case "arc":
                    if (c.Has("mid"))
                        return Arc.Create(c.RequireXyz("start"), c.RequireXyz("end"), c.RequireXyz("mid"));
                    var center = c.RequireXyz("center");
                    var radius = c.RequireLength("radius");
                    var a0 = c.GetAngle("startAngle") ?? 0.0;
                    var a1 = c.GetAngle("endAngle") ?? Math.PI;
                    if (a1 <= a0) a1 += 2 * Math.PI;
                    return Arc.Create(center, radius, a0, a1, XYZ.BasisX, XYZ.BasisY);

                default:
                    throw McpException.InvalidParams($"Unsupported curve type '{type}' (line, arc).");
            }
        }

        /// <summary>Reads a single curve from params: either "curve":{...} or "start"/"end"(/"mid").</summary>
        public static Curve ReadCurve(ParamReader p, string name = "curve")
        {
            if (p.TryGet(name, out var json)) return ParseCurve(p, json);
            var start = p.RequireXyz("start");
            var end = p.RequireXyz("end");
            var mid = p.GetXyz("mid");
            return mid != null ? (Curve)Arc.Create(start, end, mid) : CreateLine(start, end);
        }

        public static Line CreateLine(XYZ start, XYZ end)
        {
            if (start.DistanceTo(end) < Tolerance)
                throw McpException.InvalidParams("Start and end points are identical (zero-length line).");
            return Line.CreateBound(start, end);
        }

        /// <summary>Parses a closed profile (see class summary).</summary>
        public static CurveLoop ParseCurveLoop(ParamReader p, JsonElement json)
        {
            var loop = new CurveLoop();
            foreach (var curve in ParseProfileCurves(p, json)) loop.Append(curve);
            if (loop.IsOpen())
                throw McpException.InvalidParams("Profile is not closed – last point must meet the first.");
            return loop;
        }

        public static IList<Curve> ParseProfileCurves(ParamReader p, JsonElement json)
        {
            if (json.ValueKind == JsonValueKind.Object)
            {
                var o = p.For(json);
                var type = (o.GetString("type") ?? string.Empty).ToLowerInvariant();
                if (type == "rectangle")
                {
                    var min = o.RequireXyz("min");
                    var max = o.RequireXyz("max");
                    return Polygon(new[]
                    {
                        new XYZ(min.X, min.Y, min.Z), new XYZ(max.X, min.Y, min.Z),
                        new XYZ(max.X, max.Y, min.Z), new XYZ(min.X, max.Y, min.Z)
                    });
                }
                if (type == "circle")
                {
                    var center = o.RequireXyz("center");
                    var r = o.RequireLength("radius");
                    return new List<Curve>
                    {
                        Arc.Create(center, r, 0, Math.PI, XYZ.BasisX, XYZ.BasisY),
                        Arc.Create(center, r, Math.PI, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY)
                    };
                }
                throw McpException.InvalidParams("Profile object must have type 'rectangle' or 'circle'.");
            }

            if (json.ValueKind != JsonValueKind.Array)
                throw McpException.InvalidParams("Profile must be an array of points or curves.");

            var items = json.EnumerateArray().ToList();
            if (items.Count == 0) throw McpException.InvalidParams("Profile is empty.");

            if (items[0].ValueKind == JsonValueKind.Array || IsPointObject(items[0]))
                return Polygon(items.Select(i => p.ParseXyz(i)).ToList());

            return items.Select(i => ParseCurve(p, i)).ToList();
        }

        /// <summary>Reads one or more loops: "profile" (single) or "profiles" (array, first = outer).</summary>
        public static IList<CurveLoop> ReadLoops(ParamReader p, string single = "profile", string multiple = "profiles")
        {
            if (p.TryGet(multiple, out var many) && many.ValueKind == JsonValueKind.Array)
                return many.EnumerateArray().Select(l => ParseCurveLoop(p, l)).ToList();
            if (p.TryGet(single, out var one))
                return new List<CurveLoop> { ParseCurveLoop(p, one) };
            if (p.TryGet("points", out var pts))
                return new List<CurveLoop> { ParseCurveLoop(p, pts) };
            throw McpException.InvalidParams($"'{single}' (closed profile) is required.");
        }

        public static CurveArray ToCurveArray(IEnumerable<Curve> curves)
        {
            var array = new CurveArray();
            foreach (var c in curves) array.Append(c);
            return array;
        }

        public static IList<Curve> Polygon(IList<XYZ> points)
        {
            var pts = points.ToList();
            if (pts.Count > 2 && pts[0].DistanceTo(pts[pts.Count - 1]) < Tolerance) pts.RemoveAt(pts.Count - 1);
            if (pts.Count < 3) throw McpException.InvalidParams("A polygon needs at least 3 distinct points.");

            var curves = new List<Curve>();
            for (var i = 0; i < pts.Count; i++)
                curves.Add(CreateLine(pts[i], pts[(i + 1) % pts.Count]));
            return curves;
        }

        /// <summary>Builds a sketch plane containing the curve (horizontal when possible).</summary>
        public static Plane PlaneForCurve(Curve curve)
        {
            var p0 = curve.GetEndPoint(0);
            var p1 = curve.GetEndPoint(1);

            if (curve is Arc arc) return Plane.CreateByNormalAndOrigin(arc.Normal, arc.Center);

            var dir = (p1 - p0).Normalize();
            if (Math.Abs(dir.Z) < Tolerance) return Plane.CreateByNormalAndOrigin(XYZ.BasisZ, p0);

            // Sloped / vertical line → vertical plane containing it.
            var normal = dir.CrossProduct(XYZ.BasisZ);
            if (normal.IsZeroLength()) normal = XYZ.BasisX; // perfectly vertical
            return Plane.CreateByNormalAndOrigin(normal.Normalize(), p0);
        }

        private static bool IsPointObject(JsonElement e) =>
            e.ValueKind == JsonValueKind.Object && e.EnumerateObject().Any(p =>
                string.Equals(p.Name, "x", StringComparison.OrdinalIgnoreCase));
    }
}
