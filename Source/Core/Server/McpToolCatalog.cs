using System.Collections.Generic;
using System.Linq;

namespace MCP.Core.Server
{
    /// <summary>
    /// Turns the registered command handlers into MCP tool definitions (tools/list), and adds the
    /// connection tools that are answered without going to Revit's main thread.
    /// Every MCP client sees the same list.
    /// </summary>
    public static class McpToolCatalog
    {
        public const string GetJobResult = "get_job_result";
        public const string ListInstances = "list_revit_instances";
        public const string SelectInstance = "select_revit_instance";
        public const string GetRevitUi = "get_revit_ui";
        public const string RevitUiAction = "revit_ui_action";

        /// <summary>Commands that make no sense as LLM tools.</summary>
        private static readonly HashSet<string> Hidden = new HashSet<string> { "list_commands" };

        /// <summary>
        /// Tools served by the transport itself. They must work while Revit is busy, which is exactly
        /// when a client needs them, so they never enter the request queue.
        /// </summary>
        private static readonly List<Dictionary<string, object>> ConnectionTools = new List<Dictionary<string, object>>
        {
            Tool(GetJobResult,
                "Reads the outcome of a call that answered status 'running' with a jobId because Revit was still " +
                "working on it. Answers status 'running' again until Revit finishes. Poll this; do not send the " +
                "original call a second time.",
                ToolSchema.Create().String("jobId", "The jobId that came back with status 'running'.", required: true).Build(),
                readOnly: true, destructive: false),

            Tool(ListInstances,
                "Lists the Revit sessions on this computer that have the MCP connection started: process id, Revit " +
                "version, port, active document and view, open documents, and whether the session is busy (a dialog " +
                "is open or a command is running). Calls go to the selected session. With several sessions and none " +
                "selected, call select_revit_instance first.",
                ToolSchema.Create().Build(),
                readOnly: true, destructive: false),

            Tool(SelectInstance,
                "Chooses the Revit session that the following calls go to, by process id from list_revit_instances. " +
                "Only needed when more than one Revit session has the MCP connection started.",
                ToolSchema.Create().Integer("pid", "Process id (pid) from list_revit_instances.", required: true).Build(),
                readOnly: false, destructive: false),

            Tool(GetRevitUi,
                "Looks at Revit's own windows and dialogs; works while Revit is busy or blocked by a dialog. Use it when a " +
                "call says Revit is busy, when a posted command opened a dialog, or when the user asks about a message on " +
                "screen. Actions: 'windows' (default) lists Revit's open windows and dialogs and says whether a dialog " +
                "blocks Revit. 'inspect' gives what a dialog says ('text') and its buttons, fields and checkboxes, each " +
                "with a ref (e3) for revit_ui_action; with no handle or windowTitle it reads the dialog on top, else the " +
                "main window. 'find' searches Revit's windows for controls by name, e.g. a ribbon button or tab; it takes " +
                "up to 10 s, and a ribbon panel's buttons are found only while its tab is shown. 'screenshot' returns an " +
                "image of the dialog on top (dialog=false: the whole Revit window). Each inspect or find replaces the " +
                "earlier refs. Only this Revit session's windows are seen.",
                ToolSchema.Create()
                    .String("action", "'windows' (default), 'inspect', 'find' or 'screenshot'.", false, "windows")
                    .Integer("handle", "Window handle from 'windows'. Omit for the dialog on top.")
                    .String("windowTitle", "Pick the window by part of its title instead of handle.")
                    .String("name", "find: text on the control (part of it, any case).")
                    .String("automationId", "find: exact automation id.")
                    .String("controlType", "find: control type, e.g. Button, TabItem, Edit, CheckBox, ComboBox, ListItem, MenuItem.")
                    .Boolean("includeAll", "inspect: also list controls that are not interactive or are hidden. Default false.", false, false)
                    .Integer("max", "inspect: most elements (default 150); find: most results (default 20).")
                    .Boolean("dialog", "screenshot: true (default) = the dialog on top, false = the whole Revit window.", false, true)
                    .Build(),
                readOnly: false, destructive: false),

            Tool(RevitUiAction,
                "Operates Revit's windows as the user would: press a dialog button, tick a checkbox, type in a field, press " +
                "keys. Works while a dialog blocks Revit. Get refs from get_revit_ui inspect or find first. SAFETY: this " +
                "goes around 'Preview AI changes' and Undo grouping. Before pressing anything that deletes, discards, " +
                "overwrites, saves, synchronizes, closes or reloads, tell the user what the dialog says and ask. Harmless " +
                "answers (OK on a message that only informs, Cancel) can be pressed directly. Actions: 'click' with ref, " +
                "or with name (and handle or windowTitle), for a button, checkbox, radio button, tab or list item; " +
                "mouse=true clicks its place on screen for controls that ignore automation. 'set_text' with ref or name, " +
                "and text, for an edit field. 'key' with keys such as 'Escape' (leaves an edit mode or cancels a command; " +
                "repeat=2 to be sure), 'Enter', 'Ctrl+Z', or a Revit keyboard shortcut such as 'WA'; keys go to the dialog " +
                "on top, else Revit's main window, which is brought to the front. Afterwards call get_revit_ui windows to " +
                "see what happened.",
                ToolSchema.Create()
                    .String("action", "'click', 'set_text' or 'key'.", required: true)
                    .String("ref", "Element ref from the latest get_revit_ui inspect or find, e.g. 'e4'.")
                    .String("name", "Instead of ref: the control's text, e.g. 'OK', 'Cancel'.")
                    .String("automationId", "Instead of ref: exact automation id.")
                    .Integer("handle", "Window handle from get_revit_ui windows. Omit for the dialog on top.")
                    .String("windowTitle", "Part of the window title, instead of handle.")
                    .String("text", "set_text: the text to enter.")
                    .String("keys", "key: the keys, e.g. 'Escape', 'Enter', 'Ctrl+S', 'WA'.")
                    .Integer("repeat", "key: how many times, 1-10. Default 1.", false, 1)
                    .Boolean("mouse", "click: click the place on screen with the mouse instead of by automation.", false, false)
                    .Boolean("double", "click with mouse: double-click.", false, false)
                    .Build(),
                readOnly: false, destructive: false)
        };

        public static List<Dictionary<string, object>> Build(CommandRegistry registry) =>
            registry.All
                .Where(h => !Hidden.Contains(h.Name) && !CommandRegistry.IsLegacy(h))
                .Select(h => Tool(h.Name, Describe(h), h.InputSchema ?? ToolSchema.Open,
                    (h as CommandBase)?.ReadOnly ?? (h.TransactionMode == TransactionMode.None && !h.Destructive), h.Destructive))
                .Concat(ConnectionTools)
                .ToList();

        public static bool IsConnectionTool(string name) =>
            name == GetJobResult || name == ListInstances || name == SelectInstance || name == GetRevitUi || name == RevitUiAction;

        public static bool IsTool(CommandRegistry registry, string name) =>
            !Hidden.Contains(name ?? string.Empty) && registry.TryGet(name, out var handler) && !CommandRegistry.IsLegacy(handler);

        private static Dictionary<string, object> Tool(string name, string description, object schema, bool readOnly, bool destructive)
        {
            var tool = new Dictionary<string, object>
            {
                ["name"] = name,
                ["description"] = description,
                ["inputSchema"] = schema
            };

            // Only the hints that say something: absent means "may change the model, not destructive".
            var annotations = new Dictionary<string, object>();
            if (readOnly) annotations["readOnlyHint"] = true;
            if (destructive) annotations["destructiveHint"] = true;
            if (annotations.Count > 0) tool["annotations"] = annotations;
            return tool;
        }

        private static string Describe(ICommandHandler h)
        {
            var text = h.Description;
            // Handlers that publish a real schema describe themselves fully; the older open-schema ones
            // still need their example to be usable.
            if (ReferenceEquals(h.InputSchema, ToolSchema.Open) &&
                !string.IsNullOrWhiteSpace(h.ExampleParams) && h.ExampleParams != "{}")
                text += " Example arguments: " + h.ExampleParams;
            return text;
        }
    }
}
