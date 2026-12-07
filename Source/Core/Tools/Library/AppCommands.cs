using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MCP.Core.Scripting;
using MCP.Core.Workflows;

namespace MCP.Core.Tools.Library
{
    // Apps: named sets of buttons, each bound to a library command or a workflow. In this add-in an
    // app is stored and listed only: it draws no ribbon tab. Every answer says so in its fields.

    internal static class AppSupport
    {
        public const string NoRibbon =
            "This add-in keeps apps as saved sets of commands and workflows; it does not add ribbon tabs or buttons to Revit.";

        public static readonly JsonStore Store = new JsonStore("Apps");

        /// <summary>The ribbon fields of the reference, filled with what is true here: nothing is placed.</summary>
        public static Dictionary<string, object> Ribbon(int buttons) => new Dictionary<string, object>
        {
            ["ribbonRefreshed"] = false,
            ["placedButtons"] = 0,
            ["slotsUsed"] = 0,
            ["slotCount"] = 0,
            ["notPlaced"] = new List<string>(),
            ["restartNeeded"] = false,
            ["restartReasons"] = new List<string>(),
            ["ribbonErrors"] = buttons > 0 ? new List<string> { NoRibbon } : new List<string>()
        };

        public static IEnumerable<JsonObject> Buttons(JsonObject app) =>
            (app["panels"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .SelectMany(p => (p["Buttons"] as JsonArray ?? new JsonArray()).OfType<JsonObject>());

        /// <summary>The apps that have a button for this command or workflow, by name.</summary>
        public static List<string> UsersOf(string key, string id, string name) =>
            Store.All().Where(app => Buttons(app).Any(b =>
            {
                var target = CommandLibrary.Text(b, key);
                return target != null && (string.Equals(target, id, StringComparison.OrdinalIgnoreCase) || string.Equals(target, name, StringComparison.OrdinalIgnoreCase));
            })).Select(app => CommandLibrary.Text(app, "name")).ToList();
    }

    public sealed class SaveRevitAppCommand : QueryCommandBase
    {
        public override string Name => "save_revit_app";
        public override string Category => LibrarySupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Saves an 'app': a named set of panels and buttons, each button bound to a library command or a saved " +
            "workflow that already exists (ids from list_saved_revit_commands and list_revit_workflows). NOTE: this " +
            "add-in stores and lists apps but does NOT draw a ribbon tab for them; the result says ribbonRefreshed false " +
            "and placedButtons 0, so do not tell the user that buttons appeared. The commands and workflows of an app are " +
            "run with run_revit_command and run_revit_workflow. When a button names an id that does not exist, nothing is " +
            "saved and the ids are returned. panelsJson is a JSON array, as a string, of panels: { \"Name\": text, " +
            "\"Buttons\": [ { \"Text\": caption, \"Tooltip\": optional, \"TargetKind\": \"command\" (default) or " +
            "\"workflow\", \"CommandId\": command id for a command button, \"WorkflowId\": workflow id for a workflow " +
            "button, \"IconPath\": optional } ] }. A button with only a WorkflowId is a workflow button. Pass 'id' to " +
            "overwrite a saved app.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("name", "App name.", required: true)
            .String("tabName", "Tab label kept with the app. Falls back to the name when empty.", required: true)
            .String("description", "Short description of what the app is for.", required: true)
            .String("panelsJson", "JSON array, as a string, of the panels and their buttons. See the tool description.", required: true)
            .String("id", "Id of a saved app to overwrite (from list_revit_apps). Empty to create a new one.", false, "")
            .Build();

        public override object Execute(CommandContext context)
        {
            var args = context.Params;
            var name = (args.GetString("name") ?? "").Trim();
            if (name.Length == 0) throw ScriptError.Create("invalid_app", "'name' is required.");
            var tabName = (args.GetString("tabName") ?? "").Trim();
            if (tabName.Length == 0) tabName = name;

            var given = LibrarySupport.JsonArgument(context, "panelsJson", "[]", JsonValueKind.Array);
            var panels = new JsonArray();
            var unknownCommands = new List<string>();
            var unknownWorkflows = new List<string>();
            int buttonCount = 0, workflowButtons = 0;

            foreach (var panel in given.EnumerateArray())
            {
                if (panel.ValueKind != JsonValueKind.Object) throw ScriptError.Create("invalid_app", "Every item of panelsJson must be a panel object { \"Name\", \"Buttons\" }.");
                var buttons = new JsonArray();
                if (panel.TryGetProperty("Buttons", out var list) && list.ValueKind == JsonValueKind.Array)
                    foreach (var button in list.EnumerateArray())
                    {
                        if (button.ValueKind != JsonValueKind.Object) throw ScriptError.Create("invalid_app", "Every button must be an object with \"Text\" and \"CommandId\" or \"WorkflowId\".");
                        var text = Text(button, "Text");
                        var commandId = Text(button, "CommandId");
                        var workflowId = Text(button, "WorkflowId");
                        var isWorkflow = string.Equals(Text(button, "TargetKind"), "workflow", StringComparison.OrdinalIgnoreCase) || (commandId == null && workflowId != null);
                        if (text == null) throw ScriptError.Create("invalid_app", "A button has no \"Text\".");

                        var row = new JsonObject { ["Text"] = text, ["Tooltip"] = Text(button, "Tooltip"), ["TargetKind"] = isWorkflow ? "workflow" : "command" };
                        if (isWorkflow)
                        {
                            if (workflowId == null) throw ScriptError.Create("invalid_app", $"The workflow button '{text}' has no \"WorkflowId\".");
                            if (!WorkflowLibrary.IsExample(workflowId) && WorkflowLibrary.Store.Find(workflowId) == null) unknownWorkflows.Add(workflowId);
                            row["WorkflowId"] = workflowId;
                            workflowButtons++;
                        }
                        else
                        {
                            if (commandId == null) throw ScriptError.Create("invalid_app", $"The button '{text}' has no \"CommandId\".");
                            if (LibrarySupport.FindBuiltIn(context, commandId) == null && CommandLibrary.Find(commandId) == null) unknownCommands.Add(commandId);
                            row["CommandId"] = commandId;
                        }
                        row["IconPath"] = Text(button, "IconPath");
                        buttons.Add(row);
                        buttonCount++;
                    }
                panels.Add(new JsonObject { ["Name"] = Text(panel, "Name") ?? "", ["Buttons"] = buttons });
            }

            if (unknownCommands.Count > 0)
                throw ScriptError.Create("unknown_command",
                    "These button CommandIds are not in the command library: " + string.Join(", ", unknownCommands) +
                    ". Save the commands first with save_revit_command, or check list_saved_revit_commands. Nothing was saved.");
            if (unknownWorkflows.Count > 0)
                throw ScriptError.Create("unknown_workflow",
                    "These button WorkflowIds are not saved workflows: " + string.Join(", ", unknownWorkflows) +
                    ". Save them first with save_revit_workflow, or check list_revit_workflows. Nothing was saved.");

            var id = (args.GetString("id") ?? "").Trim();
            var existing = CommandLibrary.IsId(id) ? AppSupport.Store.Find(id) : null;
            if (id.Length > 0 && existing == null) throw ScriptError.Create("not_found", "No saved app with that id. Leave 'id' empty to create a new one.");

            var now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            var newId = existing != null ? id : CommandLibrary.NewId();
            AppSupport.Store.Save(new JsonObject
            {
                ["id"] = newId, ["name"] = name, ["tabName"] = tabName, ["description"] = args.GetString("description") ?? "",
                ["panels"] = panels, ["createdUtc"] = CommandLibrary.Text(existing, "createdUtc") ?? now, ["updatedUtc"] = now
            });

            var result = new Dictionary<string, object>
            {
                ["ok"] = true, ["id"] = newId, ["tabName"] = tabName, ["buttonCount"] = buttonCount, ["workflowButtons"] = workflowButtons,
                ["folder"] = AppSupport.Store.Folder, ["notPlacedButtons"] = new List<string>(),
                ["message"] = "App saved. " + AppSupport.NoRibbon + " Run its commands with run_revit_command and its workflows with run_revit_workflow."
            };
            foreach (var pair in AppSupport.Ribbon(buttonCount)) result[pair.Key] = pair.Value;
            return result;
        }

        private static string Text(JsonElement item, string key) =>
            item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString().Trim().Length > 0 ? value.GetString().Trim() : null;
    }

    public sealed class ListRevitAppsCommand : QueryCommandBase
    {
        public override string Name => "list_revit_apps";
        public override string Category => LibrarySupport.Category;

        public override string Description =>
            "Lists the saved apps: id, name, tab label, description, number of buttons and the full layout of panels and " +
            "buttons (each button has TargetKind command or workflow, with CommandId or WorkflowId). Apps are stored only: " +
            "this add-in draws no ribbon tab for them, which the 'ribbon' part of the answer states. Use it before saving, " +
            "to avoid a second app of the same name, or to find the id of one to overwrite.";

        public override object InputSchema { get; } = ToolSchema.Create().Build();

        public override object Execute(CommandContext context)
        {
            var apps = AppSupport.Store.All().Select(app =>
            {
                var buttons = AppSupport.Buttons(app).ToList();
                return new Dictionary<string, object>
                {
                    ["id"] = CommandLibrary.Text(app, "id"),
                    ["name"] = CommandLibrary.Text(app, "name"),
                    ["tabName"] = CommandLibrary.Text(app, "tabName"),
                    ["description"] = CommandLibrary.Text(app, "description"),
                    ["buttonCount"] = buttons.Count,
                    ["panels"] = app["panels"] ?? new JsonArray(),
                    ["workflowButtons"] = buttons.Count(b => CommandLibrary.Text(b, "TargetKind") == "workflow"),
                    ["createdUtc"] = CommandLibrary.Text(app, "createdUtc")
                };
            }).ToList();

            return new Dictionary<string, object>
            {
                ["ok"] = true, ["count"] = apps.Count, ["apps"] = apps, ["slotCount"] = 0,
                ["ribbon"] = AppSupport.Ribbon(apps.Sum(a => (int)a["buttonCount"]))
            };
        }
    }

    public sealed class DeleteRevitAppCommand : QueryCommandBase
    {
        public override string Name => "delete_revit_app";
        public override string Category => LibrarySupport.Category;
        public override bool Destructive => true;

        public override string Description =>
            "Deletes a saved app by id (from list_revit_apps). Only the app goes: the commands and workflows its buttons " +
            "pointed to stay in the library. It is not kept in a recycle bin.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("id", "Id of the saved app to delete.", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var id = context.Params.RequireString("id").Trim();
            if (!AppSupport.Store.Delete(id)) throw ScriptError.Create("not_found", "No saved app with that id. Call list_revit_apps.");

            var result = new Dictionary<string, object> { ["ok"] = true, ["id"] = id, ["message"] = "Deleted. " + AppSupport.NoRibbon };
            foreach (var pair in AppSupport.Ribbon(0)) result[pair.Key] = pair.Value;
            return result;
        }
    }
}
