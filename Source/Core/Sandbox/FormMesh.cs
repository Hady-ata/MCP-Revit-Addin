using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace MCP.Core.Sandbox
{
    /// <summary>
    /// The triangles of a freeform form: a sweep (one profile along a path), a sweep blend (several
    /// profiles along a path) or a loft (through profiles in order). Built here once, and used for the
    /// measures, the viewer and the Revit mass. Points are [x, y, z] in mm.
    /// </summary>
    public sealed class FormMesh
    {
        private const int RingPoints = 32;
        private const int SpanSamples = 8;

        public readonly List<double[]> Vertices = new List<double[]>();
        public readonly List<int[]> Triangles = new List<int[]>();

        /// <summary>Signed volume in mm³ (positive when the triangles face outwards).</summary>
        public double Volume()
        {
            double sum = 0;
            foreach (var t in Triangles)
            {
                double[] a = Vertices[t[0]], b = Vertices[t[1]], c = Vertices[t[2]];
                sum += a[0] * (b[1] * c[2] - b[2] * c[1]) - a[1] * (b[0] * c[2] - b[2] * c[0]) + a[2] * (b[0] * c[1] - b[1] * c[0]);
            }
            return sum / 6;
        }

        /// <summary>The mesh of a form, or null with the reason when its curves do not make one.</summary>
        public static FormMesh Build(JsonObject scene, JsonObject form, out string problem)
        {
            problem = null;
            JsonObject Curve(string id) => SandboxScene.Items(scene, "curves").FirstOrDefault(c => SandboxScene.Text(c, "id") == id);

            var profiles = new List<List<double[]>>();
            foreach (var id in (form["profiles"] as JsonArray ?? new JsonArray()).Select(n => n?.ToString()))
            {
                var curve = Curve(id);
                var points = curve == null ? null : Sample(curve);
                if (points == null || points.Count < 3)
                {
                    problem = $"Profile curve '{id}' is missing or has fewer than 3 points.";
                    return null;
                }
                profiles.Add(Ring(points));
            }
            if (profiles.Count == 0)
            {
                problem = "The form has no profiles.";
                return null;
            }

            List<List<double[]>> rings;
            if (string.Equals(SandboxScene.Text(form, "type"), "loft", StringComparison.OrdinalIgnoreCase))
            {
                if (profiles.Count < 2)
                {
                    problem = "A loft needs at least 2 profiles.";
                    return null;
                }
                rings = profiles;
            }
            else
            {
                var pathCurve = Curve(SandboxScene.Text(form, "path"));
                var path = pathCurve == null ? null : Sample(pathCurve);
                if (path == null || path.Count < 2)
                {
                    problem = $"Path curve '{SandboxScene.Text(form, "path")}' is missing or has fewer than 2 points.";
                    return null;
                }
                rings = Sweep(path, profiles);
            }

            var mesh = new FormMesh();
            foreach (var ring in rings) mesh.Vertices.AddRange(ring);
            for (var r = 0; r + 1 < rings.Count; r++)
                for (var i = 0; i < RingPoints; i++)
                {
                    int a = r * RingPoints + i, b = r * RingPoints + (i + 1) % RingPoints, c = a + RingPoints, d = b + RingPoints;
                    mesh.Triangles.Add(new[] { a, b, d });
                    mesh.Triangles.Add(new[] { a, d, c });
                }
            mesh.Cap(0, true);
            mesh.Cap((rings.Count - 1) * RingPoints, false);
            if (mesh.Volume() < 0)
                foreach (var t in mesh.Triangles)
                {
                    var swap = t[1];
                    t[1] = t[2];
                    t[2] = swap;
                }
            return mesh;
        }

        private void Cap(int start, bool reversed)
        {
            var centre = new double[3];
            for (var i = 0; i < RingPoints; i++)
                for (var k = 0; k < 3; k++) centre[k] += Vertices[start + i][k] / RingPoints;
            var middle = Vertices.Count;
            Vertices.Add(centre);
            for (var i = 0; i < RingPoints; i++)
            {
                int a = start + i, b = start + (i + 1) % RingPoints;
                Triangles.Add(reversed ? new[] { middle, b, a } : new[] { middle, a, b });
            }
        }

        // ───────────────────────────── curves ─────────────────────────────

        /// <summary>The points along a curve: as given ('poly'), smooth through them ('through') or pulled by them ('cv').</summary>
        public static List<double[]> Sample(JsonObject curve)
        {
            var given = SandboxScene.Points(curve["points"], 2);
            if (given == null || given.Count < 2) return null;
            var points = given.Select(p => new[] { p[0], p[1], p.Length > 2 ? p[2] : 0.0 }).ToList();
            var closed = SandboxScene.Flag(curve, "closed");
            var mode = (SandboxScene.Text(curve, "mode") ?? "poly").Trim().ToLowerInvariant();
            if (mode == "poly" || points.Count < 3) return points;

            var n = points.Count;
            double[] At(int i) => closed ? points[(i % n + n) % n] : points[Math.Max(0, Math.Min(n - 1, i))];
            var result = new List<double[]>();
            var spans = closed ? n : n - 1;

            for (var span = 0; span < spans; span++)
                for (var s = 0; s < SpanSamples; s++)
                {
                    var t = (double)s / SpanSamples;
                    double[] p0 = At(span - 1), p1 = At(span), p2 = At(span + 1), p3 = At(span + 2);
                    var point = new double[3];
                    for (var k = 0; k < 3; k++)
                        point[k] = mode == "through"
                            // Catmull-Rom: passes through p1 and p2.
                            ? 0.5 * (2 * p1[k] + (-p0[k] + p2[k]) * t + (2 * p0[k] - 5 * p1[k] + 4 * p2[k] - p3[k]) * t * t + (-p0[k] + 3 * p1[k] - 3 * p2[k] + p3[k]) * t * t * t)
                            // Uniform cubic B-spline: the points pull the curve without lying on it.
                            : ((1 - t) * (1 - t) * (1 - t) * p0[k] + (3 * t * t * t - 6 * t * t + 4) * p1[k] + (-3 * t * t * t + 3 * t * t + 3 * t + 1) * p2[k] + t * t * t * p3[k]) / 6;
                    result.Add(point);
                }
            if (!closed) result.Add(mode == "through" ? points[n - 1] : result.Count > 0 ? At(n - 1) : points[n - 1]);
            return result;
        }

        /// <summary>A closed outline as a fixed number of points evenly spaced along it, so that outlines can be joined point to point.</summary>
        private static List<double[]> Ring(List<double[]> outline)
        {
            var lengths = new List<double>();
            double total = 0;
            for (var i = 0; i < outline.Count; i++)
            {
                var d = Distance(outline[i], outline[(i + 1) % outline.Count]);
                lengths.Add(d);
                total += d;
            }

            var ring = new List<double[]>();
            if (total <= 0) return Enumerable.Repeat(outline[0], RingPoints).ToList();
            var edge = 0;
            double before = 0;
            for (var i = 0; i < RingPoints; i++)
            {
                var at = total * i / RingPoints;
                while (edge < outline.Count - 1 && before + lengths[edge] < at)
                {
                    before += lengths[edge];
                    edge++;
                }
                var t = lengths[edge] <= 0 ? 0 : (at - before) / lengths[edge];
                double[] a = outline[edge], b = outline[(edge + 1) % outline.Count];
                ring.Add(new[] { a[0] + t * (b[0] - a[0]), a[1] + t * (b[1] - a[1]), a[2] + t * (b[2] - a[2]) });
            }
            return ring;
        }

        /// <summary>
        /// The profile carried along the path. Each profile is taken as drawn where the path starts; the
        /// frame it sits in is turned as little as possible from one path point to the next. With several
        /// profiles the outline changes evenly from one to the next along the path.
        /// </summary>
        private static List<List<double[]>> Sweep(List<double[]> path, List<List<double[]>> profiles)
        {
            var tangents = new List<double[]>();
            for (var i = 0; i < path.Count; i++)
                tangents.Add(Unit(Minus(path[Math.Min(path.Count - 1, i + 1)], path[Math.Max(0, i - 1)])));

            // A first frame across the path, then carried along it.
            var t0 = tangents[0];
            var side = Math.Abs(t0[2]) < 0.9 ? new[] { 0.0, 0.0, 1.0 } : new[] { 1.0, 0.0, 0.0 };
            var normal = Unit(Cross(side, t0));
            var binormal = Cross(t0, normal);

            // The profiles, each as offsets from the start of the path in the first frame.
            var local = profiles.Select(ring => ring.Select(p =>
            {
                var d = Minus(p, path[0]);
                return new[] { Dot(d, normal), Dot(d, binormal), Dot(d, t0) };
            }).ToList()).ToList();

            var rings = new List<List<double[]>>();
            for (var i = 0; i < path.Count; i++)
            {
                if (i > 0)
                {
                    // Turn the frame by what the tangent turned.
                    var axis = Cross(tangents[i - 1], tangents[i]);
                    var sine = Math.Sqrt(Dot(axis, axis));
                    if (sine > 1e-9)
                    {
                        var angle = Math.Atan2(sine, Dot(tangents[i - 1], tangents[i]));
                        normal = Unit(Rotate(normal, Unit(axis), angle));
                    }
                    binormal = Cross(tangents[i], normal);
                }

                var along = path.Count == 1 ? 0 : (double)i / (path.Count - 1) * (local.Count - 1);
                var from = Math.Min(local.Count - 1, (int)Math.Floor(along));
                var to = Math.Min(local.Count - 1, from + 1);
                var blend = along - from;

                var ring = new List<double[]>();
                for (var k = 0; k < RingPoints; k++)
                {
                    double u = local[from][k][0] + blend * (local[to][k][0] - local[from][k][0]);
                    double v = local[from][k][1] + blend * (local[to][k][1] - local[from][k][1]);
                    ring.Add(new[]
                    {
                        path[i][0] + u * normal[0] + v * binormal[0],
                        path[i][1] + u * normal[1] + v * binormal[1],
                        path[i][2] + u * normal[2] + v * binormal[2]
                    });
                }
                rings.Add(ring);
            }
            return rings;
        }

        // ───────────────────────────── vectors ─────────────────────────────

        private static double[] Minus(double[] a, double[] b) => new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };
        private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        private static double[] Cross(double[] a, double[] b) => new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };
        private static double Distance(double[] a, double[] b) => Math.Sqrt(Dot(Minus(a, b), Minus(a, b)));

        private static double[] Unit(double[] a)
        {
            var size = Math.Sqrt(Dot(a, a));
            return size < 1e-12 ? new[] { 0.0, 0.0, 1.0 } : new[] { a[0] / size, a[1] / size, a[2] / size };
        }

        /// <summary>A vector turned about an axis (Rodrigues).</summary>
        private static double[] Rotate(double[] v, double[] axis, double angle)
        {
            double c = Math.Cos(angle), s = Math.Sin(angle);
            var cross = Cross(axis, v);
            var dot = Dot(axis, v);
            return new[]
            {
                v[0] * c + cross[0] * s + axis[0] * dot * (1 - c),
                v[1] * c + cross[1] * s + axis[1] * dot * (1 - c),
                v[2] * c + cross[2] * s + axis[2] * dot * (1 - c)
            };
        }
    }
}
