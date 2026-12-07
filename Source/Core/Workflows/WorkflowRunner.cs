using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core.Scripting;
using MCP.Core.Tools.Library;

namespace MCP.Core.Workflows
{
    /// <summary>
    /// Runs a workflow: each node once, in order, every model-changing node in its own transaction
    /// inside one TransactionGroup, so the whole run is one Undo step. Must run on Revit's main thread.
    /// </summary>
    public sealed class WorkflowRunner
    {
        /// <summary>A step failed and was not marked continueOnError: the run stops and is rolled back.</summary>
        private sealed class StepFailed : Exception
        {
            public StepFailed(string message) : base(message)
            {
            }
        }

        private readonly CommandContext _context;
        private readonly Stack<string> _running;
        private readonly List<Dictionary<string, object>> _steps = new List<Dictionary<string, object>>();
        private readonly Dictionary<string, Dictionary<string, object>> _outputs = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
        private int _failedSteps;
        private string _lastRan;

        private WorkflowRunner(CommandContext context, Stack<string> running)
        {
            _context = context;
            _running = running;
        }

        private Document Doc => _context.Document;

        // ───────────────────────────── a run ─────────────────────────────

        /// <param name="runInputs">Values for the ask-at-run inputs: node id → input name → value.</param>
        public static object Run(CommandContext context, Workflow workflow, IDictionary<string, object> runInputs)
        {
            var missing = new List<string>();
            foreach (var node in workflow.Nodes)
                foreach (var input in node.Inputs.Where(i => i.Value.Mode == WfBinding.Ask))
                    if (Given(runInputs, node.Id, input.Key) == null) missing.Add(node.Id + "." + input.Key);
            if (missing.Count > 0)
                throw ScriptError.Create("missing_inputs",
                    "These inputs are asked at run time and have no value: " + string.Join(", ", missing) +
                    ". Pass them in inputsJson as { \"<nodeId>\": { \"<input>\": value } }.",
                    new Dictionary<string, object> { ["missing"] = missing });

            var singleUndo = WorkflowLibrary.SingleUndo(context, workflow);
            CodeApproval.Require($"Run the workflow '{workflow.Name}' in Revit?",
                "An AI assistant wants to run this workflow of " + workflow.Nodes.Count + " step(s). Open the details to see the steps." +
                (singleUndo ? "" : " It has a step that exports or saves, so it is not one Undo step."),
                Summary(context, workflow, runInputs));

            Func<object> work = () =>
            {
                var runner = new WorkflowRunner(context, new Stack<string>());
                string error = null;
                using (var group = singleUndo ? new TransactionGroup(context.Document, "MCP workflow: " + workflow.Name) : null)
                {
                    group?.Start();
                    try
                    {
                        runner.RunNodes(workflow, runInputs, "", null);
                    }
                    catch (StepFailed failed)
                    {
                        error = failed.Message;
                    }
                    catch
                    {
                        if (group != null && group.HasStarted() && !group.HasEnded()) group.RollBack();
                        throw;
                    }

                    if (group != null)
                    {
                        if (error == null) group.Assimilate();
                        else group.RollBack();
                    }
                }

                return new Dictionary<string, object>
                {
                    ["ok"] = error == null,
                    ["cancelled"] = false,
                    ["error"] = error,
                    ["singleUndo"] = singleUndo,
                    ["undo"] = error != null && singleUndo ? "The run was rolled back: nothing was changed."
                        : singleUndo ? "All changes of this run form ONE Undo step in Revit."
                        : "This workflow has a step that exports or saves: each step is its own Undo step, and a failure keeps the steps before it.",
                    ["failedSteps"] = runner._failedSteps,
                    ["preview"] = null,
                    ["steps"] = runner._steps
                };
            };

            // A run that is not one Undo step cannot be shown as one change to commit or roll back.
            return singleUndo ? context.Dispatcher.RunReviewed(context, "MCP workflow: " + workflow.Name, work) : work();
        }

        private static string Summary(CommandContext context, Workflow workflow, IDictionary<string, object> runInputs)
        {
            var text = new StringBuilder();
            foreach (var id in workflow.Order)
            {
                var node = workflow.Node(id);
                var target = WorkflowLibrary.Resolve(context, node.Builtin, node.Command);
                text.Append(id).Append("  ").Append(node.Title ?? target?.Title).Append("  [").Append(node.Builtin ?? node.Command).AppendLine("]");
                foreach (var input in node.Inputs)
                {
                    var binding = input.Value;
                    var shown = binding.Mode == WfBinding.Link ? "from " + binding.FromNode + "." + binding.FromOutput
                        : JsonCompat.Serialize(ScriptEngine.Plain(binding.Mode == WfBinding.Ask ? Given(runInputs, id, input.Key) : binding.Value));
                    text.Append("      ").Append(input.Key).Append(" = ").AppendLine(shown);
                }
            }
            return text.ToString();
        }

        private static object Given(IDictionary<string, object> runInputs, string key, string input)
        {
            if (runInputs == null || !runInputs.TryGetValue(key, out var values) || !(values is IDictionary<string, object> map)) return null;
            foreach (var pair in map)
                if (string.Equals(pair.Key, input, StringComparison.OrdinalIgnoreCase)) return pair.Value;
            return null;
        }

        // ───────────────────────────── the steps ─────────────────────────────

        /// <param name="scope">"" for the workflow that was asked for, "&lt;nodeId&gt;/" for one run by a flow.workflow node.</param>
        /// <param name="local">Run inputs given by the flow.workflow node itself, keyed by the child's node ids.</param>
        private void RunNodes(Workflow workflow, IDictionary<string, object> runInputs, string scope, IDictionary<string, object> local)
        {
            _running.Push(workflow.Id ?? "");
            try
            {
                foreach (var id in workflow.Order)
                {
                    var node = workflow.Node(id);
                    var target = WorkflowLibrary.Resolve(_context, node.Builtin, node.Command);
                    var title = node.Title ?? target?.Title ?? id;
                    var step = new Dictionary<string, object>
                    {
                        ["node"] = node.Id, ["title"] = title, ["ok"] = true, ["skipped"] = false, ["skipReason"] = null,
                        ["continuedAfterError"] = false, ["error"] = null, ["ms"] = 0L, ["outputs"] = null
                    };
                    _steps.Add(step);

                    var isMerge = target?.Def?.Key == "flow.merge";
                    var reason = SkipReason(node, isMerge);
                    if (reason != null)
                    {
                        step["skipped"] = true;
                        step["skipReason"] = reason;
                        continue;
                    }

                    var clock = Stopwatch.StartNew();
                    try
                    {
                        if (target == null) throw new InvalidOperationException($"'{node.Builtin ?? node.Command}' is no longer in the library.");

                        var inputs = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                        foreach (var input in node.Inputs)
                        {
                            var binding = input.Value;
                            if (binding.Mode == WfBinding.Link)
                            {
                                if (Produced(binding)) inputs[input.Key] = _outputs[binding.FromNode][binding.FromOutput];
                            }
                            else if (binding.Mode == WfBinding.Ask)
                                inputs[input.Key] = Given(runInputs, scope + node.Id, input.Key) ?? Given(local, node.Id, input.Key)
                                                    ?? throw new InvalidOperationException($"Input '{input.Key}' is asked at run time and has no value. Pass it in inputsJson under \"{scope}{node.Id}\".");
                            else inputs[input.Key] = binding.Value;
                        }

                        Dictionary<string, object> outputs;
                        switch (target.Def?.Key)
                        {
                            case "flow.if":
                                outputs = If(inputs);
                                break;
                            case "flow.merge":
                                outputs = new Dictionary<string, object> { ["value"] = inputs.TryGetValue("a", out var a) && a != null ? a : inputs.TryGetValue("b", out var b) ? b : null };
                                break;
                            case "flow.foreach":
                                outputs = ForEach(node, inputs);
                                break;
                            case "flow.workflow":
                                outputs = SubWorkflow(node, inputs, runInputs, scope);
                                break;
                            default:
                                outputs = Execute(target, node, title, inputs);
                                break;
                        }

                        _outputs[node.Id] = new Dictionary<string, object>(outputs, StringComparer.OrdinalIgnoreCase);
                        _lastRan = node.Id;
                        step["outputs"] = ScriptEngine.Plain(outputs);
                    }
                    catch (Exception ex)
                    {
                        var message = ErrorText(ex);
                        step["ok"] = false;
                        step["error"] = message;
                        _failedSteps++;
                        if (node.ContinueOnError != true) throw new StepFailed($"Step '{node.Id}' ({title}) failed: {message}");
                        step["continuedAfterError"] = true;
                    }
                    finally
                    {
                        step["ms"] = clock.ElapsedMilliseconds;
                    }
                }
            }
            finally
            {
                _running.Pop();
            }
        }

        private bool Produced(WfBinding link) =>
            _outputs.TryGetValue(link.FromNode, out var outputs) && outputs.ContainsKey(link.FromOutput);

        /// <summary>Why a node does not run, or null when it does.</summary>
        private string SkipReason(WfNode node, bool isMerge)
        {
            if (node.When != null && !Produced(node.When))
                return $"Its \"when\" output {node.When.FromNode}.{node.When.FromOutput} was not produced.";

            var links = node.Inputs.Where(i => i.Value.Mode == WfBinding.Link).ToList();
            if (isMerge) return links.Count > 0 && !links.Any(l => Produced(l.Value)) ? "Neither of its branches was produced." : null;

            foreach (var link in links)
                if (!Produced(link.Value))
                    return $"Input '{link.Key}' comes from {link.Value.FromNode}.{link.Value.FromOutput}, which was not produced.";
            return null;
        }

        private static Dictionary<string, object> If(Dictionary<string, object> inputs)
        {
            inputs.TryGetValue("condition", out var condition);
            var value = inputs.TryGetValue("value", out var given) && given != null ? given : condition;
            return new Dictionary<string, object> { [NodeIO.Truthy(condition) ? "then" : "else"] = value };
        }

        /// <summary>Runs a built-in node or a library command with its inputs and gives its outputs.</summary>
        private Dictionary<string, object> Execute(StepTarget target, WfNode node, string title, Dictionary<string, object> inputs)
        {
            var name = "MCP: " + title;

            if (target.Def != null)
            {
                var def = target.Def;
                if (def.Key == "code.block")
                {
                    var code = inputs.TryGetValue("code", out var given) && given is string text ? text : def.Inputs[0].Default as string;
                    var script = ScriptEngine.Compile(code);
                    var arguments = inputs.Where(i => !string.Equals(i.Key, "code", StringComparison.OrdinalIgnoreCase)).ToDictionary(i => i.Key, i => i.Value, StringComparer.OrdinalIgnoreCase);
                    return new Dictionary<string, object>
                    {
                        ["result"] = TransactionRunner.Run(Doc, name, () => ScriptEngine.Run(script, _context.UIApplication, arguments), _context.Warnings)
                    };
                }
                if (def.Run == null) throw new InvalidOperationException($"'{def.Key}' cannot be used here.");

                foreach (var input in def.Inputs)
                    if (!inputs.ContainsKey(input.Name) && input.Default != null) inputs[input.Name] = input.Default;
                var io = new NodeIO(_context.UIApplication, inputs);
                return def.Writes ? TransactionRunner.Run(Doc, name, () => def.Run(io), _context.Warnings) : def.Run(io);
            }

            object result;
            if (target.Handler != null)
            {
                var arguments = JsonCompat.Parse(JsonCompat.Serialize(ScriptEngine.Plain(inputs)));
                result = _context.Dispatcher.ExecuteBuiltIn(target.Handler.Name, _context, arguments, asStep: true);
            }
            else
            {
                var entry = target.Saved;
                var missing = new List<string>();
                if (entry["parameters"] is JsonArray parameters)
                    foreach (var item in parameters.OfType<JsonObject>())
                    {
                        var key = CommandLibrary.Text(item, "Name");
                        if (string.IsNullOrEmpty(key) || (inputs.TryGetValue(key, out var have) && have != null)) continue;
                        if (item["Default"] != null) inputs[key] = LibrarySupport.Plain(JsonCompat.Parse(item["Default"].ToJsonString()));
                        else if (CommandLibrary.Flag(item, "Required")) missing.Add(key);
                    }
                if (missing.Count > 0) throw new InvalidOperationException("Required inputs are missing: " + string.Join(", ", missing) + ".");

                var script = ScriptEngine.Compile(CommandLibrary.Text(entry, "code"));
                Func<object> work = () => ScriptEngine.Run(script, _context.UIApplication, inputs);
                result = CommandLibrary.Flag(entry, "noTransaction") ? work() : TransactionRunner.Run(Doc, name, work, _context.Warnings);
            }

            var outputs = new Dictionary<string, object> { ["result"] = result };
            if (node?.Outputs != null)
            {
                // Whatever the command returned, seen as a JSON object: its top-level keys are the outputs that can be wired.
                var map = result == null ? null : LibrarySupport.Plain(JsonCompat.Parse(JsonCompat.Serialize(result))) as Dictionary<string, object>;
                foreach (var key in node.Outputs)
                {
                    if (map == null || !map.TryGetValue(key, out var value))
                        throw new InvalidOperationException($"The command did not return the declared output '{key}'." +
                                                            (map == null ? " It did not return a dictionary." : " It returned: " + string.Join(", ", map.Keys) + "."));
                    outputs[key] = value;
                }
            }
            return outputs;
        }

        private Dictionary<string, object> ForEach(WfNode node, Dictionary<string, object> inputs)
        {
            inputs.TryGetValue("items", out var given);
            var items = given == null ? new List<object>() : given is string || !(given is IEnumerable many) ? new List<object> { given } : many.Cast<object>().ToList();

            var key = NodeIO.AsText(inputs.TryGetValue("step", out var stepKey) ? stepKey : null);
            var target = WorkflowLibrary.ResolveStep(_context, key) ?? throw new InvalidOperationException($"The step '{key}' is no longer in the library.");

            var known = target.InputNames(null);
            var itemInput = NodeIO.AsText(inputs.TryGetValue("itemInput", out var named) ? named : null).Trim();
            if (itemInput.Length == 0) itemInput = DefaultItemInput(target);
            if (itemInput.Length == 0) throw new InvalidOperationException("Give 'itemInput': the input of the step that receives each item.");
            if (known != null && !known.Contains(itemInput, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"'{target.Title}' has no input '{itemInput}'. Its inputs: {string.Join(", ", known)}.");

            var args = Map(inputs.TryGetValue("args", out var extra) ? extra : null, "args");
            var first = target.OutputNames(null)[0];
            var results = new List<object>();
            var errors = new List<object>();

            for (var i = 0; i < items.Count; i++)
            {
                var stepInputs = new Dictionary<string, object>(args, StringComparer.OrdinalIgnoreCase) { [itemInput] = items[i] };
                try
                {
                    results.Add(Execute(target, null, target.Title + " " + (i + 1), stepInputs)[first]);
                }
                catch (Exception ex)
                {
                    if (node.ContinueOnError != true) throw new InvalidOperationException($"Item {i + 1} of {items.Count}: {ErrorText(ex)}");
                    results.Add(null);
                    errors.Add(new Dictionary<string, object> { ["index"] = i, ["item"] = items[i], ["error"] = ErrorText(ex) });
                }
            }
            return new Dictionary<string, object> { ["results"] = results, ["errors"] = errors };
        }

        private static string DefaultItemInput(StepTarget target)
        {
            if (target.Def != null)
                return (target.Def.Inputs.FirstOrDefault(i => i.Kind == "PickElements") ?? target.Def.Inputs.FirstOrDefault())?.Name ?? "";
            if (target.Saved != null && target.Saved["parameters"] is JsonArray parameters)
            {
                var all = parameters.OfType<JsonObject>().ToList();
                var pick = all.FirstOrDefault(p => (CommandLibrary.Text(p, "Kind") ?? "").StartsWith("PickElement", StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault();
                return CommandLibrary.Text(pick, "Name") ?? "";
            }
            return "";
        }

        private Dictionary<string, object> SubWorkflow(WfNode node, Dictionary<string, object> inputs, IDictionary<string, object> runInputs, string scope)
        {
            var child = WorkflowLibrary.Load(_context, NodeIO.AsText(inputs.TryGetValue("workflow", out var key) ? key : null));
            if (_running.Contains(child.Id, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The workflow '{child.Name}' is already running further up: a workflow cannot run itself, directly or through another.");

            var nested = new WorkflowRunner(_context, _running);
            nested.RunNodes(child, runInputs, scope + node.Id + "/", Map(inputs.TryGetValue("inputs", out var given) ? given : null, "inputs"));
            _failedSteps += nested._failedSteps; // its steps that failed and were continued past

            object result = null;
            if (nested._lastRan != null)
            {
                var last = child.Node(nested._lastRan);
                var first = WorkflowLibrary.Resolve(_context, last.Builtin, last.Command)?.OutputNames(last)[0];
                if (first != null) nested._outputs[last.Id].TryGetValue(first, out result);
            }
            return new Dictionary<string, object>
            {
                ["result"] = result,
                ["outputs"] = nested._outputs.ToDictionary(p => p.Key, p => (object)p.Value)
            };
        }

        /// <summary>An input that holds a JSON object, given as one or as text.</summary>
        private static Dictionary<string, object> Map(object value, string name)
        {
            if (value is string text && text.Trim().Length > 0)
                try
                {
                    value = LibrarySupport.Plain(JsonCompat.Parse(text));
                }
                catch (JsonException ex)
                {
                    throw new InvalidOperationException($"'{name}' is not valid JSON: {ex.Message}");
                }

            if (value is IDictionary<string, object> map) return new Dictionary<string, object>(map, StringComparer.OrdinalIgnoreCase);
            if (value == null || value is string) return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            throw new InvalidOperationException($"'{name}' must be a JSON object.");
        }

        /// <summary>The message of an error; for the library's own errors, the message inside their JSON.</summary>
        internal static string ErrorText(Exception ex)
        {
            var text = ex.Message ?? ex.GetType().Name;
            if (ex is McpException && text.StartsWith("{", StringComparison.Ordinal))
                try
                {
                    var body = JsonCompat.Parse(text);
                    if (body.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                    {
                        text = message.GetString();
                        if (body.TryGetProperty("diagnostics", out var list) && list.ValueKind == JsonValueKind.Array)
                            text += " " + string.Join(" ", list.EnumerateArray().Select(d => d.GetRawText()));
                    }
                }
                catch (JsonException)
                {
                    // not JSON after all: the text is shown as it is
                }
            return ex is McpException || ex is InvalidOperationException ? text : ex.GetType().Name + ": " + text;
        }
    }
}
