using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using MCP.Core.Compat;
using MCP.Core.Scripting;

namespace MCP.Core.Sketching
{
    /// <summary>
    /// Review comments on views. They live in a file beside the user's settings
    /// (%AppData%\MCP\Comments\&lt;model&gt;.json) until they are published, which copies them into the
    /// model (Extensible Storage) for everyone who opens it. A comment is a JSON object: id, viewUniqueId,
    /// viewName, number, instruction, author, status, assignee, dueDate, elementIds, published, created,
    /// modified, replies and marks (kind, points in model mm, text, color).
    /// </summary>
    public static class CommentStore
    {
        public const string MarkColor = "#7C3AED";
        private static readonly Guid SchemaId = new Guid("6f0c1f2e-5b8a-4a57-9d0e-3c1f7b2a9e41");
        private static readonly JsonSerializerOptions Indented = new JsonSerializerOptions { WriteIndented = true };

        private static string FileOf(Document doc)
        {
            var key = string.IsNullOrEmpty(doc.PathName) ? doc.Title : doc.PathName;
            string hash;
            using (var sha = SHA256.Create())
                hash = string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(key.ToLowerInvariant())).Take(8).Select(b => b.ToString("x2")));
            var folder = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MCP", "Comments")).FullName;
            return Path.Combine(folder, hash + ".json");
        }

        /// <summary>The user's comments, with the published ones of the model that the user does not have yet.</summary>
        public static List<JsonObject> Load(Document doc)
        {
            var comments = Local(doc);
            var known = new HashSet<string>(comments.Select(c => CommandLibrary.Text(c, "id")), StringComparer.OrdinalIgnoreCase);
            foreach (var published in Published(doc))
                if (known.Add(CommandLibrary.Text(published, "id")))
                {
                    published["published"] = true;
                    comments.Add(published);
                }
            return comments;
        }

        private static List<JsonObject> Local(Document doc)
        {
            var file = FileOf(doc);
            if (!File.Exists(file)) return new List<JsonObject>();
            try
            {
                var root = JsonNode.Parse(File.ReadAllText(file, Encoding.UTF8)) as JsonObject;
                return (root?["comments"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(Copy).ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                Logger.Warn($"Comments file '{file}' could not be read: {ex.Message}");
                return new List<JsonObject>();
            }
        }

        public static void Save(Document doc, List<JsonObject> comments)
        {
            var root = new JsonObject { ["document"] = doc.Title, ["path"] = doc.PathName, ["comments"] = new JsonArray(comments.Select(c => (JsonNode)Copy(c)).ToArray()) };
            File.WriteAllText(FileOf(doc), root.ToJsonString(Indented), new UTF8Encoding(false));
        }

        public static JsonObject Copy(JsonObject comment) => (JsonObject)JsonNode.Parse(comment.ToJsonString());

        // ───────────────────────────── in the model ─────────────────────────────

        private static Schema Schema(bool create)
        {
            var schema = Autodesk.Revit.DB.ExtensibleStorage.Schema.Lookup(SchemaId);
            if (schema != null || !create) return schema;

            var builder = new SchemaBuilder(SchemaId);
            builder.SetSchemaName("McpReviewComments");
            builder.SetDocumentation("Review comments published by the MCP add-in, as JSON.");
            builder.SetReadAccessLevel(AccessLevel.Public);
            builder.SetWriteAccessLevel(AccessLevel.Public);
            builder.AddSimpleField("Json", typeof(string));
            return builder.Finish();
        }

        private static DataStorage Storage(Document doc, Schema schema) =>
            schema == null ? null : new FilteredElementCollector(doc).OfClass(typeof(DataStorage)).Cast<DataStorage>().FirstOrDefault(s => s.GetEntity(schema).IsValid());

        public static List<JsonObject> Published(Document doc)
        {
            var schema = Schema(false);
            var storage = Storage(doc, schema);
            if (storage == null) return new List<JsonObject>();
            try
            {
                var json = storage.GetEntity(schema).Get<string>("Json");
                return (JsonNode.Parse(string.IsNullOrEmpty(json) ? "[]" : json) as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(Copy).ToList();
            }
            catch (JsonException ex)
            {
                Logger.Warn("The comments published in the model could not be read: " + ex.Message);
                return new List<JsonObject>();
            }
        }

        /// <summary>Writes the comments into the model. Needs an open transaction.</summary>
        public static void WritePublished(Document doc, List<JsonObject> comments)
        {
            var schema = Schema(true);
            var storage = Storage(doc, schema) ?? DataStorage.Create(doc);
            var entity = new Entity(schema);
            entity.Set("Json", new JsonArray(comments.Select(c => (JsonNode)Copy(c)).ToArray()).ToJsonString());
            storage.SetEntity(entity);
        }

        /// <summary>Removes the published copy from the model. Needs an open transaction. False when there was none.</summary>
        public static bool DeletePublished(Document doc)
        {
            var storage = Storage(doc, Schema(false));
            if (storage == null) return false;
            doc.Delete(storage.Id);
            return true;
        }

        // ───────────────────────────── reading a comment ─────────────────────────────

        public static int Number(JsonObject comment) =>
            comment["number"] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;

        public static List<long> ElementIds(JsonObject comment) =>
            (comment["elementIds"] as JsonArray ?? new JsonArray()).OfType<JsonValue>().Select(v => v.TryGetValue<long>(out var id) ? id : 0).Where(id => id != 0).ToList();

        public static List<JsonObject> Replies(JsonObject comment) => (comment["replies"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();

        public static string Now() => DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

        public static bool OnView(JsonObject comment, View view) =>
            string.Equals(CommandLibrary.Text(comment, "viewUniqueId"), view.UniqueId, StringComparison.OrdinalIgnoreCase);

        /// <summary>A point of a mark, [x, y, z] in mm, as a model point in feet.</summary>
        public static XYZ Point(JsonNode point)
        {
            if (!(point is JsonArray array) || array.Count < 2) return null;
            double At(int i) => i < array.Count && array[i] is JsonValue v && v.TryGetValue<double>(out var number) ? number / 304.8 : 0;
            return new XYZ(At(0), At(1), At(2));
        }

        /// <summary>The marks of comments as strokes, labels and dimensions, each carrying its comment's number.</summary>
        public static void Geometry(ViewFrame frame, IEnumerable<JsonObject> comments, List<Stroke> strokes, List<SketchLabel> labels, List<SketchDimension> dimensions)
        {
            foreach (var comment in comments)
            {
                var number = Number(comment);
                var index = 0;
                foreach (var mark in (comment["marks"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    index++;
                    var kind = (CommandLibrary.Text(mark, "kind") ?? "line").Trim().ToLowerInvariant();
                    var points = (mark["points"] as JsonArray ?? new JsonArray()).Select(Point).Where(p => p != null).ToList();
                    var text = CommandLibrary.Text(mark, "text");
                    var color = CommandLibrary.Text(mark, "color") ?? MarkColor;
                    var group = number + "." + index;
                    if (points.Count == 0) continue;

                    Stroke Line(XYZ a, XYZ b, string shape) => new Stroke
                    {
                        Start = a, End = b, LengthFeet = a.DistanceTo(b), Comment = number, Color = color, Group = group, GroupShape = shape
                    };

                    switch (kind)
                    {
                        case "cloud":
                        case "rectangle":
                            if (points.Count < 2) break;
                            var corners = Corners(frame, points[0], points[1]);
                            var shape = kind == "cloud" ? "revision cloud around an area (rectangle)" : "rectangle";
                            for (var i = 0; i < 4; i++) strokes.Add(Line(corners[i], corners[(i + 1) % 4], shape));
                            break;

                        case "ellipse":
                            if (points.Count < 2) break;
                            var box = Corners(frame, points[0], points[1]);
                            double a = box[0].DistanceTo(box[1]) / 2, b = box[1].DistanceTo(box[2]) / 2;
                            strokes.Add(new Stroke
                            {
                                Kind = "ellipse", BoxMin = box[0], BoxMax = box[2], Comment = number, Color = color, Group = group, GroupShape = "ellipse",
                                LengthFeet = Math.PI * (3 * (a + b) - Math.Sqrt((3 * a + b) * (a + 3 * b)))
                            });
                            break;

                        case "text":
                            labels.Add(new SketchLabel { Text = text ?? "", Anchor = points[0], Comment = number });
                            break;

                        case "note":
                            labels.Add(new SketchLabel { Text = text ?? "", PointsTo = points[0], Anchor = points.Count > 1 ? points[1] : points[0], Comment = number });
                            break;

                        case "dimension":
                            if (points.Count < 2) break;
                            double wanted;
                            var has = double.TryParse(new string((text ?? "").Where(c => char.IsDigit(c) || c == '.' || c == '-').ToArray()), NumberStyles.Float, CultureInfo.InvariantCulture, out wanted);
                            dimensions.Add(new SketchDimension { From = points[0], To = points[1], Text = text, WantedMm = has ? wanted : (double?)null, Comment = number });
                            break;

                        default: // arrow, line, polyline
                            for (var i = 0; i + 1 < points.Count; i++)
                                strokes.Add(Line(points[i], points[i + 1], kind == "arrow" ? "arrow" : null));
                            break;
                    }
                }
            }
        }

        /// <summary>The four corners, in the plane of the view, of the box between two opposite corners.</summary>
        public static XYZ[] Corners(ViewFrame frame, XYZ first, XYZ second)
        {
            P2 a = frame.Uv(first), b = frame.Uv(second);
            double minU = Math.Min(a.U, b.U), maxU = Math.Max(a.U, b.U), minV = Math.Min(a.V, b.V), maxV = Math.Max(a.V, b.V);
            XYZ At(double u, double v) => first + frame.Right.Multiply((u - a.U) / 304.8) + frame.Up.Multiply((v - a.V) / 304.8);
            return new[] { At(minU, minV), At(maxU, minV), At(maxU, maxV), At(minU, maxV) };
        }
    }
}
