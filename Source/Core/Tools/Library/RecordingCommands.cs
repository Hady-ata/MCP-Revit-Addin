using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using MCP.Core.Compat;
using MCP.Core.Recording;
using MCP.Core.Scripting;

namespace MCP.Core.Tools.Library
{
    // Recordings of what the user did in Revit. Their answers carry "status", and their errors are
    // {"status": "error", "message": ...}, as in docs/reference. There is no recorder panel or
    // ribbon button: a recording starts and stops through these tools.

    internal static class RecordingSupport
    {
        public const string Category = "Recordings";

        public static McpException Error(string message) =>
            new McpException(McpErrorCodes.InvalidParams, JsonCompat.Serialize(new Dictionary<string, object> { ["status"] = "error", ["message"] = message }));

        /// <summary>The recording asked for; with no id the one being made, else the most recent.</summary>
        public static Dictionary<string, object> Wanted(CommandContext context)
        {
            var id = (context.Params.GetString("id") ?? "").Trim();
            if (id.Length == 0 || (StepRecorder.IsRecording && string.Equals(id, StepRecorder.CurrentId, StringComparison.OrdinalIgnoreCase)))
            {
                var live = StepRecorder.Live();
                if (live != null) return live;
            }

            var saved = StepRecorder.Find(id);
            if (saved != null) return saved;
            throw Error(id.Length == 0
                ? "No recordings yet. Call start_recording, let the user do the task once or a few times in Revit, then call stop_recording."
                : $"No recording '{id}'.");
        }

        public static Dictionary<string, object> Success(Dictionary<string, object> body)
        {
            var result = new Dictionary<string, object> { ["status"] = "success" };
            foreach (var pair in body) result[pair.Key] = pair.Value;
            return result;
        }
    }

    public sealed class StartRecordingCommand : QueryCommandBase
    {
        public override string Name => "start_recording";
        public override string Category => RecordingSupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Starts recording what the user does in Revit. Use it when the user offers to show how a task is done. Tell " +
            "them to do the task in Revit, two or three examples if they can, so that what stays the same and what varies " +
            "can be told apart, and to SELECT each element before editing it (before values are known only for elements " +
            "that were selected). Then they ask you to stop: this add-in has no recorder button or panel, so a recording " +
            "ends only with stop_recording. Changes made by your own tool calls are never recorded.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("name", "Short name for the recording, e.g. 'Fire rating on corridor doors'.")
            .String("goal", "What the user wants to achieve, in their words.")
            .Boolean("showPanel", "Accepted for compatibility; this add-in has no steps panel.", false, true)
            .Build();

        public override object Execute(CommandContext context)
        {
            Dictionary<string, object> recording;
            try
            {
                recording = StepRecorder.Start(context.UIApplication, context.Params.GetString("name"), context.Params.GetString("goal"));
            }
            catch (InvalidOperationException ex)
            {
                throw RecordingSupport.Error(ex.Message);
            }

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["id"] = recording["id"],
                ["name"] = recording["name"],
                ["message"] = "Recording. The user now does the task in Revit, selecting each element before editing it (a few examples is best), then asks you to call stop_recording. There is no panel or ribbon button for it."
            };
        }
    }

    public sealed class StopRecordingCommand : QueryCommandBase
    {
        public override string Name => "stop_recording";
        public override string Category => RecordingSupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Stops the recording, saves it when it has steps, and returns it with a summary of one line per step. Call " +
            "get_recording afterwards for the details. A recording with no steps is not kept.";

        public override object InputSchema { get; } = ToolSchema.Create().Build();

        public override object Execute(CommandContext context)
        {
            if (!StepRecorder.IsRecording) throw RecordingSupport.Error("Nothing is being recorded.");
            var recording = StepRecorder.Stop();
            recording["recording"] = false;
            return RecordingSupport.Success(recording);
        }
    }

    public sealed class GetRecordingCommand : QueryCommandBase
    {
        public override string Name => "get_recording";
        public override string Category => RecordingSupport.Category;

        public override string Description =>
            "Reads a recording of what the user did in Revit. Each step is one change they made: the command (transaction " +
            "name), what was added, what was changed (parameter old → new, type old → new, moves and length changes in " +
            "mm) and how many were deleted, with each element's category, family and type, level, room, host and grid " +
            "position (nearest grids and the offsets from them in mm, e.g. 'A/3 (+450, -120)'), the active view and how " +
            "many elements were selected. 'patterns' compares the repeated edits: which value was the same every time " +
            "and which varied. Call it whenever the user says they recorded, showed or demonstrated something ('I did " +
            "the first three, do the rest', 'do it like I did'). How to use it: (1) read 'summary', 'patterns' and " +
            "'goal'; (2) state the rule in a sentence or two: which elements, and what is done to them (constant values " +
            "as they are, varying values worked out per element, e.g. from the room, level or host); (3) count the " +
            "elements in the model that match, list a few and ASK the user to confirm, and ask about anything one example " +
            "cannot settle; (4) only then apply it, with a library command or execute_code, in one transaction, leaving " +
            "out the elements the user already did; (5) report what changed and offer to save it as a command " +
            "(draft_command_from_recording writes one for parameter and type edits). Read 'notCaptured' too. Steps " +
            "marked [Undo] took an earlier step back: treat that as a mistake the user corrected.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("id", "Recording id or name. Omit for the one being recorded now, else the most recent.")
            .String("detail", "'full' (default): every step with its elements and parameter changes. 'summary': one line per step.", false, "full")
            .Build();

        public override object Execute(CommandContext context)
        {
            var recording = RecordingSupport.Wanted(context);
            if (!recording.ContainsKey("recording")) recording["recording"] = false;

            if (string.Equals((context.Params.GetString("detail") ?? "full").Trim(), "summary", StringComparison.OrdinalIgnoreCase))
                recording["steps"] = StepRecorder.Steps(recording).Select(s => s.TryGetValue("text", out var text) ? text : null).ToList();
            return RecordingSupport.Success(recording);
        }
    }

    public sealed class ListRecordingsCommand : QueryCommandBase
    {
        public override string Name => "list_recordings";
        public override string Category => RecordingSupport.Category;

        public override string Description => "Lists the saved recordings, newest first, and says whether one is being recorded now.";

        public override object InputSchema { get; } = ToolSchema.Create().Build();

        public override object Execute(CommandContext context)
        {
            var rows = StepRecorder.All().Select(r => new Dictionary<string, object>
            {
                ["id"] = r.TryGetValue("id", out var id) ? id : null,
                ["name"] = r.TryGetValue("name", out var name) ? name : null,
                ["goal"] = r.TryGetValue("goal", out var goal) ? goal : null,
                ["document"] = r.TryGetValue("document", out var document) ? document : null,
                ["startedUtc"] = r.TryGetValue("startedUtc", out var started) ? started : null,
                ["steps"] = StepRecorder.Steps(r).Count
            }).ToList();

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["recordingNow"] = StepRecorder.IsRecording,
                ["count"] = rows.Count,
                ["recordings"] = rows,
                ["folder"] = StepRecorder.Folder
            };
        }
    }

    public sealed class DeleteRecordingCommand : QueryCommandBase
    {
        public override string Name => "delete_recording";
        public override string Category => RecordingSupport.Category;
        public override bool Destructive => true;

        public override string Description => "Deletes a saved recording, by id or name. Only when the user asks for it.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("id", "Recording id or name.", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var id = context.Params.RequireString("id").Trim();
            var recording = StepRecorder.Find(id);
            if (recording == null || !StepRecorder.Delete(recording)) throw RecordingSupport.Error($"No recording '{id}'.");
            return new Dictionary<string, object> { ["status"] = "success", ["id"] = recording["id"], ["message"] = "Deleted." };
        }
    }

    public sealed class DraftCommandFromRecordingCommand : QueryCommandBase
    {
        public override string Name => "draft_command_from_recording";
        public override string Category => RecordingSupport.Category;

        public override string Description =>
            "Turns the repeatable part of a recording, the parameter values and type changes the user applied to " +
            "elements of one category, into a DRAFT library command: C# for Revit 2022-2026 that uses the command helpers " +
            "(Collect, Set) and takes inputs (category, scope, one text input per parameter, newType) in place of element " +
            "ids. NOTHING IS SAVED. It returns the code, parametersJson in the shape save_revit_command takes, an intent, " +
            "whether the code compiled, and 'notIncluded': what the draft leaves out (added, moved and deleted elements, " +
            "values that varied from element to element), for you to work into the code. Show the user the rule and the " +
            "inputs, try it with scope 'Selection', and save it with save_revit_command when they agree.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("id", "Recording id or name. Omit for the one being recorded now, else the most recent.")
            .String("category", "Category to draft for, e.g. 'Doors' or 'OST_Doors', when several were edited. Default: the most edited.")
            .Build();

        public override object Execute(CommandContext context)
        {
            var recording = RecordingSupport.Wanted(context);
            var steps = StepRecorder.Steps(recording);
            var edits = StepRecorder.Edits(steps).ToList();
            if (edits.Count == 0)
                throw RecordingSupport.Error("This recording has no parameter or type edits to draft from. Its steps added, moved or deleted elements: read it with get_recording and write the code for those.");

            var wanted = (context.Params.GetString("category") ?? "").Trim();
            var groups = edits.GroupBy(e => e.Category).OrderByDescending(g => g.Count()).ToList();
            var group = wanted.Length == 0
                ? groups[0]
                : groups.FirstOrDefault(g => string.Equals(g.Key, wanted, StringComparison.OrdinalIgnoreCase) || g.Any(e => string.Equals(e.CategoryId, wanted, StringComparison.OrdinalIgnoreCase)))
                  ?? throw RecordingSupport.Error($"The recording has no edits of '{wanted}'. Edited: {string.Join(", ", groups.Select(g => g.Key))}.");

            var category = group.Key;
            var categoryId = group.Select(e => e.CategoryId).FirstOrDefault(c => !string.IsNullOrEmpty(c) && c != "INVALID") ?? category;
            var notIncluded = new List<string>();

            var parameters = new List<Dictionary<string, object>>
            {
                new Dictionary<string, object> { ["Name"] = "category", ["Label"] = "Category", ["Kind"] = "SelectCategory", ["Default"] = categoryId, ["Required"] = true },
                new Dictionary<string, object>
                {
                    ["Name"] = "scope", ["Label"] = "Elements", ["Kind"] = "Dropdown", ["Default"] = "Selection", ["Required"] = true,
                    ["Options"] = new[] { "Selection", "Active View", "Entire Project" }
                }
            };

            var code = new StringBuilder();
            code.AppendLine("// Drafted from the recording '" + recording["name"] + "'. An input left empty is skipped.");
            code.AppendLine("var elements = Collect(Param<string>(\"category\"), Param<string>(\"scope\"));");

            var swaps = group.Where(e => e.IsTypeSwap).Select(e => e.Value ?? "").Distinct().ToList();
            if (swaps.Count > 0)
            {
                parameters.Add(new Dictionary<string, object> { ["Name"] = "newType", ["Label"] = "New type (name)", ["Kind"] = "Text", ["Default"] = swaps.Count == 1 ? swaps[0] : "", ["Required"] = false });
                if (swaps.Count > 1) notIncluded.Add("The new type varied from element to element (" + string.Join(", ", swaps.Take(6)) + "): the draft takes one type name; work out the rule that picks it.");
                code.AppendLine("ElementId newTypeId = null;");
                code.AppendLine("var newType = Param<string>(\"newType\");");
                code.AppendLine("if (!string.IsNullOrWhiteSpace(newType))");
                code.AppendLine("{");
                code.AppendLine("    var type = new FilteredElementCollector(Doc).OfCategory(Bic(Param<string>(\"category\"))).WhereElementIsElementType().FirstOrDefault(t => t.Name == newType);");
                code.AppendLine("    if (type == null) throw new InvalidOperationException(\"No type named '\" + newType + \"' in that category.\");");
                code.AppendLine("    newTypeId = type.Id;");
                code.AppendLine("}");
            }

            var inputs = new List<KeyValuePair<string, string>>();
            var index = 0;
            foreach (var byParameter in group.Where(e => !e.IsTypeSwap).GroupBy(e => e.Parameter))
            {
                index++;
                var values = byParameter.Select(e => e.Value ?? "").Distinct().ToList();
                var key = "value" + index;
                inputs.Add(new KeyValuePair<string, string>(key, byParameter.Key));
                parameters.Add(new Dictionary<string, object>
                {
                    ["Name"] = key, ["Label"] = byParameter.Key + (byParameter.Any(e => e.OnType) ? " (type parameter)" : ""), ["Kind"] = "Text",
                    ["Default"] = values.Count == 1 ? values[0] : "", ["Required"] = false
                });
                if (values.Count > 1)
                    notIncluded.Add($"'{byParameter.Key}' was given different values ({string.Join(", ", values.Take(6).Select(v => "'" + v + "'"))}): the draft writes one value to all; work out the rule per element.");
                if (byParameter.Any(e => e.OnType))
                    notIncluded.Add($"'{byParameter.Key}' was edited on the type: the draft writes it through each element, which changes the type for every element that uses it.");
            }

            code.AppendLine("int changed = 0;");
            code.AppendLine("var unchanged = new List<ElementId>();");
            code.AppendLine("foreach (var e in elements)");
            code.AppendLine("{");
            code.AppendLine("    var any = false;");
            if (swaps.Count > 0)
            {
                code.AppendLine("    if (newTypeId != null && e.GetTypeId() != newTypeId && e.IsValidType(newTypeId))");
                code.AppendLine("    {");
                code.AppendLine("        e.ChangeTypeId(newTypeId);");
                code.AppendLine("        any = true;");
                code.AppendLine("    }");
            }
            foreach (var input in inputs)
                code.AppendLine("    if (!string.IsNullOrEmpty(Param<string>(\"" + input.Key + "\"))) any |= Set(e, " + Literal(input.Value) + ", Param<string>(\"" + input.Key + "\"));");
            code.AppendLine("    if (any) changed++;");
            code.AppendLine("    else unchanged.Add(e.Id);");
            code.AppendLine("}");
            code.Append("return new Dictionary<string, object> { { \"elements\", elements.Count }, { \"changed\", changed }, { \"unchanged\", unchanged } };");

            foreach (var other in groups.Where(g => g.Key != category))
                notIncluded.Add($"{other.Count()} edit(s) of {other.Key}: draft them with category '{other.Key}'.");
            int added = 0, deleted = 0, moved = 0;
            foreach (var step in steps)
            {
                added += Count(step, "addedCount");
                deleted += Count(step, "deletedCount");
                if (step.TryGetValue("changed", out var changed) && changed is List<object> list)
                    moved += list.OfType<Dictionary<string, object>>().Count(c => c.ContainsKey("movedMm") || c.ContainsKey("lengthMm"));
            }
            if (added > 0) notIncluded.Add($"{added} element(s) were added.");
            if (moved > 0) notIncluded.Add($"{moved} element(s) were moved or changed length.");
            if (deleted > 0) notIncluded.Add($"{deleted} element(s) were deleted.");

            var source = code.ToString();
            var compiled = true;
            string compileError = null;
            try
            {
                ScriptEngine.Compile(source);
            }
            catch (McpException ex)
            {
                compiled = false;
                compileError = Workflows.WorkflowRunner.ErrorText(ex);
            }

            var what = string.Join(", ", inputs.Select(i => "'" + i.Value + "'").Concat(swaps.Count > 0 ? new[] { "the type" } : new string[0]));
            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["saved"] = false,
                ["recording"] = recording["id"],
                ["category"] = category,
                ["name"] = "Set " + what + " on " + category,
                ["description"] = $"Writes {what} to the {category} of the chosen scope. Drafted from a recording.",
                ["intent"] = "Learned from recording: " + (recording.TryGetValue("goal", out var goal) && goal is string g ? g : "set " + what + " on " + category),
                ["code"] = source,
                ["parametersJson"] = JsonCompat.Serialize(parameters),
                ["compiled"] = compiled,
                ["compileError"] = compileError,
                ["notIncluded"] = notIncluded,
                ["next"] = "Nothing was saved. Show the user the rule and the inputs, run it on a selection, then save it with save_revit_command when they agree."
            };
        }

        private static int Count(Dictionary<string, object> step, string key) =>
            step.TryGetValue(key, out var value) && value != null ? Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture) : 0;

        private static string Literal(string text) => "\"" + (text ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}
