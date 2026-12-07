using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core.Scripting;
using MCP.Core.Sketching;

namespace MCP.Core.Tools.Review
{
    // Review comments out to, and back from, files: CSV for Excel and BCF 2.1 for coordination tools.

    internal static class CommentFiles
    {
        public static readonly string[] Columns =
        {
            "Id", "View", "ViewUniqueId", "Number", "Status", "Author", "Assignee", "DueDate", "Created", "Modified", "Instruction", "ElementIds", "Replies", "Published"
        };

        // ───────────────────────────── CSV ─────────────────────────────

        public static string Csv(IEnumerable<JsonObject> comments)
        {
            var text = new StringBuilder();
            text.AppendLine(string.Join(",", Columns));
            foreach (var c in comments)
            {
                var replies = string.Join(" || ", CommentStore.Replies(c).Select(r =>
                    $"{Short(CommandLibrary.Text(r, "utc"))} | {CommandLibrary.Text(r, "author")} | {CommandLibrary.Text(r, "text")}"));
                text.AppendLine(string.Join(",", new[]
                {
                    CommandLibrary.Text(c, "id"), CommandLibrary.Text(c, "viewName"), CommandLibrary.Text(c, "viewUniqueId"),
                    CommentStore.Number(c).ToString(CultureInfo.InvariantCulture), CommandLibrary.Text(c, "status"), CommandLibrary.Text(c, "author"),
                    CommandLibrary.Text(c, "assignee"), CommandLibrary.Text(c, "dueDate"), CommandLibrary.Text(c, "created"), CommandLibrary.Text(c, "modified"),
                    CommandLibrary.Text(c, "instruction"), string.Join(" ", CommentStore.ElementIds(c)), replies, CommandLibrary.Flag(c, "published") ? "yes" : "no"
                }.Select(Cell)));
            }
            return text.ToString();
        }

        private static string Short(string utc) =>
            DateTime.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time)
                ? time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "Z" : utc ?? "";

        private static string Cell(string value)
        {
            value = value ?? "";
            return value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        }

        /// <summary>Rows of a CSV file as dictionaries keyed by the header.</summary>
        public static List<Dictionary<string, string>> ReadCsv(string text)
        {
            var rows = new List<List<string>>();
            var row = new List<string>();
            var cell = new StringBuilder();
            var quoted = false;
            text = text.TrimStart('﻿');
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (quoted)
                {
                    if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else if (c == '"') quoted = false;
                    else cell.Append(c);
                }
                else if (c == '"') quoted = true;
                else if (c == ',')
                {
                    row.Add(cell.ToString());
                    cell.Clear();
                }
                else if (c == '\n' || c == '\r')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    row.Add(cell.ToString());
                    cell.Clear();
                    if (row.Count > 1 || row[0].Length > 0) rows.Add(row);
                    row = new List<string>();
                }
                else cell.Append(c);
            }
            row.Add(cell.ToString());
            if (row.Count > 1 || row[0].Length > 0) rows.Add(row);

            var result = new List<Dictionary<string, string>>();
            if (rows.Count == 0) return result;
            var header = rows[0];
            foreach (var line in rows.Skip(1))
            {
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < header.Count && i < line.Count; i++) map[header[i].Trim()] = line[i];
                result.Add(map);
            }
            return result;
        }

        // ───────────────────────────── BCF 2.1 ─────────────────────────────

        public static void WriteBcf(Document doc, string path, List<JsonObject> comments)
        {
            using (var file = new FileStream(path, FileMode.Create))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
            {
                Add(zip, "bcf.version", new XDocument(new XElement("Version", new XAttribute("VersionId", "2.1"), new XElement("DetailedVersion", "2.1"))));

                foreach (var c in comments)
                {
                    var id = CommandLibrary.Text(c, "id");
                    var instruction = CommandLibrary.Text(c, "instruction") ?? "";
                    var title = $"{CommandLibrary.Text(c, "viewName")} #{CommentStore.Number(c)}: " + (instruction.Length > 80 ? instruction.Substring(0, 80) + "…" : instruction);
                    var viewpointId = Guid.NewGuid().ToString();

                    var topic = new XElement("Topic", new XAttribute("Guid", id), new XAttribute("TopicType", "Issue"),
                        new XAttribute("TopicStatus", CommandLibrary.Text(c, "status") == "resolved" ? "Closed" : "Open"),
                        new XElement("Title", title),
                        new XElement("CreationDate", CommandLibrary.Text(c, "created")),
                        new XElement("CreationAuthor", CommandLibrary.Text(c, "author")),
                        new XElement("ModifiedDate", CommandLibrary.Text(c, "modified")));
                    if (!string.IsNullOrEmpty(CommandLibrary.Text(c, "dueDate"))) topic.Add(new XElement("DueDate", CommandLibrary.Text(c, "dueDate") + "T00:00:00Z"));
                    if (!string.IsNullOrEmpty(CommandLibrary.Text(c, "assignee"))) topic.Add(new XElement("AssignedTo", CommandLibrary.Text(c, "assignee")));
                    topic.Add(new XElement("Description", instruction));

                    var markup = new XElement("Markup", topic);
                    foreach (var reply in CommentStore.Replies(c))
                        markup.Add(new XElement("Comment", new XAttribute("Guid", Guid.NewGuid().ToString()),
                            new XElement("Date", CommandLibrary.Text(reply, "utc")),
                            new XElement("Author", CommandLibrary.Text(reply, "author")),
                            new XElement("Comment", CommandLibrary.Text(reply, "text")),
                            new XElement("Viewpoint", new XAttribute("Guid", viewpointId))));
                    markup.Add(new XElement("Viewpoints", new XAttribute("Guid", viewpointId), new XElement("Viewpoint", "viewpoint.bcfv")));

                    Add(zip, id + "/markup.bcf", new XDocument(markup));
                    Add(zip, id + "/viewpoint.bcfv", new XDocument(Viewpoint(doc, c, viewpointId)));
                }
            }
        }

        private static void Add(ZipArchive zip, string name, XDocument document)
        {
            using (var stream = zip.CreateEntry(name).Open())
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                document.Save(writer);
        }

        /// <summary>A camera looking at the commented area the way its view does, and the elements the comment is about.</summary>
        private static XElement Viewpoint(Document doc, JsonObject comment, string guid)
        {
            var info = new XElement("VisualizationInfo", new XAttribute("Guid", guid));

            var ids = CommentStore.ElementIds(comment);
            if (ids.Count > 0)
            {
                var selection = new XElement("Selection");
                foreach (var id in ids)
                {
                    var element = doc.GetElement(RevitCompat.ToElementId(id));
                    if (element == null) continue;
                    selection.Add(new XElement("Component", new XAttribute("IfcGuid", IfcGuid(ExportUtils.GetExportId(doc, element.Id))),
                        new XElement("OriginatingSystem", "Autodesk Revit"), new XElement("AuthoringToolId", id.ToString(CultureInfo.InvariantCulture))));
                }
                info.Add(new XElement("Components", selection));
            }

            var points = (comment["marks"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .SelectMany(m => (m["points"] as JsonArray ?? new JsonArray()).Select(CommentStore.Point)).Where(p => p != null).ToList();
            var view = doc.GetElement(CommandLibrary.Text(comment, "viewUniqueId") ?? "") as View;
            if (points.Count > 0 && view != null && !(view is ViewSheet))
            {
                var frame = new ViewFrame(view);
                var centre = new XYZ(points.Average(p => p.X), points.Average(p => p.Y), points.Average(p => p.Z));
                var size = Math.Max(10.0, points.Max(p => p.DistanceTo(centre)) * 3);
                var eye = centre + frame.Normal.Multiply(Math.Max(30.0, size));
                XElement Vector(string name, XYZ v, double factor) => new XElement(name,
                    new XElement("X", (v.X * factor).ToString("R", CultureInfo.InvariantCulture)),
                    new XElement("Y", (v.Y * factor).ToString("R", CultureInfo.InvariantCulture)),
                    new XElement("Z", (v.Z * factor).ToString("R", CultureInfo.InvariantCulture)));

                info.Add(new XElement("OrthogonalCamera",
                    Vector("CameraViewPoint", eye, 0.3048), Vector("CameraDirection", frame.Normal.Negate(), 1), Vector("CameraUpVector", frame.Up, 1),
                    new XElement("ViewToWorldScale", (size * 0.3048).ToString("R", CultureInfo.InvariantCulture))));
            }
            return info;
        }

        /// <summary>A GUID the way IFC writes it: 22 characters of its own base 64.</summary>
        private static string IfcGuid(Guid guid)
        {
            const string digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz_$";
            var hex = guid.ToString("N");
            var text = new StringBuilder(22);
            var first = Convert.ToInt32(hex.Substring(0, 2), 16);
            text.Append(digits[first >> 6]).Append(digits[first & 63]);
            for (var i = 2; i < 32; i += 6)
            {
                var value = Convert.ToInt32(hex.Substring(i, 6), 16);
                text.Append(digits[(value >> 18) & 63]).Append(digits[(value >> 12) & 63]).Append(digits[(value >> 6) & 63]).Append(digits[value & 63]);
            }
            return text.ToString();
        }

        /// <summary>The topics of a BCF file as rows with the columns of the CSV; replies as (author, text, utc).</summary>
        public static List<Dictionary<string, string>> ReadBcf(string path, Dictionary<string, List<Tuple<string, string, string>>> replies)
        {
            var rows = new List<Dictionary<string, string>>();
            using (var zip = ZipFile.OpenRead(path))
                foreach (var entry in zip.Entries.Where(e => e.FullName.EndsWith("markup.bcf", StringComparison.OrdinalIgnoreCase)))
                {
                    XDocument markup;
                    using (var stream = entry.Open()) markup = XDocument.Load(stream);
                    var topic = markup.Root?.Element("Topic");
                    if (topic == null) continue;

                    var id = (string)topic.Attribute("Guid") ?? "";
                    var status = ((string)topic.Attribute("TopicStatus") ?? "").Trim().ToLowerInvariant();
                    var due = (string)topic.Element("DueDate") ?? "";
                    rows.Add(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Id"] = id,
                        ["Status"] = status == "closed" || status == "resolved" || status == "done" ? "resolved" : status.Length == 0 ? "" : "open",
                        ["Assignee"] = (string)topic.Element("AssignedTo") ?? "",
                        ["DueDate"] = due.Length >= 10 ? due.Substring(0, 10) : due,
                        ["Instruction"] = (string)topic.Element("Description") ?? (string)topic.Element("Title") ?? "",
                        ["Author"] = (string)topic.Element("CreationAuthor") ?? ""
                    });
                    replies[id] = markup.Root.Elements("Comment")
                        .Select(c => Tuple.Create((string)c.Element("Author") ?? "", (string)c.Element("Comment") ?? "", (string)c.Element("Date") ?? "")).ToList();
                }
            return rows;
        }
    }

    public sealed class ExportCommentsCommand : QueryCommandBase
    {
        public override string Name => "export_comments";
        public override string Category => ReviewSupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Writes the review comments to a file. 'bcf' gives a BCF 2.1 .bcfzip for coordination tools: one topic per " +
            "comment with status, assignee, due date, replies, the elements it is about and a camera on the commented area. " +
            "'csv' gives a table that opens in Excel. Returns the file path. This add-in writes no snapshot pictures into " +
            "the BCF; 'snapshots' is accepted and ignored. BCF camera positions are in the model's internal coordinates.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("format", "'bcf' (default) or 'csv'.", false, "bcf")
            .String("path", "Output file. Omit for Documents\\MCP\\Comments\\<model>_comments_<date>.")
            .String("scope", "'model' (default, every view) or 'view' (one view).", false, "model")
            .String("status", "'all' (default), 'open' or 'resolved'.", false, "all")
            .String("snapshots", "Accepted for compatibility; no snapshots are written.", false, "comment")
            .Integer("viewId", "View element id for scope='view'. Omit for the active view.")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var args = context.Params;
            var format = (args.GetString("format") ?? "bcf").Trim().ToLowerInvariant();
            if (format != "bcf" && format != "csv") throw ReviewSupport.Error("'format' must be 'bcf' or 'csv'.");

            IEnumerable<JsonObject> comments = CommentStore.Load(doc);
            if (string.Equals((args.GetString("scope") ?? "model").Trim(), "view", StringComparison.OrdinalIgnoreCase))
            {
                var view = ReviewSupport.ViewOf(context);
                comments = comments.Where(c => CommentStore.OnView(c, view));
            }
            var status = (args.GetString("status") ?? "all").Trim().ToLowerInvariant();
            if (status == "open" || status == "resolved") comments = comments.Where(c => CommandLibrary.Text(c, "status") == status);
            var list = comments.OrderBy(c => CommandLibrary.Text(c, "viewName"), StringComparer.OrdinalIgnoreCase).ThenBy(CommentStore.Number).ToList();
            if (list.Count == 0) throw ReviewSupport.Error("There are no comments to export.");

            var path = (args.GetString("path") ?? "").Trim();
            if (path.Length == 0)
            {
                var folder = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MCP", "Comments")).FullName;
                var model = string.Concat((Path.GetFileNameWithoutExtension(doc.Title) ?? "model").Split(Path.GetInvalidFileNameChars()));
                path = Path.Combine(folder, $"{model}_comments_{DateTime.Now:yyyyMMdd_HHmm}." + (format == "bcf" ? "bcfzip" : "csv"));
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".");
                if (format == "csv") File.WriteAllText(path, CommentFiles.Csv(list), new UTF8Encoding(true)); // with a mark, so that Excel reads it as UTF-8
                else CommentFiles.WriteBcf(doc, path, list);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                throw ReviewSupport.Error($"The file could not be written: {ex.Message}");
            }

            return new Dictionary<string, object>
            {
                ["status"] = "success", ["message"] = $"Exported {list.Count} comment(s) to {format.ToUpperInvariant()}: {path}", ["path"] = path, ["count"] = list.Count
            };
        }
    }

    public sealed class ImportCommentsCommand : QueryCommandBase
    {
        public override string Name => "import_comments";
        public override string Category => ReviewSupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Reads a BCF (.bcfzip) or CSV file of review comments back in. Each topic or row is matched to a comment by its " +
            "id (the BCF topic Guid, the CSV 'Id' column, as exported) and updates its status, assignee, due date and " +
            "instruction, and adds the replies it does not have yet. Topics that match no comment are reported, or, with " +
            "createMissing, added to the view as comments with a note only.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("path", "Path of the .bcfzip, .bcf or .csv file.", required: true)
            .Boolean("createMissing", "Add topics that match no comment as new comments on the view. Default false.", false, false)
            .Integer("viewId", "View for the new comments. Omit for the active view.")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var path = context.Params.RequireString("path").Trim().Trim('"');
            if (!File.Exists(path)) throw ReviewSupport.Error($"File not found: {path}");

            var replies = new Dictionary<string, List<Tuple<string, string, string>>>(StringComparer.OrdinalIgnoreCase);
            List<Dictionary<string, string>> rows;
            try
            {
                rows = path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                    ? CommentFiles.ReadCsv(File.ReadAllText(path, Encoding.UTF8))
                    : CommentFiles.ReadBcf(path, replies);
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is System.Xml.XmlException || ex is UnauthorizedAccessException)
            {
                throw ReviewSupport.Error($"The file could not be read: {ex.Message}");
            }

            var all = CommentStore.Load(doc);
            var create = context.Params.GetBool("createMissing", false);
            var view = create ? ReviewSupport.ViewOf(context) : null;
            int updated = 0, created = 0, repliesAdded = 0;
            var unknown = new List<string>();

            foreach (var row in rows)
            {
                string Cell(string key) => row.TryGetValue(key, out var value) ? (value ?? "").Trim() : null;
                var id = Cell("Id") ?? "";
                var comment = all.FirstOrDefault(c => string.Equals(CommandLibrary.Text(c, "id"), id, StringComparison.OrdinalIgnoreCase));

                if (comment == null)
                {
                    if (!create)
                    {
                        unknown.Add(id.Length > 0 ? id : Cell("Instruction") ?? "(no id)");
                        continue;
                    }
                    var now = CommentStore.Now();
                    comment = new JsonObject
                    {
                        ["id"] = Guid.TryParse(id, out _) ? id : Guid.NewGuid().ToString(),
                        ["viewUniqueId"] = view.UniqueId, ["viewName"] = view.Name,
                        ["number"] = all.Where(c => CommentStore.OnView(c, view)).Select(CommentStore.Number).DefaultIfEmpty(0).Max() + 1,
                        ["instruction"] = "", ["author"] = string.IsNullOrEmpty(Cell("Author")) ? "Imported" : Cell("Author"), ["status"] = "open",
                        ["assignee"] = "", ["dueDate"] = "", ["elementIds"] = new JsonArray(), ["published"] = false,
                        ["created"] = now, ["modified"] = now, ["replies"] = new JsonArray(), ["marks"] = new JsonArray()
                    };
                    all.Add(comment);
                    created++;
                }
                else updated++;

                var status = (Cell("Status") ?? "").ToLowerInvariant();
                if (status == "open" || status == "resolved") comment["status"] = status;
                if (Cell("Assignee") != null) comment["assignee"] = Cell("Assignee");
                if (Cell("DueDate") != null) comment["dueDate"] = Cell("DueDate");
                if (!string.IsNullOrEmpty(Cell("Instruction"))) comment["instruction"] = Cell("Instruction");

                // Replies: from the BCF comments, or from the CSV cell "time | author | text || ...".
                var incoming = replies.TryGetValue(id, out var fromBcf) ? fromBcf : new List<Tuple<string, string, string>>();
                foreach (var part in (Cell("Replies") ?? "").Split(new[] { " || " }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var pieces = part.Split(new[] { " | " }, 3, StringSplitOptions.None);
                    if (pieces.Length == 3) incoming.Add(Tuple.Create(pieces[1], pieces[2], pieces[0]));
                }
                var have = comment["replies"] as JsonArray;
                if (have == null) comment["replies"] = have = new JsonArray();
                foreach (var reply in incoming)
                {
                    if (have.OfType<JsonObject>().Any(r => CommandLibrary.Text(r, "author") == reply.Item1 && CommandLibrary.Text(r, "text") == reply.Item2)) continue;
                    have.Add(new JsonObject { ["author"] = reply.Item1, ["text"] = reply.Item2, ["utc"] = string.IsNullOrEmpty(reply.Item3) ? CommentStore.Now() : reply.Item3 });
                    repliesAdded++;
                }
                ReviewSupport.Touch(comment);
            }
            CommentStore.Save(doc, all);

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["message"] = $"Imported {rows.Count} row(s): {updated} comment(s) updated, {created} created, {repliesAdded} repl{(repliesAdded == 1 ? "y" : "ies")} added, {unknown.Count} not matched.",
                ["updated"] = updated, ["created"] = created, ["repliesAdded"] = repliesAdded, ["notMatched"] = unknown
            };
        }
    }
}
