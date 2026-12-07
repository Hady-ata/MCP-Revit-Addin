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
    // Workflows: chains of built-in nodes and library commands, saved as files and run as one Undo step.
    // Shapes follow docs/reference; the wording is this add-in's own.

    internal static class WorkflowSupport
    {
        public static readonly string[] HowTo =
        {
            "A workflow is a list of nodes. Save it with save_revit_workflow(name, nodesJson) and run it with run_revit_workflow. This add-in has no workflow window: workflows are made, listed and run through these tools.",
            "A node is { \"id\":\"n1\", \"builtin\":\"<node key>\" } or { \"id\":\"n2\", \"command\":\"<library command id or exact name>\" }, with \"inputs\" and an optional \"title\".",
            "An input is bound in one of three ways: a plain value is fixed; {\"from\":\"n1\",\"output\":\"elements\"} takes the output of an earlier node; {\"ask\":true} is given when the workflow runs, in inputsJson of run_revit_workflow.",
            "Nodes run in list order, except that a wired node always runs after the nodes it takes from. The whole run is one Undo step, unless a node exports, saves or runs its own transactions (a noTransaction command): then each step is its own Undo step and a failure keeps the steps before it.",
            "A library command gives the output 'result': whatever it returns. When it returns a dictionary, its top-level keys can be wired too, once they are named in the node's \"outputs\" list.",
            "Reach for the built-in nodes and the built-in commands (ids starting with 'builtin.') first. For logic none of them covers, save a command with save_revit_command, or put a few lines in a 'code.block' node.",
            "When save_revit_workflow fails, read 'problems': each one names its node and what would be valid.",
            "Branching, repeating, error handling, sub-workflows, named outputs and code blocks with more than three inputs are described in 'controlFlow' and 'nodeOptions'."
        };

        public static readonly string[] ControlFlow =
        {
            "How a run goes: every step runs once, in dependency order, inside one TransactionGroup (one Undo). The flow nodes only decide which steps run; nothing in the graph loops back.",
            "If (flow.if): inputs 'condition' and optionally 'value'. When the condition is true the output 'then' carries the value (or the condition itself) and 'else' is not produced; when false it is the other way round. A step wired from an output that was not produced is skipped, with the reason reported, and so is everything after it. Build conditions with logic.compare or list.count. False is: false, 0, \"\", \"false\", \"no\", an empty list, nothing.",
            "Run gate: any node may carry \"when\": {\"from\":\"n2\",\"output\":\"then\"}. It then runs only when that output was produced. Use it for steps that take no data from the branch.",
            "Merge Branches (flow.merge): passes on 'a' when it was produced, else 'b'. It is the one node that still runs when one of its inputs comes from the branch not taken.",
            "For Each (flow.foreach): 'items' is a list (wire it); 'step' is a built-in node key or a library command id / name, as a fixed value; 'itemInput' names the input of that step which receives each item (default: its first element-list input, else its first input; required for a built-in command); 'args' holds its other inputs as a JSON object or JSON text. Outputs: 'results', one per item in order, and 'errors'.",
            "Continue on error: \"continueOnError\": true on a node. When it fails only its own change is rolled back, the error is recorded, steps wired from it are skipped and the run goes on; the run still reports ok, with failedSteps counted. Without it, a failure rolls the whole run back. On a For Each it applies to each item.",
            "Run Workflow (flow.workflow): 'workflow' is the id or exact name of another workflow, as a fixed value; 'inputs' is { \"<its node id>\": { \"<input>\": value } } for its ask-at-run inputs. Outputs: 'result' (the first output of its last step that ran) and 'outputs' ({nodeId: {output: value}}). A workflow that would end up running itself is refused. With run_revit_workflow the same values can be given in inputsJson under \"<runWorkflowNodeId>/<childNodeId>\".",
            "Library-command nodes: 'result' is the whole return value. To wire a top-level key of a returned dictionary, name it in the node's \"outputs\": [\"count\",\"ids\"]. Wiring a key that is not named is refused when saving; a named key the command did not return fails that step.",
            "code.block: the inputs are a, b and c unless the node sets \"inputNames\": [\"walls\",\"level\",\"prefix\"], any number of them, read in the code with Param<T>(\"walls\") or Ids(\"walls\").",
            "Undo: one step for the run, unless a step, the step of a For Each or a step of a sub-workflow exports or saves; then each step is its own Undo step."
        };

        public static readonly Dictionary<string, object> NodeOptions = new Dictionary<string, object>
        {
            ["continueOnError"] = "true: when this step fails, roll back its change alone, record the error, skip the steps wired from it and go on.",
            ["when"] = "{\"from\":\"n2\",\"output\":\"then\"}: run this step only when that output was produced (the branches of an If).",
            ["inputNames"] = "code.block only: the names of its inputs, any number, e.g. [\"walls\",\"prefix\",\"start\"]. Default a, b, c.",
            ["outputs"] = "Library-command nodes only: top-level keys of the dictionary the command returns, to wire them as outputs of their own. \"result\" is always the whole value."
        };

        /// <summary>The library commands as nodes: key = command id, with their inputs.</summary>
        public static List<Dictionary<string, object>> CommandNodes(CommandContext context, bool compact)
        {
            var rows = new List<Dictionary<string, object>>();

            foreach (var handler in LibrarySupport.BuiltIns(context).OrderBy(h => LibrarySupport.BuiltInId(h), StringComparer.Ordinal))
            {
                var group = "Built-in · " + handler.Category;
                rows.Add(compact
                    ? new Dictionary<string, object>
                    {
                        ["key"] = LibrarySupport.BuiltInId(handler), ["title"] = handler.Name,
                        ["inputs"] = "its JSON arguments: see exampleInputs of get_revit_command", ["outputs"] = "result", ["group"] = group
                    }
                    : new Dictionary<string, object>
                    {
                        ["key"] = LibrarySupport.BuiltInId(handler), ["title"] = handler.Name, ["category"] = group, ["description"] = handler.Description,
                        ["inputs"] = new List<object>(), ["exampleInputs"] = handler.ExampleParams, ["outputs"] = new[] { "result" }
                    });
            }

            foreach (var entry in CommandLibrary.All())
            {
                var inputs = (entry["parameters"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(p => new NodeInput
                {
                    Name = CommandLibrary.Text(p, "Name"),
                    Label = CommandLibrary.Text(p, "Label") ?? CommandLibrary.Text(p, "Name"),
                    Kind = CommandLibrary.Text(p, "Kind") ?? "Text",
                    Default = p["Default"] == null ? null : LibrarySupport.Plain(Compat.JsonCompat.Parse(p["Default"].ToJsonString())),
                    Required = CommandLibrary.Flag(p, "Required"),
                    Options = (p["Options"] as JsonArray)?.Select(o => o?.ToString()).ToArray()
                }).Where(i => !string.IsNullOrEmpty(i.Name)).ToList();

                var group = CommandLibrary.Text(entry, "group");
                rows.Add(compact
                    ? new Dictionary<string, object>
                    {
                        ["key"] = CommandLibrary.Text(entry, "id"), ["title"] = CommandLibrary.Text(entry, "name"),
                        ["inputs"] = string.Join(", ", inputs.Select(i => i.Short())), ["outputs"] = "result", ["group"] = group
                    }
                    : new Dictionary<string, object>
                    {
                        ["key"] = CommandLibrary.Text(entry, "id"), ["title"] = CommandLibrary.Text(entry, "name"), ["category"] = group,
                        ["description"] = CommandLibrary.Text(entry, "description"),
                        ["inputs"] = inputs.Select(i => i.Describe()).ToList(), ["outputs"] = new[] { "result" }
                    });
            }
            return rows;
        }

        /// <summary>The workflows that have a node running this command, by name.</summary>
        public static List<string> UsersOfCommand(CommandContext context, string id, string name) =>
            WorkflowLibrary.All(context).Where(w => !w.BuiltIn && w.Nodes.Any(n => Uses(n, id, name))).Select(w => w.Name).ToList();

        private static bool Uses(WfNode node, string id, string name)
        {
            bool Same(string text) => text != null && (string.Equals(text.Trim(), id, StringComparison.OrdinalIgnoreCase) || string.Equals(text.Trim(), name, StringComparison.OrdinalIgnoreCase));
            if (Same(node.Command)) return true;
            return node.Builtin == "flow.foreach" && node.Inputs.TryGetValue("step", out var step) && Same(step.Value as string);
        }
    }

    public sealed class GetWorkflowGuideCommand : QueryCommandBase
    {
        public override string Name => "get_workflow_guide";
        public override string Category => LibrarySupport.Category;

        public override string Description =>
            "Read this first when a job takes several steps: it returns how a workflow is written, the short catalog of " +
            "built-in nodes, every library command that can be a node, the rules for If, Merge, For Each, sub-workflows, " +
            "continueOnError, named outputs and code-block inputs, and example workflows in the exact nodesJson form " +
            "that save_revit_workflow takes. Copy an example and adapt it.";

        public override object InputSchema { get; } = ToolSchema.Create().Build();

        public override object Execute(CommandContext context) => new Dictionary<string, object>
        {
            ["ok"] = true,
            ["howTo"] = WorkflowSupport.HowTo,
            ["nodes"] = WorkflowNodes.All.Select(n => n.Short()).ToList(),
            ["libraryCommands"] = WorkflowSupport.CommandNodes(context, true),
            ["examples"] = WorkflowLibrary.ExampleRows().ToList(),
            ["controlFlow"] = WorkflowSupport.ControlFlow,
            ["nodeOptions"] = WorkflowSupport.NodeOptions
        };
    }

    public sealed class ListWorkflowNodesCommand : QueryCommandBase
    {
        public override string Name => "list_workflow_nodes";
        public override string Category => LibrarySupport.Category;

        public override string Description =>
            "Lists everything a workflow node can be: the built-in nodes with their key, inputs (kind, default, options) " +
            "and outputs, including the flow nodes flow.if, flow.merge, flow.foreach and flow.workflow; the library " +
            "commands (key = command id); the options a node can carry (continueOnError, when, inputNames, outputs); and " +
            "the control-flow rules. Call it before save_revit_workflow, so that keys, input names and output names are real.";

        public override object InputSchema { get; } = ToolSchema.Create().Build();

        public override object Execute(CommandContext context) => new Dictionary<string, object>
        {
            ["ok"] = true,
            ["builtins"] = WorkflowNodes.All.Select(n => n.Describe()).ToList(),
            ["nodeOptions"] = WorkflowSupport.NodeOptions,
            ["controlFlow"] = WorkflowSupport.ControlFlow,
            ["savedCommands"] = WorkflowSupport.CommandNodes(context, false)
        };
    }

    public sealed class SaveRevitWorkflowCommand : QueryCommandBase
    {
        public override string Name => "save_revit_workflow";
        public override string Category => LibrarySupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Saves a workflow in the local library, or overwrites one when 'id' is given. A workflow is a chain of steps " +
            "that runs as one Revit Undo step (each step its own Undo step when one of them exports or saves). A step is a " +
            "built-in node or a library command, and an input of a step can take the output of an earlier step; values " +
            "travel as they are: element ids, lists, numbers, text. Work in this order: call list_workflow_nodes; for " +
            "logic no node covers save a command first with save_revit_command, or use a code.block node; then call this. " +
            "nodesJson is a JSON array, as a string. Each item: { \"id\": \"n1\", \"builtin\": \"collect.category\" OR " +
            "\"command\": \"<command id or exact name>\", \"title\": optional caption, \"inputs\": { name: binding }, " +
            "optional \"continueOnError\": true, \"when\": {\"from\",\"output\"}, \"inputNames\": [...] (code.block), " +
            "\"outputs\": [...] (command nodes) }. A binding is a plain value (fixed), {\"from\":\"n1\",\"output\":" +
            "\"elements\"} (wired; 'output' may be left out for the first output) or {\"ask\":true} (given at run time). " +
            "Example: [{\"id\":\"n1\",\"builtin\":\"collect.category\",\"inputs\":{\"category\":\"OST_Doors\"}}," +
            "{\"id\":\"n2\",\"builtin\":\"param.set\",\"inputs\":{\"elements\":{\"from\":\"n1\"},\"parameter\":\"Comments\"," +
            "\"value\":{\"ask\":true}}}]. The workflow is checked before it is written: when anything is wrong nothing is " +
            "saved and 'problems' lists each fault with its node. Always give 'intent'.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("name", "Workflow name, e.g. 'Mark doors on level'.", required: true)
            .String("nodesJson", "JSON array, as a string, of the nodes. See the tool description.", required: true)
            .String("description", "Short description of what it does.", false, "")
            .String("group", "Optional group label.", false, "")
            .String("id", "Id of a saved workflow to overwrite (from list_revit_workflows). Empty to create a new one.", false, "")
            .String("intent", "One sentence, in the user's terms, of what they asked for.", false, "")
            .String("tags", "Optional search words, space separated.", false, "")
            .Build();

        public override object Execute(CommandContext context)
        {
            var args = context.Params;
            var name = (args.GetString("name") ?? "").Trim();
            if (name.Length == 0) throw ScriptError.Create("invalid_workflow", "'name' is required.");
            var nodes = LibrarySupport.JsonArgument(context, "nodesJson", "[]", JsonValueKind.Array);

            var id = (args.GetString("id") ?? "").Trim();
            var existing = CommandLibrary.IsId(id) ? WorkflowLibrary.Store.Find(id) : null;
            if (id.Length > 0 && existing == null && !WorkflowLibrary.IsExample(id))
                throw ScriptError.Create("not_found", "No saved workflow with that id. Leave 'id' empty to create a new one.");

            var sameName = WorkflowLibrary.Store.Find(name);
            if (sameName != null && CommandLibrary.Text(sameName, "id") != (existing == null ? null : id))
                throw ScriptError.Create("name_taken", $"A workflow named '{name}' already exists. Pass its id to overwrite it, or choose another name.",
                    new Dictionary<string, object> { ["id"] = CommandLibrary.Text(sameName, "id") });

            var newId = existing != null ? id : CommandLibrary.NewId(); // an example's id saves a copy
            var problems = new List<string>();
            var workflow = WorkflowLibrary.Build(context, newId, name, args.GetString("description") ?? "", args.GetString("group") ?? "", nodes.GetRawText(), false, problems);
            if (problems.Count > 0) throw WorkflowLibrary.Invalid(problems);

            var now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            WorkflowLibrary.Store.Save(new JsonObject
            {
                ["id"] = newId,
                ["name"] = name,
                ["description"] = workflow.Description,
                ["group"] = workflow.Group,
                ["intent"] = args.GetString("intent") ?? "",
                ["tags"] = args.GetString("tags") ?? "",
                ["nodes"] = JsonNode.Parse(nodes.GetRawText()),
                ["createdUtc"] = CommandLibrary.Text(existing, "createdUtc") ?? now,
                ["updatedUtc"] = now
            });

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["id"] = newId,
                ["name"] = name,
                ["executionOrder"] = workflow.Order,
                ["note"] = "Saved. Run it with run_revit_workflow; this add-in has no workflow window in Revit."
            };
        }
    }

    public sealed class ListRevitWorkflowsCommand : QueryCommandBase
    {
        public override string Name => "list_revit_workflows";
        public override string Category => LibrarySupport.Category;

        public override string Description =>
            "Lists the workflows: the examples that ship with the add-in (ids 'builtin.wf.*') and the saved ones, each " +
            "with id, name, description, group, its nodes with how every input is bound, and whether a run is one Undo step.";

        public override object InputSchema { get; } = ToolSchema.Create().Build();

        public override object Execute(CommandContext context)
        {
            var rows = WorkflowLibrary.All(context).Select(w => new Dictionary<string, object>
            {
                ["id"] = w.Id,
                ["name"] = w.Name,
                ["description"] = w.Description,
                ["group"] = w.Group,
                ["nodes"] = w.Nodes.Select(n => n.Describe()).ToList(),
                ["singleUndo"] = WorkflowLibrary.SingleUndo(context, w)
            }).ToList();
            return new Dictionary<string, object> { ["ok"] = true, ["count"] = rows.Count, ["workflows"] = rows };
        }
    }

    public sealed class RunRevitWorkflowCommand : QueryCommandBase
    {
        public override string Name => "run_revit_workflow";
        public override string Category => LibrarySupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Runs a workflow in the open model, after the user approves it in Revit. All its steps are one Undo step, and " +
            "when a step fails everything is rolled back. Two exceptions: a step marked continueOnError is rolled back " +
            "alone and the run goes on, and a workflow with a step that exports or saves is not one Undo step ('singleUndo' " +
            "in the result says which). Steps that did not run, such as the branch of an If that was not taken, are " +
            "reported with 'skipReason'. Inputs bound as ask-at-run must be given in inputsJson as { \"<nodeId>\": " +
            "{ \"<input>\": value } }; for a step inside a Run Workflow node the key is \"<thatNodeId>/<childNodeId>\". " +
            "Element inputs take id numbers, a list of them for several. The result has every step's outputs.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("id", "Workflow id or exact name.", required: true)
            .String("inputsJson", "JSON object with the values of the ask-at-run inputs, keyed by node id, then input name.", false, "")
            .Build();

        public override object Execute(CommandContext context)
        {
            var workflow = WorkflowLibrary.Load(context, context.Params.RequireString("id"));
            var given = LibrarySupport.JsonArgument(context, "inputsJson", "{}", JsonValueKind.Object);
            var saved = workflow.BuiltIn ? null : WorkflowLibrary.Store.Find(workflow.Id);
            try
            {
                var result = WorkflowRunner.Run(context, workflow, (Dictionary<string, object>)LibrarySupport.Plain(given));
                // A workflow from the shared library counts its runs there; a run with a failed step did not work.
                var failed = result is IDictionary<string, object> answer && answer.TryGetValue("ok", out var ok) && ok is bool flag && !flag;
                SharedLibrary.CountRun(saved, !failed);
                return result;
            }
            catch (Exception)
            {
                SharedLibrary.CountRun(saved, false);
                throw;
            }
        }
    }

    public sealed class DeleteRevitWorkflowCommand : QueryCommandBase
    {
        public override string Name => "delete_revit_workflow";
        public override string Category => LibrarySupport.Category;
        public override bool Destructive => true;

        public override string Description =>
            "Deletes a saved workflow by id (from list_revit_workflows). It is not kept in a recycle bin. The examples that " +
            "ship with the add-in cannot be deleted.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("id", "Workflow id.", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var id = context.Params.RequireString("id").Trim();
            if (WorkflowLibrary.IsExample(id)) throw ScriptError.Create("builtin", "The example workflows are part of the add-in and cannot be deleted.");
            if (!WorkflowLibrary.Store.Delete(id)) throw ScriptError.Create("not_found", "No saved workflow with that id. Call list_revit_workflows.");
            return new Dictionary<string, object> { ["ok"] = true, ["deleted"] = id };
        }
    }
}
