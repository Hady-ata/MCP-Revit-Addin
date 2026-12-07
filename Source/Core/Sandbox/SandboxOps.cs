using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MCP.Core.Sandbox
{
    /// <summary>
    /// What the sandbox tools do to the scene. No Revit API here, so it can be run and checked outside
    /// Revit. Arguments arrive as the JSON object of the tool call; failures are
    /// {"status":"error","message":...}, as in docs/reference.
    /// </summary>
    public static class SandboxOps
    {
        public static McpException Fail(string message) =>
            new McpException(McpErrorCodes.InvalidParams, new JsonObject { ["status"] = "error", ["message"] = message }.ToJsonString());

        // ───────────────────────────── arguments ─────────────────────────────

        /// <summary>A list argument, given as a JSON array or as a string holding one.</summary>
        private static List<JsonObject> Objects(JsonObject args, string key, bool required)
        {
            var node = args?[key];
            if (node is JsonValue value && value.TryGetValue<string>(out var text) && text.TrimStart().StartsWith("["))
                try
                {
                    node = JsonNode.Parse(text);
                }
                catch (JsonException ex)
                {
                    throw Fail($"'{key}' is not valid JSON: {ex.Message}");
                }

            if (node is JsonArray array) return array.OfType<JsonObject>().ToList();
            if (required) throw Fail($"'{key}' must be a JSON array of objects.");
            return new List<JsonObject>();
        }

        private static double At(JsonNode node) =>
            SandboxScene.AsDouble(node, out var number) ? number : throw Fail("A number was expected where '" + (node?.ToJsonString() ?? "null") + "' was given.");

        private static List<string> Strings(JsonObject args, string key) =>
            (args?[key] as JsonArray ?? new JsonArray()).Where(n => n != null).Select(n => n.ToString()).ToList();

        private static JsonNode Copy(JsonNode node) => node == null ? null : JsonNode.Parse(node.ToJsonString());

        private static double? Number(JsonObject o, string key) => SandboxScene.Has(o, key) ? SandboxScene.Num(o, key, double.NaN) : (double?)null;

        private static bool? Bool(JsonObject o, string key) =>
            o?[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : (bool?)null;

        private static Dictionary<string, object> Done(params (string key, object value)[] body)
        {
            var result = new Dictionary<string, object> { ["status"] = "success" };
            foreach (var (key, value) in body) result[key] = value;
            return result;
        }

        // ───────────────────────────── masses ─────────────────────────────

        /// <summary>The outline of a mass: 'footprint' [[x,y],...] or 'box' {x, y, width, depth, rotationDeg} around its centre.</summary>
        private static List<double[]> Footprint(JsonObject mass, string what)
        {
            if (mass["footprint"] != null)
            {
                var points = SandboxScene.Points(mass["footprint"]);
                if (points == null || points.Count < 3) throw Fail($"{what}: 'footprint' must be [[x,y],...] in mm with at least 3 points.");
                return points.Select(p => new[] { p[0], p[1] }).ToList();
            }

            if (mass["box"] is JsonObject box)
            {
                double width = SandboxScene.Num(box, "width"), depth = SandboxScene.Num(box, "depth");
                if (width <= 0 || depth <= 0) throw Fail($"{what}: 'box' needs width and depth in mm, both above 0.");
                double x = SandboxScene.Num(box, "x"), y = SandboxScene.Num(box, "y");
                var corners = new List<double[]>
                {
                    new[] { x - width / 2, y - depth / 2 }, new[] { x + width / 2, y - depth / 2 },
                    new[] { x + width / 2, y + depth / 2 }, new[] { x - width / 2, y + depth / 2 }
                };
                return Turned(corners, new[] { x, y }, SandboxScene.Num(box, "rotationDeg"));
            }
            return null;
        }

        private static List<double[]> Turned(List<double[]> points, double[] about, double degrees)
        {
            if (Math.Abs(degrees) < 1e-9) return points;
            double c = Math.Cos(degrees * Math.PI / 180), s = Math.Sin(degrees * Math.PI / 180);
            return points.Select(p => new[] { about[0] + (p[0] - about[0]) * c - (p[1] - about[1]) * s, about[1] + (p[0] - about[0]) * s + (p[1] - about[1]) * c }).ToList();
        }

        /// <summary>Height and number of floors kept in step: floors × floor height unless only a height is given.</summary>
        private static void Storeys(JsonObject mass, JsonObject given)
        {
            var floorHeight = Number(given, "floorHeight") ?? SandboxScene.Num(mass, "floorHeight", 3500);
            if (floorHeight <= 0) throw Fail("'floorHeight' must be above 0 mm.");
            var floors = Number(given, "floors");
            var height = Number(given, "height");

            if (floors == null && height != null) floors = Math.Max(1, Math.Round(height.Value / floorHeight));
            if (floors == null) floors = SandboxScene.Has(mass, "floors") ? SandboxScene.Int(mass, "floors") : 1;
            if (floors < 0) throw Fail("'floors' cannot be negative.");
            if (height == null) height = floors.Value * floorHeight;
            if (height <= 0) throw Fail("A mass needs a height above 0 (give 'floors' or 'height').");

            mass["height"] = Math.Round(height.Value, 1);
            mass["floorHeight"] = Math.Round(floorHeight, 1);
            mass["floors"] = (int)Math.Round(floors.Value);
        }

        private static void Extras(JsonObject mass, JsonObject given)
        {
            foreach (var key in new[] { "color", "notes" })
                if (given.ContainsKey(key))
                {
                    mass.Remove(key);
                    if (!string.IsNullOrWhiteSpace(SandboxScene.Text(given, key))) mass[key] = SandboxScene.Text(given, key).Trim();
                }
            if (given.ContainsKey("efficiency"))
            {
                mass.Remove("efficiency");
                var efficiency = Number(given, "efficiency");
                if (efficiency != null)
                {
                    if (efficiency <= 0 || efficiency > 1) throw Fail("'efficiency' is net / gross area, between 0 and 1 (e.g. 0.8).");
                    mass["efficiency"] = efficiency.Value;
                }
            }
        }

        public static object AddMasses(JsonObject args)
        {
            var given = Objects(args, "masses", true);
            if (given.Count == 0) throw Fail("'masses' is empty.");
            var ids = new List<string>();

            SandboxScene.Change(true, scene =>
            {
                var masses = (JsonArray)scene["masses"];
                if (SandboxScene.Flag(args, "replaceAll")) masses.Clear();

                var index = 0;
                foreach (var item in given)
                {
                    var what = $"masses[{index++}]";
                    var footprint = Footprint(item, what) ?? throw Fail($"{what} needs 'footprint' [[x,y],...] or 'box' {{x, y, width, depth}} in mm.");
                    var id = SandboxScene.NextId(scene, "m");
                    var mass = new JsonObject
                    {
                        ["id"] = id,
                        ["name"] = string.IsNullOrWhiteSpace(SandboxScene.Text(item, "name")) ? "Mass " + id : SandboxScene.Text(item, "name").Trim(),
                        ["use"] = (SandboxScene.Text(item, "use") ?? "").Trim(),
                        ["footprint"] = SandboxScene.ToJson(footprint),
                        ["base"] = Math.Round(SandboxScene.Num(item, "base"), 1)
                    };
                    Storeys(mass, item);
                    mass["opacity"] = Math.Max(0.05, Math.Min(1, SandboxScene.Num(item, "opacity", 1)));
                    mass["void"] = SandboxScene.Flag(item, "void");
                    Extras(mass, item);
                    masses.Add(mass);
                    ids.Add(id);
                }
            });
            return Done(("ids", ids), ("metrics", SandboxScene.Metrics(SandboxScene.Scene)));
        }

        public static object UpdateMasses(JsonObject args)
        {
            var given = Objects(args, "updates", true);
            if (given.Count == 0) throw Fail("'updates' is empty.");
            var updated = new List<string>();

            SandboxScene.Change(true, scene =>
            {
                foreach (var change in given)
                {
                    var id = SandboxScene.Text(change, "id");
                    var mass = SandboxScene.Items(scene, "masses").FirstOrDefault(m => SandboxScene.Text(m, "id") == id)
                               ?? throw Fail($"no mass '{id}'. Masses: {string.Join(", ", SandboxScene.Items(scene, "masses").Select(m => SandboxScene.Text(m, "id")))}");

                    if (change.ContainsKey("name")) mass["name"] = SandboxScene.Text(change, "name") ?? "";
                    if (change.ContainsKey("use")) mass["use"] = (SandboxScene.Text(change, "use") ?? "").Trim();
                    if (Number(change, "base") != null) mass["base"] = Math.Round(Number(change, "base").Value, 1);
                    if (Number(change, "opacity") != null) mass["opacity"] = Math.Max(0.05, Math.Min(1, Number(change, "opacity").Value));
                    if (Bool(change, "void") != null) mass["void"] = Bool(change, "void").Value;
                    Extras(mass, change);

                    var footprint = Footprint(change, $"update of '{id}'") ?? SandboxScene.Points(mass["footprint"]).Select(p => new[] { p[0], p[1] }).ToList();
                    var centre = SandboxScene.Centre(footprint);

                    if (change["scale"] != null)
                    {
                        double sx, sy;
                        if (change["scale"] is JsonArray pair && pair.Count >= 2)
                        {
                            sx = At(pair[0]);
                            sy = At(pair[1]);
                        }
                        else sx = sy = SandboxScene.Num(change, "scale", 1);
                        if (sx <= 0 || sy <= 0) throw Fail("'scale' must be above 0: one number, or [x, y].");
                        footprint = footprint.Select(p => new[] { centre[0] + (p[0] - centre[0]) * sx, centre[1] + (p[1] - centre[1]) * sy }).ToList();
                    }
                    if (Number(change, "rotateDeg") != null) footprint = Turned(footprint, centre, Number(change, "rotateDeg").Value);
                    if (change["move"] is JsonArray move && move.Count >= 2)
                    {
                        double dx = At(move[0]), dy = At(move[1]), dz = move.Count > 2 ? At(move[2]) : 0;
                        footprint = footprint.Select(p => new[] { p[0] + dx, p[1] + dy }).ToList();
                        mass["base"] = Math.Round(SandboxScene.Num(mass, "base") + dz, 1);
                    }
                    mass["footprint"] = SandboxScene.ToJson(footprint);

                    if (change.ContainsKey("floors") || change.ContainsKey("height") || change.ContainsKey("floorHeight")) Storeys(mass, change);
                    updated.Add(id);
                }
            });
            return Done(("updated", updated), ("metrics", SandboxScene.Metrics(SandboxScene.Scene)));
        }

        // ───────────────────────────── site ─────────────────────────────

        public static object SetSite(JsonObject args)
        {
            SandboxScene.Change(true, scene =>
            {
                if (SandboxScene.Flag(args, "clear"))
                {
                    scene.Remove("site");
                    return;
                }

                var site = scene["site"] as JsonObject ?? new JsonObject();
                if (args["boundary"] != null)
                {
                    var boundary = SandboxScene.Points(args["boundary"]);
                    if (boundary == null || boundary.Count < 3) throw Fail("'boundary' must be [[x,y],...] in mm with at least 3 points.");
                    var rebuilt = new JsonObject { ["name"] = SandboxScene.Text(site, "name") ?? "Site", ["boundary"] = SandboxScene.ToJson(boundary.Select(p => new[] { p[0], p[1] })) };
                    foreach (var pair in site.Where(p => p.Key != "name" && p.Key != "boundary").ToList()) rebuilt[pair.Key] = Copy(pair.Value);
                    site = rebuilt;
                }
                else if (site["boundary"] == null) throw Fail("There is no site yet: give 'boundary' [[x,y],...] in mm.");

                if (!string.IsNullOrWhiteSpace(SandboxScene.Text(args, "name"))) site["name"] = SandboxScene.Text(args, "name").Trim();

                // A limit given as null is removed; a limit left out stays as it is.
                void Limit(string argument, string stored, double factor)
                {
                    if (!args.ContainsKey(argument)) return;
                    site.Remove(stored);
                    var value = Number(args, argument);
                    if (value == null) return;
                    if (value < 0) throw Fail($"'{argument}' cannot be negative.");
                    site[stored] = Math.Round(value.Value * factor, 3);
                }
                Limit("maxFar", "maxFar", 1);
                Limit("maxHeightM", "maxHeightMm", 1000);
                Limit("maxCoveragePct", "maxCoveragePct", 1);
                Limit("setbackM", "setbackMm", 1000);

                scene.Remove("site");
                scene["site"] = site;
            });
            return Done(("metrics", SandboxScene.Metrics(SandboxScene.Scene)));
        }

        // ───────────────────────────── freeform ─────────────────────────────

        public static object AddFreeform(JsonObject args)
        {
            var curves = Objects(args, "curves", false);
            var forms = Objects(args, "forms", false);
            if (curves.Count + forms.Count == 0) throw Fail("Give 'curves' and / or 'forms'.");

            var ids = new List<string>();
            var problems = new List<string>();
            SandboxScene.Change(true, scene =>
            {
                var curveIds = new List<string>();
                var index = 0;
                foreach (var given in curves)
                {
                    var what = $"curves[{index++}]";
                    var id = SandboxScene.Text(given, "id");
                    var curve = id == null ? null : SandboxScene.Items(scene, "curves").FirstOrDefault(c => SandboxScene.Text(c, "id") == id);
                    if (id != null && curve == null) throw Fail($"no curve '{id}'");

                    var points = given["points"] == null && curve != null ? null : SandboxScene.Points(given["points"]);
                    if (curve == null && (points == null || points.Count < 2)) throw Fail($"{what} needs 'points' [[x,y,z],...] in mm, at least 2.");
                    var mode = (SandboxScene.Text(given, "mode") ?? SandboxScene.Text(curve, "mode") ?? "poly").Trim().ToLowerInvariant();
                    if (mode != "poly" && mode != "through" && mode != "cv") throw Fail($"{what}: 'mode' must be 'poly', 'through' or 'cv'.");

                    if (curve == null)
                    {
                        id = SandboxScene.NextId(scene, "k");
                        curve = new JsonObject { ["id"] = id };
                        ((JsonArray)scene["curves"]).Add(curve);
                    }
                    if (given.ContainsKey("name") || curve["name"] == null) curve["name"] = SandboxScene.Text(given, "name") ?? "Curve " + id;
                    if (points != null) curve["points"] = SandboxScene.ToJson(points.Select(p => new[] { p[0], p[1], p.Length > 2 ? p[2] : 0 }));
                    curve["mode"] = mode;
                    curve["closed"] = Bool(given, "closed") ?? SandboxScene.Flag(curve, "closed");
                    curveIds.Add(id);
                    ids.Add(id);
                }

                // "$0" is the first curve of this call, "$1" the second, ...
                string Resolve(string reference, string what)
                {
                    reference = (reference ?? "").Trim();
                    if (reference.StartsWith("$"))
                    {
                        if (!int.TryParse(reference.Substring(1), out var n) || n < 0 || n >= curveIds.Count)
                            throw Fail($"{what}: '{reference}' is not a curve of this call ({curveIds.Count} given; the first is $0).");
                        return curveIds[n];
                    }
                    if (SandboxScene.Items(scene, "curves").All(c => SandboxScene.Text(c, "id") != reference)) throw Fail($"{what}: no curve '{reference}'");
                    return reference;
                }

                index = 0;
                foreach (var given in forms)
                {
                    var what = $"forms[{index++}]";
                    var id = SandboxScene.Text(given, "id");
                    var form = id == null ? null : SandboxScene.Items(scene, "forms").FirstOrDefault(f => SandboxScene.Text(f, "id") == id);
                    if (id != null && form == null) throw Fail($"no form '{id}'");

                    var type = (SandboxScene.Text(given, "type") ?? SandboxScene.Text(form, "type") ?? "").Trim().ToLowerInvariant().Replace(" ", "").Replace("_", "").Replace("-", "");
                    if (type == "sweepblend" || type == "blend") type = "sweepBlend";
                    if (type != "sweep" && type != "sweepBlend" && type != "loft") throw Fail($"{what}: 'type' must be 'sweep', 'sweepBlend' or 'loft'.");

                    var profiles = given["profiles"] is JsonArray list ? list.Select(n => Resolve(n?.ToString(), what)).ToList()
                        : form != null ? Strings(form, "profiles") : new List<string>();
                    var path = given.ContainsKey("path") ? SandboxScene.Text(given, "path") : SandboxScene.Text(form, "path");
                    if (type != "loft") path = Resolve(path, what + " 'path'");
                    if (profiles.Count == 0) throw Fail($"{what} needs 'profiles': ids of closed curves.");
                    if (type == "sweep" && profiles.Count != 1) throw Fail($"{what}: a sweep has exactly 1 profile; use 'sweepBlend' for several.");
                    if (type != "sweep" && profiles.Count < 2) throw Fail($"{what}: a {type} needs at least 2 profiles.");

                    if (form == null)
                    {
                        id = SandboxScene.NextId(scene, "f");
                        form = new JsonObject { ["id"] = id };
                        ((JsonArray)scene["forms"]).Add(form);
                    }
                    if (given.ContainsKey("name") || form["name"] == null) form["name"] = SandboxScene.Text(given, "name") ?? "Form " + id;
                    form["type"] = type;
                    form.Remove("path");
                    if (type != "loft") form["path"] = path;
                    form["profiles"] = new JsonArray(profiles.Select(p => (JsonNode)p).ToArray());
                    form["void"] = Bool(given, "void") ?? SandboxScene.Flag(form, "void");
                    form["use"] = (SandboxScene.Text(given, "use") ?? SandboxScene.Text(form, "use") ?? "").Trim();
                    form["floorHeight"] = Number(given, "floorHeight") ?? SandboxScene.Num(form, "floorHeight", 3500);
                    if (FormMesh.Build(scene, form, out var problem) == null) problems.Add($"{id}: {problem}");
                    ids.Add(id);
                }
            });

            var result = Done(("ids", ids), ("viewerOpen", SandboxServer.ViewerOpen),
                ("note", "Forms are built and measured by the add-in: sandbox_get_scene gives their volume, top and estimated floor area under metrics.forms."));
            if (problems.Count > 0) result["problems"] = problems;
            return result;
        }

        // ───────────────────────────── overlays ─────────────────────────────

        /// <summary>The size of a PDF page or an image as printed, in mm.</summary>
        private static double[] PageSize(string file, int page)
        {
            if (string.Equals(Path.GetExtension(file), ".pdf", StringComparison.OrdinalIgnoreCase))
                using (var pdf = UglyToad.PdfPig.PdfDocument.Open(file))
                {
                    if (page < 1 || page > pdf.NumberOfPages) throw Fail($"The PDF has {pdf.NumberOfPages} page(s); page {page} does not exist.");
                    var size = pdf.GetPage(page);
                    return new[] { size.Width * 25.4 / 72, size.Height * 25.4 / 72 };
                }

            try
            {
                using (var stream = File.OpenRead(file))
                {
                    var frame = System.Windows.Media.Imaging.BitmapDecoder.Create(stream,
                        System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation, System.Windows.Media.Imaging.BitmapCacheOption.None).Frames[0];
                    double dpiX = frame.DpiX > 1 ? frame.DpiX : 96, dpiY = frame.DpiY > 1 ? frame.DpiY : 96;
                    return new[] { frame.PixelWidth / dpiX * 25.4, frame.PixelHeight / dpiY * 25.4 };
                }
            }
            catch (Exception ex) when (ex is NotSupportedException || ex is IOException || ex is System.Runtime.InteropServices.COMException)
            {
                throw Fail($"'{Path.GetFileName(file)}' is not a PDF or an image this add-in can read (png, jpg, bmp, gif, tif): {ex.Message}");
            }
        }

        public static object AddOverlay(JsonObject args)
        {
            var id = SandboxScene.Text(args, "id");
            JsonObject overlay = null;
            double[] page = null;

            SandboxScene.Change(false, scene =>
            {
                overlay = id == null ? null : SandboxScene.Items(scene, "overlays").FirstOrDefault(o => SandboxScene.Text(o, "id") == id);
                if (id != null && overlay == null) throw Fail($"no overlay '{id}'");

                var file = SandboxScene.Text(args, "filePath") ?? SandboxScene.Text(overlay, "file");
                if (string.IsNullOrWhiteSpace(file)) throw Fail("'filePath' is required: the full path of a PDF or image file.");
                if (!File.Exists(file)) throw Fail($"File not found: {file}");
                var pageNumber = SandboxScene.Has(args, "page") ? SandboxScene.Int(args, "page") : SandboxScene.Int(overlay, "page", 1);
                page = PageSize(file, pageNumber);

                var plane = (SandboxScene.Text(args, "plane") ?? SandboxScene.Text(overlay, "plane") ?? "plan").Trim().ToLowerInvariant();
                if (plane != "plan" && plane != "elevation" && plane != "section") throw Fail("'plane' must be 'plan', 'elevation' or 'section'.");

                var isNew = overlay == null;
                if (isNew)
                {
                    overlay = new JsonObject { ["id"] = SandboxScene.NextId(scene, "o") };
                    ((JsonArray)scene["overlays"]).Add(overlay);
                }

                if (isNew || args.ContainsKey("name") || args.ContainsKey("filePath"))
                    overlay["name"] = SandboxScene.Text(args, "name") ?? $"{Path.GetFileNameWithoutExtension(file)} p{pageNumber}";
                overlay["file"] = file;
                overlay["page"] = pageNumber;
                overlay["plane"] = plane;
                if (isNew) overlay["cut"] = false;
                if (isNew) overlay["flip"] = false;

                if (args["origin"] is JsonArray origin && origin.Count >= 2)
                    overlay["origin"] = new JsonArray(At(origin[0]), At(origin[1]), origin.Count > 2 ? At(origin[2]) : 0);
                else if (isNew) overlay["origin"] = new JsonArray(0, 0, 0);

                // The real width: given, or the page width times the drawing scale (1:100 unless said).
                var width = Number(args, "widthMm");
                if (width == null && (isNew || SandboxScene.Has(args, "scale") || args.ContainsKey("filePath") || args.ContainsKey("page")))
                    width = page[0] * (Number(args, "scale") ?? 100);
                if (width != null)
                {
                    if (width <= 0) throw Fail("'widthMm' and 'scale' must be above 0.");
                    overlay["widthMm"] = Math.Round(width.Value);
                    overlay["heightMm"] = Math.Round(width.Value * page[1] / page[0]);
                }

                if (isNew || SandboxScene.Has(args, "rotationDeg")) overlay["rotationDeg"] = SandboxScene.Num(args, "rotationDeg");
                if (isNew || SandboxScene.Has(args, "opacity")) overlay["opacity"] = Math.Max(0.05, Math.Min(1, SandboxScene.Num(args, "opacity", 0.7)));
                if (isNew) overlay["visible"] = true;
            });

            var isPdf = string.Equals(Path.GetExtension(SandboxScene.Text(overlay, "file")), ".pdf", StringComparison.OrdinalIgnoreCase);
            return Done(("id", SandboxScene.Text(overlay, "id")), ("name", SandboxScene.Text(overlay, "name")),
                ("widthMm", SandboxScene.Num(overlay, "widthMm")), ("heightMm", SandboxScene.Num(overlay, "heightMm")),
                ("pageSizeMm", $"{Math.Round(page[0]).ToString(CultureInfo.InvariantCulture)} x {Math.Round(page[1]).ToString(CultureInfo.InvariantCulture)}"),
                ("hint", isPdf
                    ? "A PDF is placed at its real size but the viewer draws only its frame and name, not the drawing: this add-in has no PDF renderer. Give an image of the page (png or jpg) to see the drawing itself."
                    : "Capture the view to check the alignment; shift with origin, turn with rotationDeg, fix the size with widthMm."));
        }

        // ───────────────────────────── delete, undo, settings ─────────────────────────────

        public static object Delete(JsonObject args)
        {
            var ids = new HashSet<string>(Strings(args, "ids"));
            var what = (SandboxScene.Text(args, "what") ?? "").Trim().ToLowerInvariant();
            var lists = new[] { "masses", "forms", "curves", "comments", "overlays", "context" };
            if (what.Length > 0 && !lists.Any(l => what == "all-" + l)) throw Fail("'what' must be one of: " + string.Join(", ", lists.Select(l => "'all-" + l + "'")) + ".");
            if (ids.Count == 0 && what.Length == 0) throw Fail("Give 'ids' or 'what'.");

            var removed = 0;
            SandboxScene.Change(true, scene =>
            {
                // A form cannot outlive a curve it is made from.
                var goneCurves = new HashSet<string>(SandboxScene.Items(scene, "curves").Select(c => SandboxScene.Text(c, "id")).Where(id => ids.Contains(id) || what == "all-curves"));
                foreach (var form in SandboxScene.Items(scene, "forms"))
                    if (goneCurves.Contains(SandboxScene.Text(form, "path") ?? "") || Strings(form, "profiles").Any(goneCurves.Contains)) ids.Add(SandboxScene.Text(form, "id"));

                foreach (var key in lists)
                {
                    var list = (JsonArray)scene[key];
                    for (var i = list.Count - 1; i >= 0; i--)
                        if (what == "all-" + key || (list[i] is JsonObject item && ids.Contains(SandboxScene.Text(item, "id") ?? "")))
                        {
                            list.RemoveAt(i);
                            removed++;
                        }
                }
            });
            return Done(("removed", removed));
        }

        public static object Undo(JsonObject args)
        {
            var redo = SandboxScene.Flag(args, "redo");
            var stepped = SandboxScene.Undo(Math.Max(1, SandboxScene.Int(args, "steps", 1)), redo, out var undoLeft, out var redoLeft);
            return Done(("stepped", stepped),
                ("message", stepped == 0 ? (redo ? "Nothing to redo." : "Nothing to undo.") : $"{(redo ? "Redid" : "Undid")} {stepped} step(s)."),
                ("undoLeft", undoLeft), ("redoLeft", redoLeft), ("metrics", SandboxScene.Metrics(SandboxScene.Scene)));
        }

        public static object Settings(JsonObject args)
        {
            JsonNode result = null;
            SandboxScene.Change(false, scene =>
            {
                var settings = (JsonObject)scene["settings"];
                var style = SandboxScene.Text(args, "style");
                if (style != null)
                {
                    style = style.Trim().ToLowerInvariant();
                    if (style != "use" && style != "white" && style != "realistic") throw Fail("'style' must be 'use', 'white' or 'realistic'.");
                    settings["style"] = style;
                }
                foreach (var key in new[] { "sunAzimuthDeg", "sunAltitudeDeg" })
                    if (Number(args, key) != null) settings[key] = Number(args, key).Value;
                foreach (var key in new[] { "shadows", "floorLines" })
                    if (Bool(args, key) != null) settings[key] = Bool(args, key).Value;

                var background = SandboxScene.Text(args, "background");
                if (background != null)
                {
                    background = background.Trim();
                    if (background.Length != 7 || background[0] != '#' || !background.Skip(1).All(Uri.IsHexDigit)) throw Fail("'background' must be a colour '#rrggbb'.");
                    settings["background"] = background;
                }

                var cut = Number(args, "cutHeightM");
                if (cut != null)
                {
                    settings.Remove("cutHeightM");
                    if (cut >= 0) settings["cutHeightM"] = cut.Value;
                }
                result = Copy(settings);
            });
            return result;
        }

        // ───────────────────────────── comments ─────────────────────────────

        public static object Comments(JsonObject args)
        {
            var action = (SandboxScene.Text(args, "action") ?? "read").Trim().ToLowerInvariant();
            if (action == "read")
                lock (SandboxScene.Gate)
                {
                    var status = (SandboxScene.Text(args, "status") ?? "open").Trim().ToLowerInvariant();
                    if (status != "open" && status != "resolved" && status != "all") throw Fail("'status' must be 'open', 'resolved' or 'all'.");
                    var found = SandboxScene.Items(SandboxScene.Scene, "comments").Where(c => status == "all" || SandboxScene.Text(c, "status") == status).Select(Copy).ToList();
                    return Done(("count", found.Count), ("comments", found));
                }

            string message = null;
            SandboxScene.Change(false, scene =>
            {
                var comments = (JsonArray)scene["comments"];
                var now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                var text = (SandboxScene.Text(args, "text") ?? "").Trim();

                if (action == "add")
                {
                    if (text.Length == 0) throw Fail("'text' is required to add a comment.");
                    var mass = SandboxScene.Text(args, "massId") == null ? null
                        : SandboxScene.Items(scene, "masses").FirstOrDefault(m => SandboxScene.Text(m, "id") == SandboxScene.Text(args, "massId"))
                          ?? throw Fail($"no mass '{SandboxScene.Text(args, "massId")}'");

                    JsonArray position;
                    if (args["position"] is JsonArray given && given.Count >= 2)
                        position = new JsonArray(At(given[0]), At(given[1]), given.Count > 2 ? At(given[2]) : 0);
                    else if (mass != null)
                    {
                        // On top of the mass, in the middle.
                        var centre = SandboxScene.Centre(SandboxScene.Points(mass["footprint"]));
                        position = new JsonArray(Math.Round(centre[0]), Math.Round(centre[1]), SandboxScene.Num(mass, "base") + SandboxScene.Num(mass, "height"));
                    }
                    else throw Fail("A comment needs 'position' [x,y,z] in mm, or 'massId'.");

                    var id = SandboxScene.NextId(scene, "c");
                    var number = comments.OfType<JsonObject>().Select(c => SandboxScene.Int(c, "number")).DefaultIfEmpty(0).Max() + 1;
                    var comment = new JsonObject
                    {
                        ["id"] = id, ["number"] = number, ["position"] = position, ["text"] = text, ["author"] = "AI", ["status"] = "open",
                        ["created"] = now, ["replies"] = new JsonArray()
                    };
                    if (mass != null) comment["massId"] = SandboxScene.Text(mass, "id");
                    comments.Add(comment);
                    message = $"added {id} (#{number})";
                    return;
                }

                if (action != "reply" && action != "resolve" && action != "reopen" && action != "delete")
                    throw Fail("'action' must be 'read', 'add', 'reply', 'resolve', 'reopen' or 'delete'.");
                var wanted = SandboxScene.Text(args, "id");
                var target = comments.OfType<JsonObject>().FirstOrDefault(c => SandboxScene.Text(c, "id") == wanted) ?? throw Fail($"no comment '{wanted}'");

                switch (action)
                {
                    case "reply":
                        if (text.Length == 0) throw Fail("'text' is required to reply.");
                        (target["replies"] as JsonArray ?? (JsonArray)(target["replies"] = new JsonArray())).Add(new JsonObject { ["author"] = "AI", ["text"] = text, ["created"] = now });
                        if (SandboxScene.Flag(args, "resolve")) target["status"] = "resolved";
                        message = "replied";
                        break;
                    case "resolve":
                        target["status"] = "resolved";
                        message = "resolved";
                        break;
                    case "reopen":
                        target["status"] = "open";
                        message = "reopened";
                        break;
                    default:
                        comments.Remove(target);
                        message = "deleted";
                        break;
                }
            });
            return Done(("message", message));
        }

        // ───────────────────────────── scene and viewer ─────────────────────────────

        public static object GetScene(JsonObject args)
        {
            lock (SandboxScene.Gate)
            {
                var scene = (JsonObject)Copy(SandboxScene.Scene);
                if (args?["includeComments"] is JsonValue value && value.TryGetValue<bool>(out var include) && !include) scene.Remove("comments");
                scene["metrics"] = JsonSerializer.SerializeToNode(SandboxScene.Metrics(SandboxScene.Scene), MCP.Core.Compat.JsonCompat.Options);
                scene["viewerOpen"] = SandboxServer.ViewerOpen;
                return scene;
            }
        }

        public static object Open(JsonObject args)
        {
            lock (SandboxScene.Gate)
            {
                var project = SandboxScene.Text(args, "project");
                var others = SandboxScene.Projects();
                if (!string.IsNullOrWhiteSpace(project) && SandboxScene.SafeName(project) != SandboxScene.Text(SandboxScene.Scene, "name")) SandboxScene.Open(project);
                var scene = SandboxScene.Scene;

                var url = SandboxServer.BaseUrl ?? throw Fail("The MCP endpoint is not running, so the viewer has no address. Start the server from the MCP console in Revit.");
                var already = SandboxServer.ViewerOpen;
                var wantBrowser = !(args?["openBrowser"] is JsonValue value && value.TryGetValue<bool>(out var open) && !open);
                var opened = false;
                if (wantBrowser && !already)
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
                        opened = true;
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
                    {
                        Logger.Warn("The sandbox viewer could not be opened in a browser: " + ex.Message);
                    }

                return Done(("url", url), ("project", SandboxScene.Text(scene, "name")), ("viewerAlreadyOpen", already),
                    ("masses", SandboxScene.Items(scene, "masses").Count()),
                    ("openComments", SandboxScene.Items(scene, "comments").Count(c => SandboxScene.Text(c, "status") == "open")),
                    ("projects", others.Where(p => p != SandboxScene.Text(scene, "name")).ToList()),
                    ("hint", $"The viewer is at {url}{(opened ? " (opened in the user's browser)" : already ? " (already open)" : " (not opened: give the user the address)")}. " +
                             "It shows the scene and follows every change, but it is for looking only: left mouse orbits, right mouse or Shift pans, the wheel zooms, " +
                             "and the buttons give aerial, top, front and side views. Nothing can be drawn or edited there; changes and comments go through the sandbox tools."));
            }
        }
    }
}
