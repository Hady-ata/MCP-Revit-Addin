using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MCP.Core.Compat;

namespace MCP.Core.Sandbox
{
    /// <summary>
    /// The Concept Sandbox: a massing scene kept outside Revit, in mm with z up and Revit's model
    /// coordinates. One scene per project name, saved as %AppData%\MCP\Sandbox\&lt;project&gt;.json after
    /// every change. No Revit API here; tools and the viewer page (other threads) both use it, under
    /// <see cref="Gate"/>.
    /// </summary>
    public static class SandboxScene
    {
        public static readonly object Gate = new object();

        private const int MaxUndo = 50;
        private static readonly string[] Geometry = { "site", "masses", "curves", "forms" };

        private static JsonObject _scene;
        private static readonly List<string> UndoStack = new List<string>();
        private static readonly List<string> RedoStack = new List<string>();

        public static readonly Dictionary<string, string> UseColors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["residential"] = "#E8B04A", ["office"] = "#4A90D9", ["retail"] = "#D9534F", ["hotel"] = "#9B59B6", ["parking"] = "#8E9AA6",
            ["amenity"] = "#3FB6A8", ["podium"] = "#B58A5A", ["core"] = "#5D6D7E", ["landscape"] = "#6BBF59", ["education"] = "#F08A5D",
            ["healthcare"] = "#5BC0DE", ["industrial"] = "#7F8C8D", ["mixed"] = "#C39BD3"
        };

        public static string Folder =>
            Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MCP", "Sandbox")).FullName;

        // ───────────────────────────── projects ─────────────────────────────

        /// <summary>The open scene. The first use opens the project used last, or 'default'.</summary>
        public static JsonObject Scene
        {
            get
            {
                if (_scene == null)
                {
                    var last = Path.Combine(Folder, "last.txt");
                    Open(File.Exists(last) ? File.ReadAllText(last).Trim() : "default");
                }
                return _scene;
            }
        }

        public static string SafeName(string project)
        {
            var name = string.Concat((project ?? "").Trim().Split(Path.GetInvalidFileNameChars())).Trim('.', ' ');
            return name.Length == 0 ? "default" : name;
        }

        public static void Open(string project)
        {
            var name = SafeName(project);
            var file = Path.Combine(Folder, name + ".json");
            JsonObject scene = null;
            if (File.Exists(file))
                try
                {
                    scene = JsonNode.Parse(File.ReadAllText(file, Encoding.UTF8)) as JsonObject;
                }
                catch (Exception ex) when (ex is IOException || ex is JsonException)
                {
                    Logger.Warn($"Sandbox scene '{file}' could not be read and starts empty: {ex.Message}");
                }

            _scene = scene ?? new JsonObject { ["name"] = name, ["rev"] = 0, ["units"] = "mm" };
            foreach (var key in new[] { "masses", "comments", "overlays", "context", "curves", "forms", "elements" })
                if (!(_scene[key] is JsonArray)) _scene[key] = new JsonArray();
            if (!(_scene["settings"] is JsonObject))
                _scene["settings"] = new JsonObject
                {
                    ["style"] = "use", ["sunAzimuthDeg"] = 135, ["sunAltitudeDeg"] = 40, ["shadows"] = true, ["floorLines"] = true,
                    ["background"] = "#dfe6ea", ["mode"] = "concept"
                };
            if (_scene["nextId"] == null) _scene["nextId"] = 1;
            UndoStack.Clear();
            RedoStack.Clear();
            File.WriteAllText(Path.Combine(Folder, "last.txt"), name);
        }

        public static List<string> Projects() =>
            Directory.GetFiles(Folder, "*.json").Select(Path.GetFileNameWithoutExtension).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>Changes the scene: counts the revision and saves. A change of geometry can be undone.</summary>
        public static void Change(bool geometry, Action<JsonObject> change)
        {
            lock (Gate)
            {
                var scene = Scene;
                var before = geometry ? Snapshot(scene) : null;
                change(scene);
                if (geometry && Snapshot(scene) != before)
                {
                    UndoStack.Add(before);
                    if (UndoStack.Count > MaxUndo) UndoStack.RemoveAt(0);
                    RedoStack.Clear();
                }
                Saved(scene);
            }
        }

        private static void Saved(JsonObject scene)
        {
            scene["rev"] = Int(scene, "rev") + 1;
            Tidy(scene);
            File.WriteAllText(Path.Combine(Folder, SafeName((string)scene["name"]) + ".json"), scene.ToJsonString(JsonCompat.Indented), new UTF8Encoding(false));
        }

        /// <summary>
        /// Numbers put into the scene as doubles are kept as whole numbers or decimals instead. A double
        /// in a JSON node is written with 17 digits on .NET Framework (0.7 as 0.69999999999999996), in
        /// the scene file and in every answer that carries the scene.
        /// </summary>
        private static void Tidy(JsonNode node)
        {
            if (node is JsonObject o)
                foreach (var key in o.Select(p => p.Key).ToList())
                {
                    if (Floating(o[key], out var number)) o[key] = Number(number);
                    else Tidy(o[key]);
                }
            else if (node is JsonArray a)
                for (var i = 0; i < a.Count; i++)
                {
                    if (Floating(a[i], out var number)) a[i] = Number(number);
                    else Tidy(a[i]);
                }
        }

        private static bool Floating(JsonNode node, out double number)
        {
            number = 0;
            return node is JsonValue value && !value.TryGetValue<JsonElement>(out _) && (value.TryGetValue(out number) || (value.TryGetValue<float>(out var single) && (number = single) == single));
        }

        private static JsonNode Number(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 0;
            var rounded = Math.Round(value, 6);
            if (Math.Abs(rounded) < 1e15 && rounded == Math.Floor(rounded)) return (long)rounded;
            return Math.Abs(rounded) < 1e20 ? (JsonNode)(decimal)rounded : rounded;
        }

        /// <summary>The number in a node, however it is held (read from a file, or put there as int, long, decimal or double).</summary>
        public static bool AsDouble(JsonNode node, out double number)
        {
            number = 0;
            if (!(node is JsonValue value)) return false;
            if (value.TryGetValue(out number)) return true;
            if (value.TryGetValue<long>(out var l)) { number = l; return true; }
            if (value.TryGetValue<int>(out var i)) { number = i; return true; }
            if (value.TryGetValue<decimal>(out var d)) { number = (double)d; return true; }
            if (value.TryGetValue<float>(out var f)) { number = f; return true; }
            return value.TryGetValue<string>(out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
        }

        private static string Snapshot(JsonObject scene)
        {
            var part = new JsonObject();
            foreach (var key in Geometry)
                if (scene[key] != null) part[key] = JsonNode.Parse(scene[key].ToJsonString());
            return part.ToJsonString();
        }

        /// <summary>Steps back (or forward) through the changes of geometry. Returns how many steps were taken.</summary>
        public static int Undo(int steps, bool redo, out int undoLeft, out int redoLeft)
        {
            lock (Gate)
            {
                var scene = Scene;
                List<string> from = redo ? RedoStack : UndoStack, to = redo ? UndoStack : RedoStack;
                var done = 0;
                while (done < steps && from.Count > 0)
                {
                    to.Add(Snapshot(scene));
                    var state = (JsonObject)JsonNode.Parse(from[from.Count - 1]);
                    from.RemoveAt(from.Count - 1);
                    foreach (var key in Geometry)
                    {
                        scene.Remove(key);
                        if (state[key] != null) scene[key] = JsonNode.Parse(state[key].ToJsonString());
                        else if (key != "site") scene[key] = new JsonArray();
                    }
                    done++;
                }
                if (done > 0) Saved(scene);
                undoLeft = UndoStack.Count;
                redoLeft = RedoStack.Count;
                return done;
            }
        }

        public static string NextId(JsonObject scene, string prefix)
        {
            var next = Int(scene, "nextId");
            scene["nextId"] = next + 1;
            return prefix + next.ToString(CultureInfo.InvariantCulture);
        }

        // ───────────────────────────── reading values ─────────────────────────────

        public static int Int(JsonObject o, string key, int fallback = 0) => (int)Math.Round(Num(o, key, fallback));

        public static double Num(JsonObject o, string key, double fallback = 0)
        {
            return AsDouble(o?[key], out var number) ? number : fallback;
        }

        public static bool Has(JsonObject o, string key) => o != null && o.ContainsKey(key) && o[key] != null;
        public static string Text(JsonObject o, string key) => o?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        public static bool Flag(JsonObject o, string key) => o?[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

        public static IEnumerable<JsonObject> Items(JsonObject scene, string key) => (scene[key] as JsonArray ?? new JsonArray()).OfType<JsonObject>();

        /// <summary>A list of points [[x,y(,z)],...] as arrays of numbers. Null when it is not one.</summary>
        public static List<double[]> Points(JsonNode node, int least = 2)
        {
            if (!(node is JsonArray array)) return null;
            var points = new List<double[]>();
            foreach (var item in array)
            {
                if (!(item is JsonArray pair) || pair.Count < least) return null;
                var point = new double[pair.Count];
                for (var i = 0; i < pair.Count; i++)
                {
                    if (!AsDouble(pair[i], out point[i])) return null;
                }
                points.Add(point);
            }
            return points;
        }

        public static JsonArray ToJson(IEnumerable<double[]> points) =>
            new JsonArray(points.Select(p => (JsonNode)new JsonArray(p.Select(v => (JsonNode)JsonValue.Create(Math.Round(v, 1))).ToArray())).ToArray());

        // ───────────────────────────── plane geometry (mm) ─────────────────────────────

        public static double Area(IList<double[]> p)
        {
            double sum = 0;
            for (var i = 0; i < p.Count; i++)
            {
                var next = p[(i + 1) % p.Count];
                sum += p[i][0] * next[1] - next[0] * p[i][1];
            }
            return sum / 2;
        }

        public static double[] Centre(IList<double[]> p)
        {
            var area = Area(p);
            if (Math.Abs(area) < 1e-6) return new[] { p.Average(q => q[0]), p.Average(q => q[1]) };
            double x = 0, y = 0;
            for (var i = 0; i < p.Count; i++)
            {
                var next = p[(i + 1) % p.Count];
                var cross = p[i][0] * next[1] - next[0] * p[i][1];
                x += (p[i][0] + next[0]) * cross;
                y += (p[i][1] + next[1]) * cross;
            }
            return new[] { x / (6 * area), y / (6 * area) };
        }

        public static bool Inside(IList<double[]> polygon, double[] point)
        {
            var inside = false;
            for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
                if (polygon[i][1] > point[1] != polygon[j][1] > point[1] &&
                    point[0] < (polygon[j][0] - polygon[i][0]) * (point[1] - polygon[i][1]) / (polygon[j][1] - polygon[i][1]) + polygon[i][0])
                    inside = !inside;
            return inside;
        }

        private static double ToEdge(double[] p, double[] a, double[] b)
        {
            double dx = b[0] - a[0], dy = b[1] - a[1];
            var size = dx * dx + dy * dy;
            var t = size < 1e-9 ? 0 : Math.Max(0, Math.Min(1, ((p[0] - a[0]) * dx + (p[1] - a[1]) * dy) / size));
            double x = a[0] + t * dx - p[0], y = a[1] + t * dy - p[1];
            return Math.Sqrt(x * x + y * y);
        }

        private static bool Convex(IList<double[]> p)
        {
            var sign = 0;
            for (var i = 0; i < p.Count; i++)
            {
                double[] a = p[i], b = p[(i + 1) % p.Count], c = p[(i + 2) % p.Count];
                var cross = (b[0] - a[0]) * (c[1] - b[1]) - (b[1] - a[1]) * (c[0] - b[0]);
                if (Math.Abs(cross) < 1e-6) continue;
                var s = cross > 0 ? 1 : -1;
                if (sign == 0) sign = s;
                else if (s != sign) return false;
            }
            return true;
        }

        /// <summary>The area two footprints share. Exact when at least one is convex; null when neither is.</summary>
        public static double? Overlap(List<double[]> a, List<double[]> b)
        {
            List<double[]> subject, clip;
            if (Convex(b))
            {
                subject = a;
                clip = b;
            }
            else if (Convex(a))
            {
                subject = b;
                clip = a;
            }
            else return null;

            if (Area(clip) < 0) clip = Enumerable.Reverse(clip).ToList();
            var output = subject.ToList();
            for (var i = 0; i < clip.Count && output.Count > 0; i++)
            {
                double[] e1 = clip[i], e2 = clip[(i + 1) % clip.Count];
                double Side(double[] p) => (e2[0] - e1[0]) * (p[1] - e1[1]) - (e2[1] - e1[1]) * (p[0] - e1[0]);
                var input = output;
                output = new List<double[]>();
                for (var j = 0; j < input.Count; j++)
                {
                    double[] current = input[j], previous = input[(j + input.Count - 1) % input.Count];
                    double sc = Side(current), sp = Side(previous);
                    if (sc >= 0 != sp >= 0)
                    {
                        var t = sp / (sp - sc);
                        output.Add(new[] { previous[0] + t * (current[0] - previous[0]), previous[1] + t * (current[1] - previous[1]) });
                    }
                    if (sc >= 0) output.Add(current);
                }
            }
            return output.Count < 3 ? 0 : Math.Abs(Area(output));
        }

        // ───────────────────────────── metrics ─────────────────────────────

        private static double R(double value, int digits = 1) => Math.Round(value, digits);

        /// <summary>Areas, heights and the site checks of the scene, in the shape of docs/reference.</summary>
        public static Dictionary<string, object> Metrics(JsonObject scene)
        {
            var masses = Items(scene, "masses").Where(m => Points(m["footprint"]) != null && Points(m["footprint"]).Count >= 3).ToList();
            var solids = masses.Where(m => !Flag(m, "void")).ToList();
            var voids = masses.Where(m => Flag(m, "void")).ToList();

            var perMass = new List<object>();
            var byUse = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase); // gfa, nsa, count
            double gfaTotal = 0, nsaTotal = 0, top = 0, ground = 0;
            var lowest = solids.Count == 0 ? 0 : solids.Min(m => Num(m, "base"));
            var removedBy = new Dictionary<string, double>();
            var cuts = new Dictionary<string, List<string>>();

            foreach (var mass in solids)
            {
                var footprint = Points(mass["footprint"]);
                var area = Math.Abs(Area(footprint)) / 1e6;
                var floors = Math.Max(0, Int(mass, "floors"));
                double baseMm = Num(mass, "base"), height = Num(mass, "height"), floorHeight = Math.Max(1, Num(mass, "floorHeight", 3500));

                // Floors that a void passes through lose the part of their area the void covers.
                double cavity = 0;
                var exact = true;
                foreach (var cut in voids)
                {
                    double cutBase = Num(cut, "base"), cutTop = cutBase + Num(cut, "height");
                    var levels = Enumerable.Range(0, floors).Count(i => baseMm + i * floorHeight >= cutBase - 1 && baseMm + i * floorHeight < cutTop - 1);
                    if (levels == 0) continue;
                    var shared = Overlap(footprint, Points(cut["footprint"]));
                    if (shared == null) exact = false;
                    else if (shared.Value > 0)
                    {
                        var removed = shared.Value / 1e6 * levels;
                        cavity += removed;
                        var cutId = Text(cut, "id") ?? "";
                        removedBy[cutId] = (removedBy.TryGetValue(cutId, out var sum) ? sum : 0) + removed;
                        if (!cuts.TryGetValue(cutId, out var list)) cuts[cutId] = list = new List<string>();
                        list.Add(Text(mass, "id"));
                    }
                }

                var gfa = Math.Max(0, area * floors - cavity);
                var nsa = gfa * Num(mass, "efficiency", 0.8);
                gfaTotal += gfa;
                nsaTotal += nsa;
                top = Math.Max(top, baseMm + height);
                if (Math.Abs(baseMm - lowest) < 1) ground += area;

                var use = string.IsNullOrWhiteSpace(Text(mass, "use")) ? "unassigned" : Text(mass, "use").Trim().ToLowerInvariant();
                if (!byUse.TryGetValue(use, out var totals)) byUse[use] = totals = new double[3];
                totals[0] += gfa;
                totals[1] += nsa;
                totals[2]++;

                perMass.Add(new Dictionary<string, object>
                {
                    ["id"] = Text(mass, "id"), ["name"] = Text(mass, "name"), ["use"] = Text(mass, "use"), ["footprintM2"] = R(area), ["floors"] = floors,
                    ["heightM"] = R(height / 1000, 2), ["topM"] = R((baseMm + height) / 1000, 2), ["gfaM2"] = R(gfa),
                    ["cavityM2"] = cavity > 0 ? (object)R(cavity) : exact ? null : (object)"not measured: neither footprint is convex"
                });
            }

            var formRows = new List<object>();
            foreach (var form in Items(scene, "forms"))
            {
                var mesh = FormMesh.Build(scene, form, out var problem);
                var row = new Dictionary<string, object>
                {
                    ["id"] = Text(form, "id"), ["name"] = Text(form, "name"), ["type"] = Text(form, "type"), ["void"] = Flag(form, "void"), ["use"] = Text(form, "use") ?? "",
                    ["floors"] = 0, ["gfaM2"] = 0, ["volumeM3"] = null, ["topM"] = 0, ["measured"] = false
                };
                if (mesh != null)
                {
                    var floorHeight = Math.Max(1, Num(form, "floorHeight", 3500));
                    double low = mesh.Vertices.Min(v => v[2]), high = mesh.Vertices.Max(v => v[2]);
                    var volume = Math.Abs(mesh.Volume()) / 1e9;
                    var floors = (int)Math.Max(1, Math.Round((high - low) / floorHeight));
                    var gfa = volume / (floorHeight / 1000); // mean floor area × number of floors
                    row["floors"] = floors;
                    row["gfaM2"] = R(gfa);
                    row["volumeM3"] = R(volume);
                    row["topM"] = R(high / 1000, 2);
                    row["measured"] = true;
                    row["gfaNote"] = "estimated as volume / floor height";

                    var use = string.IsNullOrWhiteSpace(Text(form, "use")) ? "unassigned" : Text(form, "use").Trim().ToLowerInvariant();
                    if (!byUse.TryGetValue(use, out var totals)) byUse[use] = totals = new double[3];
                    totals[2]++;
                    if (!Flag(form, "void"))
                    {
                        totals[0] += gfa;
                        totals[1] += gfa * 0.8;
                        gfaTotal += gfa;
                        nsaTotal += gfa * 0.8;
                        top = Math.Max(top, high);
                    }
                }
                else row["problem"] = problem;
                formRows.Add(row);
            }

            var metrics = new Dictionary<string, object>
            {
                ["masses"] = solids.Count,
                ["gfaM2"] = R(gfaTotal),
                ["nsaM2"] = R(nsaTotal),
                ["groundFootprintM2"] = R(ground),
                ["maxHeightM"] = R(top / 1000, 2),
                ["byUse"] = byUse.OrderByDescending(u => u.Value[0]).Select(u => (object)new Dictionary<string, object>
                {
                    ["use"] = u.Key, ["gfaM2"] = R(u.Value[0]), ["nsaM2"] = R(u.Value[1]),
                    ["sharePct"] = gfaTotal > 0 ? R(100 * u.Value[0] / gfaTotal) : 0, ["masses"] = (int)u.Value[2]
                }).ToList(),
                ["perMass"] = perMass,
                ["forms"] = formRows,
                ["curves"] = Items(scene, "curves").Count(),
                ["voids"] = voids.Select(v => (object)new Dictionary<string, object>
                {
                    ["id"] = Text(v, "id"), ["name"] = Text(v, "name"),
                    ["cuts"] = cuts.TryGetValue(Text(v, "id") ?? "", out var list) ? list : new List<string>(),
                    ["removedGfaM2"] = R(removedBy.TryGetValue(Text(v, "id") ?? "", out var removed) ? removed : 0)
                }).ToList()
            };

            var site = scene["site"] as JsonObject;
            var boundary = Points(site?["boundary"]);
            if (boundary != null && boundary.Count >= 3)
            {
                var siteArea = Math.Abs(Area(boundary)) / 1e6;
                var far = siteArea > 0 ? R(gfaTotal / siteArea, 2) : 0;
                var coverage = siteArea > 0 ? R(100 * ground / siteArea) : 0;
                metrics["siteAreaM2"] = R(siteArea);
                metrics["far"] = far;
                metrics["coveragePct"] = coverage;

                var checks = new List<object>();
                void Check(string rule, double value, double limit, bool ok, string detail) => checks.Add(new Dictionary<string, object>
                {
                    ["rule"] = rule, ["value"] = value, ["limit"] = limit, ["ok"] = ok, ["detail"] = detail
                });
                string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

                if (Has(site, "maxFar")) Check("FAR", far, Num(site, "maxFar"), far <= Num(site, "maxFar") + 1e-9, $"FAR {N(far)} (max {N(Num(site, "maxFar"))})");
                if (Has(site, "maxCoveragePct"))
                    Check("Site coverage", coverage, Num(site, "maxCoveragePct"), coverage <= Num(site, "maxCoveragePct") + 1e-9, $"Site coverage {N(coverage)}% (max {N(Num(site, "maxCoveragePct"))}%)");
                if (Has(site, "maxHeightMm"))
                {
                    var limit = Num(site, "maxHeightMm") / 1000;
                    Check("Height", R(top / 1000, 2), limit, top / 1000 <= limit + 1e-9, $"Height {N(top / 1000)} m (max {N(limit)} m)");
                }

                // Reported only when broken: a mass over the boundary, or closer to it than the setback.
                var setback = Has(site, "setbackMm") ? Num(site, "setbackMm") : 0;
                foreach (var mass in solids)
                {
                    var footprint = Points(mass["footprint"]);
                    var name = Text(mass, "name") ?? Text(mass, "id");
                    if (footprint.Any(p => !Inside(boundary, p)))
                    {
                        Check("Boundary", 0, 0, false, $"'{name}' crosses the site boundary");
                        continue;
                    }
                    if (setback <= 0) continue;
                    var nearest = footprint.Min(p => Enumerable.Range(0, boundary.Count).Min(i => ToEdge(p, boundary[i], boundary[(i + 1) % boundary.Count])));
                    if (nearest < setback - 1)
                        Check("Setback", R(nearest / 1000, 2), setback / 1000, false, $"'{name}' is {N(nearest / 1000)} m from the boundary (min {N(setback / 1000)} m)");
                }
                metrics["checks"] = checks;
            }
            return metrics;
        }
    }
}
