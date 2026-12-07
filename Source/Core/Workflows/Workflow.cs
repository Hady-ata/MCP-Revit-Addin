using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MCP.Core.Compat;
using MCP.Core.Scripting;
using MCP.Core.Tools.Library;

namespace MCP.Core.Workflows
{
    /// <summary>Where an input of a node gets its value: fixed, wired from an earlier node, or asked at run time.</summary>
    public sealed class WfBinding
    {
        public const string Fixed = "Value", Link = "Link", Ask = "Ask";

        public string Mode = Fixed;
        public object Value;
        public string FromNode, FromOutput;

        public Dictionary<string, object> Describe() => new Dictionary<string, object>
        {
            ["Mode"] = Mode, ["Value"] = Value, ["FromNode"] = FromNode, ["FromOutput"] = FromOutput, ["Display"] = null
        };
    }

    public sealed class WfNode
    {
        public string Id, Builtin, Command, Title;
        public Dictionary<string, WfBinding> Inputs = new Dictionary<string, WfBinding>(StringComparer.OrdinalIgnoreCase);
        public bool? ContinueOnError;
        public WfBinding When;
        public List<string> InputNames, Outputs;

        public Dictionary<string, object> Describe() => new Dictionary<string, object>
        {
            ["id"] = Id, ["builtin"] = Builtin, ["command"] = Command, ["title"] = Title,
            ["inputs"] = Inputs.ToDictionary(p => p.Key, p => (object)p.Value.Describe()),
            ["continueOnError"] = ContinueOnError,
            ["when"] = When == null ? null : new Dictionary<string, object> { ["from"] = When.FromNode, ["output"] = When.FromOutput },
            ["inputNames"] = InputNames, ["outputs"] = Outputs
        };
    }

    public sealed class Workflow
    {
        public string Id, Name, Description, Group, NodesJson;
        public bool BuiltIn;
        public List<WfNode> Nodes = new List<WfNode>();

        /// <summary>Node ids in the order they run.</summary>
        public List<string> Order = new List<string>();

        public WfNode Node(string id) => Nodes.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What a node, or the step of a For Each, runs: a built-in node, a compiled command or a saved one.</summary>
    public sealed class StepTarget
    {
        public NodeDef Def;
        public ICommandHandler Handler;
        public JsonObject Saved;

        public string Title => Def?.Title ?? Handler?.Name ?? CommandLibrary.Text(Saved, "name");

        /// <summary>True when it must run outside a workflow's single Undo: code that exports, saves or runs its own transactions.</summary>
        public bool OwnTransactions =>
            Handler != null ? Handler.TransactionMode == TransactionMode.Manual : Saved != null && CommandLibrary.Flag(Saved, "noTransaction");

        /// <summary>The input names it knows, or null when any name is taken (compiled commands).</summary>
        public List<string> InputNames(WfNode node)
        {
            if (Def != null)
                return Def.Key == "code.block"
                    ? new[] { "code" }.Concat(node?.InputNames ?? new List<string> { "a", "b", "c" }).ToList()
                    : Def.Inputs.Select(i => i.Name).ToList();
            if (Saved != null && Saved["parameters"] is JsonArray parameters)
                return parameters.OfType<JsonObject>().Select(p => CommandLibrary.Text(p, "Name")).Where(n => !string.IsNullOrEmpty(n)).ToList();
            return null;
        }

        public List<string> OutputNames(WfNode node) =>
            Def != null ? Def.Outputs.ToList() : new[] { "result" }.Concat(node?.Outputs ?? new List<string>()).ToList();
    }

    /// <summary>The saved workflows, the examples that ship with the add-in, and the rules a workflow must meet.</summary>
    public static class WorkflowLibrary
    {
        public const string Hint = "Call list_workflow_nodes for valid builtin keys, input names and outputs.";
        public static readonly JsonStore Store = new JsonStore("Workflows");

        private sealed class Example
        {
            public string Id, Name, Description, Group, NodesJson;
        }

        private static readonly Example[] Examples =
        {
            new Example
            {
                Id = "builtin.wf.gen.write-parameter", Group = "GEN", Name = "GEN · Write a Parameter to a Category",
                Description = "Example of wiring and ask-at-run inputs: collects every element of a category, writes one value to a parameter and reports how many were written.",
                NodesJson = "[{\"id\":\"n1\",\"builtin\":\"collect.category\",\"inputs\":{\"category\":{\"ask\":true}}}," +
                            "{\"id\":\"n2\",\"builtin\":\"param.set\",\"inputs\":{\"elements\":{\"from\":\"n1\",\"output\":\"elements\"},\"parameter\":\"Comments\",\"value\":{\"ask\":true}}}," +
                            "{\"id\":\"n3\",\"builtin\":\"list.count\",\"inputs\":{\"items\":{\"from\":\"n2\",\"output\":\"elements\"}}}," +
                            "{\"id\":\"n4\",\"builtin\":\"out.watch\",\"title\":\"Elements written\",\"inputs\":{\"value\":{\"from\":\"n3\",\"output\":\"count\"}}}]"
            },
            new Example
            {
                Id = "builtin.wf.qa.colour-unmarked-doors", Group = "QA", Name = "QA · Colour Doors without a Mark",
                Description = "Example of If and Merge: finds the doors of the active view whose Mark is empty; when there are any it colours them, else it only reports. Either way the count comes out.",
                NodesJson = "[{\"id\":\"n1\",\"builtin\":\"collect.category\",\"inputs\":{\"category\":\"OST_Doors\",\"activeViewOnly\":true}}," +
                            "{\"id\":\"n2\",\"builtin\":\"filter.byParam\",\"inputs\":{\"elements\":{\"from\":\"n1\",\"output\":\"elements\"},\"parameter\":\"Mark\",\"operator\":\"is empty\"}}," +
                            "{\"id\":\"n3\",\"builtin\":\"list.count\",\"inputs\":{\"items\":{\"from\":\"n2\",\"output\":\"in\"}}}," +
                            "{\"id\":\"n4\",\"builtin\":\"logic.compare\",\"inputs\":{\"a\":{\"from\":\"n3\",\"output\":\"count\"},\"op\":\">\",\"b\":\"0\"}}," +
                            "{\"id\":\"n5\",\"builtin\":\"flow.if\",\"inputs\":{\"condition\":{\"from\":\"n4\",\"output\":\"result\"},\"value\":{\"from\":\"n2\",\"output\":\"in\"}}}," +
                            "{\"id\":\"n6\",\"builtin\":\"view.color\",\"inputs\":{\"elements\":{\"from\":\"n5\",\"output\":\"then\"},\"color\":\"#E11D48\"}}," +
                            "{\"id\":\"n7\",\"builtin\":\"text.format\",\"when\":{\"from\":\"n5\",\"output\":\"else\"},\"inputs\":{\"pattern\":\"Every door in this view has a Mark.\"}}," +
                            "{\"id\":\"n8\",\"builtin\":\"flow.merge\",\"inputs\":{\"a\":{\"from\":\"n6\",\"output\":\"elements\"},\"b\":{\"from\":\"n7\",\"output\":\"text\"}}}," +
                            "{\"id\":\"n9\",\"builtin\":\"out.watch\",\"title\":\"Doors without a Mark\",\"inputs\":{\"value\":{\"from\":\"n8\",\"output\":\"value\"}}}]"
            },
            new Example
            {
                Id = "builtin.wf.gen.walls-per-level", Group = "GEN", Name = "GEN · Walls per Level",
                Description = "Example of For Each: runs 'Elements on Level' once for every level and reports the walls of each, beside the level names.",
                NodesJson = "[{\"id\":\"n1\",\"builtin\":\"collect.levels\",\"inputs\":{}}," +
                            "{\"id\":\"n2\",\"builtin\":\"flow.foreach\",\"inputs\":{\"items\":{\"from\":\"n1\",\"output\":\"levels\"},\"step\":\"collect.level\",\"itemInput\":\"level\",\"args\":{\"category\":\"OST_Walls\"}}}," +
                            "{\"id\":\"n3\",\"builtin\":\"out.watch\",\"title\":\"Levels\",\"inputs\":{\"value\":{\"from\":\"n1\",\"output\":\"names\"}}}," +
                            "{\"id\":\"n4\",\"builtin\":\"out.watch\",\"title\":\"Walls on each level\",\"inputs\":{\"value\":{\"from\":\"n2\",\"output\":\"results\"}}}]"
            }
        };

        // ───────────────────────────── finding ─────────────────────────────

        /// <summary>Every workflow: the examples first, then the saved ones by name. Ones that no longer pass validation are left out.</summary>
        public static List<Workflow> All(CommandContext context)
        {
            var all = new List<Workflow>();
            foreach (var example in Examples) all.Add(FromExample(context, example, new List<string>()));
            foreach (var entry in Store.All())
            {
                var problems = new List<string>();
                var workflow = FromEntry(context, entry, problems);
                if (problems.Count == 0) all.Add(workflow);
                else Logger.Warn($"Workflow '{workflow.Name}' is not listed: {string.Join(" ", problems)}");
            }
            return all;
        }

        /// <summary>A workflow by id or exact name, ready to run. Throws not_found or invalid_workflow.</summary>
        public static Workflow Load(CommandContext context, string idOrName)
        {
            var wanted = (idOrName ?? "").Trim();
            var problems = new List<string>();
            Workflow workflow = null;

            var example = Examples.FirstOrDefault(e => string.Equals(e.Id, wanted, StringComparison.OrdinalIgnoreCase) || string.Equals(e.Name, wanted, StringComparison.OrdinalIgnoreCase));
            if (example != null) workflow = FromExample(context, example, problems);
            else
            {
                var entry = Store.Find(wanted);
                if (entry != null) workflow = FromEntry(context, entry, problems);
            }

            if (workflow == null) throw ScriptError.Create("not_found", "No workflow with that id or name. Call list_revit_workflows.");
            if (problems.Count > 0) throw Invalid(problems);
            return workflow;
        }

        public static bool IsExample(string id) => Examples.Any(e => string.Equals(e.Id, (id ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

        public static IEnumerable<Dictionary<string, object>> ExampleRows() => Examples.Select(e => new Dictionary<string, object>
        {
            ["id"] = e.Id, ["name"] = e.Name, ["description"] = e.Description, ["nodesJson"] = e.NodesJson
        });

        public static McpException Invalid(List<string> problems) => ScriptError.Create("invalid_workflow",
            "The workflow has " + problems.Count + " problem(s); nothing was saved or run.",
            new Dictionary<string, object> { ["problems"] = problems, ["hint"] = Hint });

        private static Workflow FromExample(CommandContext context, Example example, List<string> problems) =>
            Build(context, example.Id, example.Name, example.Description, example.Group, example.NodesJson, true, problems);

        private static Workflow FromEntry(CommandContext context, JsonObject entry, List<string> problems) =>
            Build(context, CommandLibrary.Text(entry, "id"), CommandLibrary.Text(entry, "name"), CommandLibrary.Text(entry, "description"),
                CommandLibrary.Text(entry, "group"), (entry["nodes"] ?? new JsonArray()).ToJsonString(), false, problems);

        /// <summary>Reads and checks a workflow. Anything wrong is added to <paramref name="problems"/>.</summary>
        public static Workflow Build(CommandContext context, string id, string name, string description, string group, string nodesJson, bool builtIn, List<string> problems)
        {
            var workflow = new Workflow { Id = id, Name = name, Description = description, Group = group, NodesJson = nodesJson, BuiltIn = builtIn };
            workflow.Nodes = Parse(JsonCompat.Parse(nodesJson), problems);
            if (problems.Count == 0) Validate(context, workflow, problems);
            return workflow;
        }

        public static StepTarget Resolve(CommandContext context, string builtin, string command)
        {
            if (!string.IsNullOrWhiteSpace(builtin))
            {
                var def = WorkflowNodes.Find(builtin.Trim());
                return def == null ? null : new StepTarget { Def = def };
            }
            var handler = LibrarySupport.FindBuiltIn(context, command);
            if (handler != null) return new StepTarget { Handler = handler };
            var saved = CommandLibrary.Find(command);
            return saved == null ? null : new StepTarget { Saved = saved };
        }

        /// <summary>The step of a For Each: a built-in node key first, else a library command.</summary>
        public static StepTarget ResolveStep(CommandContext context, string key) =>
            Resolve(context, key, null) ?? Resolve(context, null, key);

        // ───────────────────────────── reading ─────────────────────────────

        private static List<WfNode> Parse(JsonElement nodes, List<string> problems)
        {
            var list = new List<WfNode>();
            if (nodes.ValueKind != JsonValueKind.Array || nodes.GetArrayLength() == 0)
            {
                problems.Add("nodesJson must be a JSON array with at least one node.");
                return list;
            }

            var index = 0;
            foreach (var item in nodes.EnumerateArray())
            {
                index++;
                if (item.ValueKind != JsonValueKind.Object)
                {
                    problems.Add($"Item {index} is not a JSON object.");
                    continue;
                }

                var node = new WfNode
                {
                    Id = Text(item, "id"), Builtin = Text(item, "builtin"), Command = Text(item, "command"), Title = Text(item, "title"),
                    InputNames = Names(item, "inputNames"), Outputs = Names(item, "outputs")
                };
                if (string.IsNullOrWhiteSpace(node.Id))
                {
                    problems.Add($"Item {index} has no \"id\".");
                    continue;
                }
                if (list.Any(n => string.Equals(n.Id, node.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    problems.Add($"Node id '{node.Id}' is used twice.");
                    continue;
                }
                if (node.Id.IndexOf('/') >= 0) problems.Add($"Node id '{node.Id}' must not contain '/'.");

                if (item.TryGetProperty("continueOnError", out var keep) && (keep.ValueKind == JsonValueKind.True || keep.ValueKind == JsonValueKind.False))
                    node.ContinueOnError = keep.GetBoolean();

                if (item.TryGetProperty("when", out var when) && when.ValueKind != JsonValueKind.Null)
                {
                    node.When = Binding(when);
                    if (node.When.Mode != WfBinding.Link) problems.Add($"Node '{node.Id}': \"when\" must be {{\"from\":\"<node id>\",\"output\":\"<output>\"}}.");
                }

                if (item.TryGetProperty("inputs", out var inputs) && inputs.ValueKind == JsonValueKind.Object)
                    foreach (var input in inputs.EnumerateObject()) node.Inputs[input.Name] = Binding(input.Value);
                else if (item.TryGetProperty("inputs", out inputs) && inputs.ValueKind != JsonValueKind.Null)
                    problems.Add($"Node '{node.Id}': \"inputs\" must be a JSON object.");

                list.Add(node);
            }
            return list;
        }

        private static WfBinding Binding(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                if (value.TryGetProperty("from", out var from) && from.ValueKind == JsonValueKind.String)
                    return new WfBinding { Mode = WfBinding.Link, FromNode = from.GetString(), FromOutput = Text(value, "output") };
                if (value.TryGetProperty("ask", out var ask) && ask.ValueKind == JsonValueKind.True)
                    return new WfBinding { Mode = WfBinding.Ask };
            }
            return new WfBinding { Value = LibrarySupport.Plain(value) };
        }

        private static string Text(JsonElement item, string key) =>
            item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString().Trim().Length > 0 ? value.GetString().Trim() : null;

        private static List<string> Names(JsonElement item, string key) =>
            item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array
                ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()).ToList()
                : null;

        // ───────────────────────────── checking ─────────────────────────────

        private static void Validate(CommandContext context, Workflow workflow, List<string> problems)
        {
            var targets = new Dictionary<string, StepTarget>(StringComparer.OrdinalIgnoreCase);

            foreach (var node in workflow.Nodes)
            {
                var hasBuiltin = node.Builtin != null;
                if (hasBuiltin == (node.Command != null))
                {
                    problems.Add($"Node '{node.Id}': give either \"builtin\" (a node key) or \"command\" (a library command), not both and not neither.");
                    continue;
                }

                var target = Resolve(context, node.Builtin, node.Command);
                if (target == null)
                {
                    problems.Add(hasBuiltin
                        ? $"Node '{node.Id}': unknown built-in '{node.Builtin}'."
                        : $"Node '{node.Id}': no library command with the id or name '{node.Command}'. Call list_saved_revit_commands.");
                    continue;
                }
                targets[node.Id] = target;

                if (node.InputNames != null && target.Def?.Key != "code.block") problems.Add($"Node '{node.Id}': \"inputNames\" is for code.block only.");
                if (node.Outputs != null && target.Def != null) problems.Add($"Node '{node.Id}': \"outputs\" is for library-command nodes only; a built-in node has fixed outputs.");
            }

            // Nodes that could not be resolved are already reported; the wiring of the others is still checked.
            foreach (var node in workflow.Nodes)
            {
                if (!targets.TryGetValue(node.Id, out var target)) continue;
                var known = target.InputNames(node);

                foreach (var input in node.Inputs)
                {
                    if (known != null && !known.Contains(input.Key, StringComparer.OrdinalIgnoreCase))
                        problems.Add($"Node '{node.Id}': '{target.Title}' has no input '{input.Key}'. Its inputs: {(known.Count == 0 ? "none" : string.Join(", ", known))}.");
                    if (input.Value.Mode == WfBinding.Link) CheckLink(workflow, targets, node, input.Value, $"input '{input.Key}'", problems);
                }
                if (node.When != null && node.When.Mode == WfBinding.Link) CheckLink(workflow, targets, node, node.When, "\"when\"", problems);

                if (target.Def != null) CheckBuiltIn(context, workflow, node, target.Def, problems);
            }
            if (problems.Count > 0) return;

            workflow.Order = Order(workflow, problems);
        }

        private static void CheckLink(Workflow workflow, Dictionary<string, StepTarget> targets, WfNode node, WfBinding link, string what, List<string> problems)
        {
            var source = workflow.Node(link.FromNode);
            if (source == null)
            {
                problems.Add($"Node '{node.Id}' {what}: links to missing node '{link.FromNode}'.");
                return;
            }
            if (source == node)
            {
                problems.Add($"Node '{node.Id}' {what}: a node cannot be wired to itself.");
                return;
            }

            link.FromNode = source.Id;
            if (!targets.ContainsKey(source.Id)) return; // the source is reported on its own
            var outputs = targets[source.Id].OutputNames(source);
            if (link.FromOutput == null) link.FromOutput = outputs[0];
            var match = outputs.FirstOrDefault(o => string.Equals(o, link.FromOutput, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                problems.Add($"Node '{node.Id}' {what}: node '{source.Id}' has no output '{link.FromOutput}'. Its outputs: {string.Join(", ", outputs)}." +
                             (targets[source.Id].Def == null ? " Declare a key of the returned dictionary in that node's \"outputs\" to wire it." : ""));
            else link.FromOutput = match;
        }

        private static void CheckBuiltIn(CommandContext context, Workflow workflow, WfNode node, NodeDef def, List<string> problems)
        {
            foreach (var input in def.Inputs)
                if (input.Required && input.Default == null && !node.Inputs.ContainsKey(input.Name))
                    problems.Add($"Node '{node.Id}': input '{input.Name}' of '{def.Key}' is required. Give a value, wire it, or use {{\"ask\":true}}.");

            switch (def.Key)
            {
                case "code.block":
                    if (node.Inputs.TryGetValue("code", out var code) && code.Mode == WfBinding.Fixed)
                        try
                        {
                            ScriptEngine.Compile(code.Value as string);
                        }
                        catch (McpException ex)
                        {
                            problems.Add($"Node '{node.Id}': the code was refused: {WorkflowRunner.ErrorText(ex)}");
                        }
                    else if (code != null) problems.Add($"Node '{node.Id}': 'code' must be a fixed text, so it can be checked when saving.");
                    break;

                case "flow.foreach":
                    if (!node.Inputs.TryGetValue("step", out var step)) break;
                    var stepKey = step.Mode == WfBinding.Fixed ? step.Value as string : null;
                    var stepTarget = stepKey == null ? null : ResolveStep(context, stepKey);
                    if (stepTarget == null)
                        problems.Add($"Node '{node.Id}': 'step' must be a fixed value: a built-in node key or the id / exact name of a library command.");
                    else if (stepTarget.Def != null && stepTarget.Def.Key.StartsWith("flow.", StringComparison.Ordinal))
                        problems.Add($"Node '{node.Id}': a flow node cannot be the step of a For Each. Put the steps in a workflow and use flow.workflow.");
                    else if (stepTarget.Handler != null && !node.Inputs.ContainsKey("itemInput"))
                        problems.Add($"Node '{node.Id}': give 'itemInput', the argument of '{stepTarget.Handler.Name}' that receives each item.");
                    break;

                case "flow.workflow":
                    if (!node.Inputs.TryGetValue("workflow", out var child)) break;
                    var childKey = child.Mode == WfBinding.Fixed ? child.Value as string : null;
                    if (childKey == null) problems.Add($"Node '{node.Id}': 'workflow' must be a fixed value: the id or exact name of a saved workflow.");
                    else if (string.Equals(childKey.Trim(), workflow.Id, StringComparison.OrdinalIgnoreCase) || string.Equals(childKey.Trim(), workflow.Name, StringComparison.OrdinalIgnoreCase))
                        problems.Add($"Node '{node.Id}': a workflow cannot run itself.");
                    else if (!IsExample(childKey) && Store.Find(childKey) == null && !Examples.Any(e => string.Equals(e.Name, childKey.Trim(), StringComparison.OrdinalIgnoreCase)))
                        problems.Add($"Node '{node.Id}': no workflow with the id or name '{childKey}'. Call list_revit_workflows.");
                    break;
            }
        }

        /// <summary>List order, except that a node always comes after the nodes it is wired from.</summary>
        private static List<string> Order(Workflow workflow, List<string> problems)
        {
            var order = new List<string>();
            var left = workflow.Nodes.ToList();
            while (left.Count > 0)
            {
                var next = left.FirstOrDefault(n => Sources(n).All(s => order.Contains(s, StringComparer.OrdinalIgnoreCase)));
                if (next == null)
                {
                    problems.Add("These nodes are wired in a circle: " + string.Join(", ", left.Select(n => n.Id)) + ". A workflow has no loops back; use flow.foreach to repeat a step.");
                    break;
                }
                order.Add(next.Id);
                left.Remove(next);
            }
            return order;
        }

        private static IEnumerable<string> Sources(WfNode node)
        {
            foreach (var input in node.Inputs.Values)
                if (input.Mode == WfBinding.Link) yield return input.FromNode;
            if (node.When != null) yield return node.When.FromNode;
        }

        /// <summary>
        /// True when a run is one Undo step: no step, For Each step or sub-workflow step exports, saves or
        /// runs its own transactions.
        /// </summary>
        public static bool SingleUndo(CommandContext context, Workflow workflow, HashSet<string> seen = null)
        {
            seen = seen ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!seen.Add(workflow.Id ?? "")) return true;

            foreach (var node in workflow.Nodes)
            {
                var target = Resolve(context, node.Builtin, node.Command);
                if (target == null) continue;
                if (target.OwnTransactions) return false;

                if (target.Def?.Key == "flow.foreach" && node.Inputs.TryGetValue("step", out var step) && step.Value is string stepKey)
                {
                    var inner = ResolveStep(context, stepKey);
                    if (inner != null && inner.OwnTransactions) return false;
                }
                if (target.Def?.Key == "flow.workflow" && node.Inputs.TryGetValue("workflow", out var child) && child.Value is string childKey)
                {
                    Workflow sub;
                    try
                    {
                        sub = Load(context, childKey);
                    }
                    catch (McpException)
                    {
                        continue; // reported when the run reaches it
                    }
                    if (!SingleUndo(context, sub, seen)) return false;
                }
            }
            return true;
        }
    }
}
