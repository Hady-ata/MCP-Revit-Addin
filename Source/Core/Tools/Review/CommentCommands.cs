using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core.Scripting;
using MCP.Core.Sketching;

namespace MCP.Core.Tools.Review
{
    // Review comments on views. Answers carry "status"; errors are {"status":"error","message":...},
    // as in docs/reference. This add-in has no comments layer in Revit: comments are made with these
    // tools (or imported), and are seen in the picture read_comments returns and in the exports.

    internal static class ReviewSupport
    {
        public const string Category = "Review";

        public static McpException Error(string message) =>
            new McpException(McpErrorCodes.InvalidParams, JsonCompat.Serialize(new Dictionary<string, object> { ["status"] = "error", ["message"] = message }));

        public static Dictionary<string, object> Ok(string message) => new Dictionary<string, object> { ["status"] = "success", ["message"] = message };

        public static View ViewOf(CommandContext context, string name = "viewId")
        {
            var id = context.Params.GetElementId(name);
            if (id != null && id != ElementId.InvalidElementId) return ToolSupport.RequireView(context.Document, id.GetIdValue());
            return context.Document.ActiveView ?? throw Error("There is no active view. Pass viewId.");
        }

        /// <summary>The comment meant by 'id' (on any view) or by 'number' on the view.</summary>
        public static JsonObject Find(CommandContext context, List<JsonObject> comments)
        {
            var id = (context.Params.GetString("id") ?? "").Trim();
            if (id.Length > 0)
                return comments.FirstOrDefault(c => string.Equals(CommandLibrary.Text(c, "id"), id, StringComparison.OrdinalIgnoreCase))
                       ?? throw Error($"No comment with the id '{id}'. Call read_comments.");

            var view = ViewOf(context);
            var number = context.Params.GetInt("number", 0);
            return comments.FirstOrDefault(c => CommentStore.OnView(c, view) && CommentStore.Number(c) == number)
                   ?? throw Error($"No comment {number} on '{view.Name}'. Call read_comments.");
        }

        public static string Status(string text, bool required)
        {
            var status = (text ?? "").Trim().ToLowerInvariant();
            if (status.Length == 0 && !required) return null;
            if (status == "open" || status == "resolved") return status;
            throw Error("'status' must be 'open' or 'resolved'.");
        }

        public static void Touch(JsonObject comment) => comment["modified"] = CommentStore.Now();
    }

    public sealed class AddCommentsCommand : QueryCommandBase
    {
        public override string Name => "add_comments";
        public override string Category => ReviewSupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Adds your own review comments to a view (signed 'AI'): use it to review a drawing and point things out, such " +
            "as a missing tag, a clash, a door that opens the wrong way. Each comment has 'note' (what you found or what " +
            "should be done, a sentence or two) and 'marks' that locate it. A mark is { kind, points, text? } with points " +
            "in MODEL millimetres [[x,y,z], ...], taken from element locations or boxes: cloud / rectangle / ellipse take " +
            "2 opposite corners (leave a margin around the problem); arrow / line take [tail, head]; polyline every " +
            "vertex; text takes [anchor] and text; note takes [arrowTip, labelAnchor] and text; dimension takes [from, to] " +
            "and, as text, the length it should be. Optional per comment: 'elementIds' (the elements it is about), " +
            "'assignee', 'dueDate' (yyyy-MM-dd), 'viewId'. Comments are kept on this computer until the user asks to " +
            "publish them. This add-in does not draw them in Revit: the user sees them in the picture read_comments " +
            "returns and in exports. On a sheet pass pointsIn='sheet' with points in sheet mm. Example: " +
            "[{\"note\":\"Door D12 has no tag\",\"marks\":[{\"kind\":\"cloud\",\"points\":[[1200,3400,0],[2400,4600,0]]}]}]";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("comments", "Comments: [{ note, viewId?, elementIds?, assignee?, dueDate?, marks: [{ kind, points: [[x,y,z] mm, ...], text?, color? }] }].", "object", required: true)
            .Integer("viewId", "View or sheet to comment on. Omit for the active view.")
            .Integer("onViewId", "Accepted for compatibility; on a sheet give sheet points with pointsIn='sheet'.")
            .String("pointsIn", "On a sheet: 'sheet' for points in sheet mm. Model points on a sheet are not placed; comment on the view itself.", false, "model")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var view = ReviewSupport.ViewOf(context);
            var given = context.Params.GetArray("comments")?.ToList() ?? new List<JsonElement>();
            if (given.Count == 0) throw ReviewSupport.Error("'comments' is empty.");
            var sheetPoints = string.Equals((context.Params.GetString("pointsIn") ?? "model").Trim(), "sheet", StringComparison.OrdinalIgnoreCase);

            var all = CommentStore.Load(doc);
            var added = new List<object>();
            foreach (var item in given)
            {
                if (item.ValueKind != JsonValueKind.Object) throw ReviewSupport.Error("Every comment must be an object with 'note' and 'marks'.");
                var node = (JsonObject)JsonNode.Parse(item.GetRawText());
                var target = view;
                if (node["viewId"] is JsonValue own && own.TryGetValue<long>(out var ownId) && !(view is ViewSheet)) target = ToolSupport.RequireView(doc, ownId);
                if (target is ViewSheet && !sheetPoints)
                    throw ReviewSupport.Error($"'{target.Name}' is a sheet. Comment on the view itself (pass its viewId), or pass pointsIn='sheet' with points in sheet mm.");

                var marks = new JsonArray();
                foreach (var mark in (node["marks"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var points = mark["points"] as JsonArray;
                    if (points == null || points.Count == 0 || points.Any(p => CommentStore.Point(p) == null))
                        throw ReviewSupport.Error("Every mark needs 'points': [[x,y,z], ...] in mm.");
                    marks.Add(new JsonObject
                    {
                        ["kind"] = (CommandLibrary.Text(mark, "kind") ?? "line").Trim().ToLowerInvariant(),
                        ["points"] = JsonNode.Parse(points.ToJsonString()),
                        ["text"] = CommandLibrary.Text(mark, "text"),
                        ["color"] = CommandLibrary.Text(mark, "color") ?? CommentStore.MarkColor
                    });
                }

                var number = all.Where(c => CommentStore.OnView(c, target)).Select(CommentStore.Number).DefaultIfEmpty(0).Max() + 1;
                var elementIds = (node["elementIds"] as JsonArray ?? new JsonArray()).OfType<JsonValue>()
                    .Select(v => v.TryGetValue<long>(out var id) ? id : 0).Where(id => id != 0).ToList();
                var now = CommentStore.Now();
                var comment = new JsonObject
                {
                    ["id"] = Guid.NewGuid().ToString(),
                    ["viewUniqueId"] = target.UniqueId,
                    ["viewName"] = target.Name,
                    ["number"] = number,
                    ["instruction"] = CommandLibrary.Text(node, "note") ?? "",
                    ["author"] = "AI",
                    ["status"] = "open",
                    ["assignee"] = CommandLibrary.Text(node, "assignee") ?? "",
                    ["dueDate"] = CommandLibrary.Text(node, "dueDate") ?? "",
                    ["elementIds"] = new JsonArray(elementIds.Select(id => (JsonNode)JsonValue.Create(id)).ToArray()),
                    ["published"] = false,
                    ["created"] = now,
                    ["modified"] = now,
                    ["replies"] = new JsonArray(),
                    ["marks"] = marks
                };
                all.Add(comment);
                added.Add(new Dictionary<string, object>
                {
                    ["number"] = number, ["id"] = CommandLibrary.Text(comment, "id"), ["note"] = CommandLibrary.Text(comment, "instruction"),
                    ["marks"] = marks.Count, ["elementIds"] = elementIds, ["view"] = target.Name
                });
            }
            CommentStore.Save(doc, all);

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["message"] = $"Added {added.Count} AI comment(s) on '{view.Name}'. They are kept on this computer until the user publishes them; they are not drawn in Revit.",
                ["view"] = view.Name,
                ["added"] = added
            };
        }
    }

    public sealed class ReadCommentsCommand : QueryCommandBase
    {
        public override string Name => "read_comments";
        public override string Category => ReviewSupport.Category;

        public override string Description =>
            "Reads the review comments on a view: numbered comments, each with 'instruction', author ('AI' = written by " +
            "you), status (open / resolved), replies, whether it is published into the model, 'id' (stable: use it with " +
            "reply_to_comment and update_comment from any view), 'assignee', 'dueDate', 'elementIds' (the elements it is " +
            "about: act on those) and its marks as exact geometry. Call it when the user asks you to look at, work " +
            "through or answer the comments. Take the OPEN ones in number order; after doing one, reply_to_comment with " +
            "what you did and mark it resolved. A comment with no instruction: infer from the marks, or ask. The answer " +
            "starts with a summary in words, then JSON: 'comments'; 'shapes' (the marks as shapes: rectangle, revision " +
            "cloud, ellipse, arrow, polyline, with corner vertices, length, width and height, area, labels inside, the " +
            "room it is in and the walls it crosses, touches or is near); 'labels' (texts and notes; 'pointsToXyz' is what " +
            "a note's arrow points at); 'strokes' (every line, with angle); 'dimensions' ('measuredMm' is the real " +
            "length, 'wantedMm' and 'changeMm' the length asked for); 'context' (level, and in sections and elevations " +
            "the grids and levels with their place in the view). All values in mm: 'xyz' is model coordinates, 'uv' is 2D " +
            "in the plane of the view; plan vertices carry the nearest grids, e.g. 'A/3 (+450, -120)'. A picture of the " +
            "view with the marks and numbers drawn in comes with it.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Integer("viewId", "View element id. Omit for the active view; when it has no comments, the view commented on most recently.")
            .String("status", "'all' (default), 'open' or 'resolved'.", false, "all")
            .Boolean("includeImage", "Also return a picture. Default true.", false, true)
            .Integer("pixelSize", "Picture width in pixels, 256-4096. Default 1500.", false, 1500)
            .Number("contextRadiusMm", "How far around the marks to look for walls, in mm. Default 1000; 0 turns it off.", false, 1000)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var all = CommentStore.Load(doc);
            var view = ReviewSupport.ViewOf(context);

            if (!context.Params.Has("viewId") && !all.Any(c => CommentStore.OnView(c, view)))
            {
                // Nothing on the active view: the view that was commented on last.
                var latest = all.OrderByDescending(c => CommandLibrary.Text(c, "modified"), StringComparer.Ordinal)
                    .Select(c => doc.GetElement(CommandLibrary.Text(c, "viewUniqueId") ?? "") as View).FirstOrDefault(v => v != null);
                if (latest != null) view = latest;
            }

            var wanted = (context.Params.GetString("status") ?? "all").Trim().ToLowerInvariant();
            var comments = all.Where(c => CommentStore.OnView(c, view) && (wanted == "all" || wanted.Length == 0 || CommandLibrary.Text(c, "status") == wanted))
                .OrderBy(CommentStore.Number).ToList();

            var frame = new ViewFrame(view);
            var strokes = new List<Stroke>();
            var labels = new List<SketchLabel>();
            var dimensions = new List<SketchDimension>();
            CommentStore.Geometry(frame, comments, strokes, labels, dimensions);

            var result = SketchAnalysis.Analyse(doc, frame, strokes, labels, dimensions, Math.Max(0, context.Params.GetDouble("contextRadiusMm", 1000)), owned =>
                comments.Select(c =>
                {
                    var number = CommentStore.Number(c);
                    var line = $"Comment {number} [{CommandLibrary.Text(c, "status")}, by {CommandLibrary.Text(c, "author")}]: \"{CommandLibrary.Text(c, "instruction")}\"";
                    if (!string.IsNullOrEmpty(CommandLibrary.Text(c, "assignee"))) line += $" [assigned to {CommandLibrary.Text(c, "assignee")}]";
                    if (!string.IsNullOrEmpty(CommandLibrary.Text(c, "dueDate"))) line += $" [due {CommandLibrary.Text(c, "dueDate")}]";
                    var ids = CommentStore.ElementIds(c);
                    if (ids.Count > 0) line += " [elements " + string.Join(", ", ids) + "]";
                    var replies = CommentStore.Replies(c);
                    if (replies.Count > 0) line += $" ({replies.Count} repl{(replies.Count == 1 ? "y" : "ies")}, last: {CommandLibrary.Text(replies[replies.Count - 1], "author")})";
                    if (owned.TryGetValue(number, out var shapes)) line += " → " + string.Join(", ", shapes);
                    return line;
                }).ToList());

            List<string> Tags(string key, int number) =>
                ((IEnumerable<object>)result[key] ?? new List<object>()).Cast<Dictionary<string, object>>()
                .Where(r => r.TryGetValue("comment", out var owner) && owner != null && Convert.ToInt32(owner, CultureInfo.InvariantCulture) == number)
                .Select(r => r.TryGetValue("tag", out var tag) ? tag as string : null).Where(t => t != null).ToList();

            var rows = comments.Select(c =>
            {
                var number = CommentStore.Number(c);
                return (object)new Dictionary<string, object>
                {
                    ["number"] = number,
                    ["id"] = CommandLibrary.Text(c, "id"),
                    ["instruction"] = CommandLibrary.Text(c, "instruction"),
                    ["author"] = CommandLibrary.Text(c, "author"),
                    ["status"] = CommandLibrary.Text(c, "status"),
                    ["assignee"] = CommandLibrary.Text(c, "assignee"),
                    ["dueDate"] = CommandLibrary.Text(c, "dueDate"),
                    ["elementIds"] = CommentStore.ElementIds(c),
                    ["published"] = CommandLibrary.Flag(c, "published"),
                    ["created"] = CommandLibrary.Text(c, "created"),
                    ["modified"] = CommandLibrary.Text(c, "modified"),
                    ["replies"] = c["replies"] ?? new JsonArray(),
                    ["shapes"] = Tags("shapes", number),
                    ["notes"] = Tags("labels", number),
                    ["marks"] = (c["marks"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(m => CommandLibrary.Text(m, "kind")).ToList(),
                    ["dimensions"] = result["dimensions"] == null ? new List<object>() : ((List<object>)result["dimensions"]).Cast<Dictionary<string, object>>()
                        .Where(d => d.TryGetValue("comment", out var owner) && Convert.ToInt32(owner, CultureInfo.InvariantCulture) == number).Cast<object>().ToList()
                };
            }).ToList();

            var answer = new Dictionary<string, object>
            {
                ["textBefore"] = result["summary"], ["status"] = "success", ["source"] = "comments", ["summary"] = result["summary"],
                ["view"] = result["view"], ["comments"] = rows, ["shapes"] = result["shapes"], ["labels"] = result["labels"],
                ["dimensions"] = result["dimensions"], ["strokes"] = result["strokes"], ["context"] = result["context"]
            };

            if (context.Params.GetBool("includeImage", true) && comments.Count > 0)
            {
                var points = strokes.SelectMany(s => s.Start != null ? new[] { s.Start, s.End } : new[] { s.BoxMin, s.BoxMax })
                    .Concat(labels.Select(l => l.Anchor)).Concat(dimensions.SelectMany(d => new[] { d.From, d.To })).ToList();
                var numbers = comments.Select(c =>
                {
                    var first = (c["marks"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(m => CommentStore.Point((m["points"] as JsonArray)?.FirstOrDefault())).FirstOrDefault(p => p != null);
                    return first == null ? null : Tuple.Create(first, CommentStore.Number(c).ToString(CultureInfo.InvariantCulture));
                }).Where(t => t != null).Concat(labels.Select(l => Tuple.Create(l.Anchor, l.Text))).ToList();
                var drawn = strokes.Concat(dimensions.Select(d => new Stroke { Start = d.From, End = d.To }))
                    .Concat(labels.Where(l => l.PointsTo != null).Select(l => new Stroke { Start = l.Anchor, End = l.PointsTo })).ToList();

                var image = ViewImage.Capture(doc, view, context.Params.GetInt("pixelSize", 1500), points, Math.Max(3.0, 0.02 * view.Scale),
                    () => ViewImage.Draw(doc, frame, drawn, numbers, new Color(124, 58, 237)), context.Warnings);
                if (image != null) answer["files"] = new List<Dictionary<string, object>> { image };
            }
            return answer;
        }
    }

    public sealed class ReplyToCommentCommand : QueryCommandBase
    {
        public override string Name => "reply_to_comment";
        public override string Category => ReviewSupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Replies to a review comment (signed 'AI'), and can change its status. Use it after working on a comment to " +
            "say what you did, e.g. 'Added a 200 mm wall from A/1 to B/1', with status='resolved' when it is done; or to " +
            "ask the user a question about it.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Integer("number", "Comment number on that view (from read_comments). Ignored when 'id' is given.", required: true)
            .String("text", "Your reply.", required: true)
            .String("status", "Optional new status: 'open' or 'resolved'.")
            .Integer("viewId", "View element id. Omit for the active view.")
            .String("id", "Comment id (from read_comments): finds it on any view.")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var all = CommentStore.Load(doc);
            var comment = ReviewSupport.Find(context, all);
            var text = (context.Params.GetString("text") ?? "").Trim();
            if (text.Length == 0) throw ReviewSupport.Error("'text' is empty.");
            var status = ReviewSupport.Status(context.Params.GetString("status"), false);

            var replies = comment["replies"] as JsonArray;
            if (replies == null) comment["replies"] = replies = new JsonArray();
            replies.Add(new JsonObject { ["author"] = "AI", ["text"] = text, ["utc"] = CommentStore.Now() });
            if (status != null) comment["status"] = status;
            ReviewSupport.Touch(comment);
            CommentStore.Save(doc, all);
            return ReviewSupport.Ok($"Replied to comment {CommentStore.Number(comment)}." + (status == null ? "" : $" It is now {status}."));
        }
    }

    public sealed class SetCommentStatusCommand : QueryCommandBase
    {
        public override string Name => "set_comment_status";
        public override string Category => ReviewSupport.Category;
        public override bool ReadOnly => false;

        public override string Description => "Sets the status of a review comment to 'open' or 'resolved'.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Integer("number", "Comment number on that view. Ignored when 'id' is given.", required: true)
            .String("status", "'open' or 'resolved'.", required: true)
            .Integer("viewId", "View element id. Omit for the active view.")
            .String("id", "Comment id (from read_comments): finds it on any view.")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var all = CommentStore.Load(doc);
            var comment = ReviewSupport.Find(context, all);
            var status = ReviewSupport.Status(context.Params.GetString("status"), true);
            comment["status"] = status;
            ReviewSupport.Touch(comment);
            CommentStore.Save(doc, all);
            return ReviewSupport.Ok($"Comment {CommentStore.Number(comment)} is now {status}.");
        }
    }

    public sealed class UpdateCommentCommand : QueryCommandBase
    {
        public override string Name => "update_comment";
        public override string Category => ReviewSupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Changes a review comment: who it is assigned to, its due date, the elements it is about, and optionally its " +
            "instruction or status. Pass only what changes; an empty string clears assignee or dueDate.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Integer("number", "Comment number on that view. Ignored when 'id' is given.", false, 0)
            .String("id", "Comment id (from read_comments): finds it on any view.")
            .String("assignee", "Who should act on it ('' clears).")
            .String("dueDate", "Due date yyyy-MM-dd ('' clears).")
            .Array("elementIds", "Element ids the comment is about (added to the ones it has).", "integer")
            .Boolean("replaceElements", "Replace its elements instead of adding to them.", false, false)
            .String("note", "New instruction text (omit to keep).")
            .String("status", "New status 'open' or 'resolved' (omit to keep).")
            .Integer("viewId", "View element id. Omit for the active view.")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var args = context.Params;
            var all = CommentStore.Load(doc);
            var comment = ReviewSupport.Find(context, all);

            if (args.Has("assignee")) comment["assignee"] = (args.GetString("assignee") ?? "").Trim();
            if (args.Has("dueDate"))
            {
                var due = (args.GetString("dueDate") ?? "").Trim();
                if (due.Length > 0 && !DateTime.TryParseExact(due, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    throw ReviewSupport.Error("'dueDate' must be yyyy-MM-dd, or '' to clear it.");
                comment["dueDate"] = due;
            }
            if (args.Has("elementIds"))
            {
                var ids = args.GetBool("replaceElements", false) ? new List<long>() : CommentStore.ElementIds(comment);
                foreach (var id in args.GetElementIds("elementIds") ?? new List<ElementId>())
                    if (!ids.Contains(id.GetIdValue())) ids.Add(id.GetIdValue());
                comment["elementIds"] = new JsonArray(ids.Select(id => (JsonNode)JsonValue.Create(id)).ToArray());
            }
            if (args.Has("note") && args.GetString("note") != null) comment["instruction"] = args.GetString("note");
            var status = ReviewSupport.Status(args.GetString("status"), false);
            if (status != null) comment["status"] = status;

            ReviewSupport.Touch(comment);
            CommentStore.Save(doc, all);

            var assignee = CommandLibrary.Text(comment, "assignee");
            var dueDate = CommandLibrary.Text(comment, "dueDate");
            return ReviewSupport.Ok($"Updated comment {CommentStore.Number(comment)}: assignee {(string.IsNullOrEmpty(assignee) ? "none" : assignee)}, " +
                                    $"due {(string.IsNullOrEmpty(dueDate) ? "none" : dueDate)}, {CommentStore.ElementIds(comment).Count} element(s), {CommandLibrary.Text(comment, "status")}.");
        }
    }

    public sealed class PublishCommentsCommand : QueryCommandBase
    {
        public override string Name => "publish_comments";
        public override string Category => ReviewSupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Copies the review comments kept on this computer into the Revit model (Extensible Storage), so that everyone " +
            "who opens the model has them. ONLY when the user asks to publish or share them. It changes the model in one " +
            "transaction; the user must then save or synchronise.";

        public override object InputSchema { get; } = ToolSchema.Create().Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var all = CommentStore.Load(doc);
            if (all.Count == 0) throw ReviewSupport.Error("There are no comments to publish.");

            foreach (var comment in all) comment["published"] = true;
            var result = context.Dispatcher.RunInTransaction(context, "MCP: publish comments", () =>
            {
                CommentStore.WritePublished(doc, all);
                return ReviewSupport.Ok($"Published {all.Count} comment(s) into the model. Save or synchronise the model to share them.");
            });
            if (!doc.IsModifiable && CommentStore.Published(doc).Count == all.Count) CommentStore.Save(doc, all); // kept, not rolled back
            return result;
        }
    }

    public sealed class FlushCommentsCommand : QueryCommandBase
    {
        public override string Name => "flush_comments";
        public override string Category => ReviewSupport.Category;
        public override bool Destructive => true;

        public override string Description =>
            "Removes review comments, ONLY when the user asks. scope: 'resolved' = the resolved comments on the view; " +
            "'view' = every comment on the view kept on this computer; 'model' = every comment of this model kept on this " +
            "computer; 'published' = the copy published in the model, for everyone (it changes the model; a save or " +
            "synchronise is needed). Confirm with the user before 'model' or 'published'.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("scope", "'resolved', 'view', 'model' or 'published'.", false, "resolved")
            .Integer("viewId", "View element id (for 'resolved' and 'view'). Omit for the active view.")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var scope = (context.Params.GetString("scope") ?? "resolved").Trim().ToLowerInvariant();
            var all = CommentStore.Load(doc);

            if (scope == "published")
            {
                return context.Dispatcher.RunInTransaction(context, "MCP: remove published comments", () =>
                {
                    if (!CommentStore.DeletePublished(doc)) throw ReviewSupport.Error("The model has no published comments.");
                    foreach (var comment in all) comment["published"] = false;
                    CommentStore.Save(doc, all);
                    return ReviewSupport.Ok("Removed the published comments from the model. Save or synchronise the model; the comments kept on this computer stay.");
                });
            }

            Func<JsonObject, bool> goes;
            string what;
            if (scope == "model")
            {
                goes = c => true;
                what = "in this model";
            }
            else if (scope == "view" || scope == "resolved")
            {
                var view = ReviewSupport.ViewOf(context);
                goes = c => CommentStore.OnView(c, view) && (scope == "view" || CommandLibrary.Text(c, "status") == "resolved");
                what = "on this view";
            }
            else throw ReviewSupport.Error("'scope' must be 'resolved', 'view', 'model' or 'published'.");

            var kept = all.Where(c => !goes(c)).ToList();
            var removed = all.Count - kept.Count;
            CommentStore.Save(doc, kept);
            var stillPublished = all.Where(goes).Count(c => CommandLibrary.Flag(c, "published"));
            return ReviewSupport.Ok($"Removed {removed} {(scope == "resolved" ? "resolved" : "local")} comments {what}." +
                                    (stillPublished > 0 ? $" {stillPublished} of them are also published in the model and will be read from there again; use scope 'published' to remove that copy." : ""));
        }
    }
}
