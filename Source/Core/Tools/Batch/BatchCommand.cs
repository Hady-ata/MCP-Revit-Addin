using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core;

namespace MCP.Core.Tools.Batch
{
    /// <summary>
    /// batch – runs an ordered list of commands as ONE undoable operation.
    ///
    /// All steps execute inside a <c>TransactionGroup</c>; every model-changing step still
    /// gets its own Transaction (so Revit regenerates between steps), and on success the group is
    /// assimilated into a single Undo entry. With "atomic": true (default) any failing step rolls
    /// back everything.
    ///
    /// Later steps can reference results of earlier ones with "$stepId" tokens:
    ///   "$w1"                  → elementId of step "w1"
    ///   "$w1.elementIds"       → the array of ids
    ///   "$w1.elementIds[1]"    → second id
    ///   "$w1.views[0].id"      → any path into the step's JSON result
    ///   "$$text"               → literal "$text"
    ///
    /// Example – a room with a door:
    /// {"steps":[
    ///   {"id":"walls","command":"create_wall","params":{"points":[[0,0],[5000,0],[5000,4000],[0,4000]],"closed":true}},
    ///   {"id":"door","command":"create_family_instance","params":{"category":"OST_Doors","hostId":"$walls.elementIds[0]","point":[2500,0,0]}},
    ///   {"command":"create_floor","params":{"profile":[[0,0],[5000,0],[5000,4000],[0,4000]]}}
    /// ]}
    /// </summary>
    public sealed class BatchCommand : CommandBase
    {
        public override string Name => "batch";
        public override string Category => "Batch";
        public override TransactionMode TransactionMode => TransactionMode.Manual;

        public override string Description =>
            "Run several commands as one undo step. Params: steps:[{id?, command, params}], atomic (default true: roll back all on failure), name (undo label), " +
            "units (inherited by steps). Use \"$stepId\" / \"$stepId.path\" in params to reference earlier results (e.g. \"$walls.elementIds[0]\").";

        public override string ExampleParams =>
            "{\"steps\":[{\"id\":\"walls\",\"command\":\"create_wall\",\"params\":{\"points\":[[0,0],[5000,0],[5000,4000],[0,4000]],\"closed\":true}}," +
            "{\"id\":\"door\",\"command\":\"create_family_instance\",\"params\":{\"category\":\"OST_Doors\",\"hostId\":\"$walls.elementIds[0]\",\"point\":[2500,0,0]}}]}";

        public override object Execute(CommandContext ctx)
        {
            if (ctx.InsideBatch) throw McpException.InvalidParams("Nested batch commands are not supported.");

            var doc = ctx.Document;
            if (doc.IsModifiable) throw new McpException(McpErrorCodes.TransactionFailed, "batch cannot run inside an open transaction.");

            var steps = ctx.Params.GetArray("steps").ToList();
            if (steps.Count == 0) throw McpException.InvalidParams("'steps' must contain at least one command.");

            var atomic = ctx.Params.GetBool("atomic", true);
            var outputs = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            var results = new List<Dictionary<string, object>>();

            using (var group = new TransactionGroup(doc, ctx.Params.GetString("name", "MCP: batch")))
            {
                group.Start();
                try
                {
                    for (var i = 0; i < steps.Count; i++)
                    {
                        var step = ctx.Params.For(steps[i]);
                        var stepId = step.GetString("id", "step" + (i + 1));
                        var method = step.GetString("command") ?? step.GetString("method")
                                     ?? throw McpException.InvalidParams($"Step {i + 1} has no 'command'.");

                        try
                        {
                            step.TryGet("params", out var rawParams);
                            var resolved = ResolveReferences(rawParams, outputs);
                            var result = ctx.Dispatcher.ExecuteHandler(method, ctx.CreateChild(resolved));

                            outputs[stepId] = JsonCompat.ToElement(result);
                            results.Add(new Dictionary<string, object> { ["id"] = stepId, ["command"] = method, ["success"] = true, ["result"] = result });
                        }
                        catch (Exception ex)
                        {
                            var error = CommandDispatcher.ToErrorResponse(null, method, ex).Error;
                            results.Add(new Dictionary<string, object> { ["id"] = stepId, ["command"] = method, ["success"] = false, ["error"] = error });

                            if (atomic)
                            {
                                group.RollBack();
                                throw new McpException(McpErrorCodes.TransactionFailed,
                                    $"Batch step '{stepId}' ({method}) failed: {error.Message} – all steps were rolled back.",
                                    new { failedStep = stepId, steps = results });
                            }
                        }
                    }

                    group.Assimilate(); // one Undo entry for the whole batch
                }
                catch
                {
                    if (group.HasStarted() && !group.HasEnded()) group.RollBack();
                    throw;
                }
            }

            return new
            {
                succeeded = results.Count(r => (bool)r["success"]),
                failed = results.Count(r => !(bool)r["success"]),
                steps = results
            };
        }

        // ───────────────────────────── "$ref" resolution ─────────────────────────────

        internal static JsonElement ResolveReferences(JsonElement parameters, IDictionary<string, JsonElement> outputs)
        {
            if (parameters.ValueKind == JsonValueKind.Undefined || parameters.ValueKind == JsonValueKind.Null)
                return JsonCompat.Parse("{}");

            var node = JsonNode.Parse(parameters.GetRawText());
            node = Walk(node, outputs);
            return JsonCompat.Parse(node?.ToJsonString() ?? "{}");
        }

        /// <summary>Returns a NEW tree (nodes can't be re-parented in System.Text.Json.Nodes).</summary>
        private static JsonNode Walk(JsonNode node, IDictionary<string, JsonElement> outputs)
        {
            switch (node)
            {
                case null:
                    return null;

                case JsonObject obj:
                    var newObj = new JsonObject();
                    foreach (var kv in obj) newObj[kv.Key] = Walk(kv.Value, outputs);
                    return newObj;

                case JsonArray arr:
                    var newArr = new JsonArray();
                    foreach (var item in arr) newArr.Add(Walk(item, outputs));
                    return newArr;

                case JsonValue val when val.TryGetValue(out string s) && s.StartsWith("$", StringComparison.Ordinal):
                    if (s.StartsWith("$$", StringComparison.Ordinal)) return JsonValue.Create(s.Substring(1));
                    return JsonNode.Parse(Lookup(s.Substring(1), outputs).GetRawText());

                default:
                    return JsonNode.Parse(node.ToJsonString());
            }
        }

        private static JsonElement Lookup(string reference, IDictionary<string, JsonElement> outputs)
        {
            var segments = reference.Split('.');
            var head = SplitIndexers(segments[0], out var headIndexes);

            if (!outputs.TryGetValue(head, out var current))
                throw McpException.InvalidParams($"Reference '${reference}': no earlier step with id '{head}'.");

            // "$step" alone means its primary elementId.
            if (segments.Length == 1 && headIndexes.Count == 0)
            {
                if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty("elementId", out var primary)) return primary;
                return current;
            }

            current = ApplyIndexes(current, headIndexes, reference);
            for (var i = 1; i < segments.Length; i++)
            {
                var name = SplitIndexers(segments[i], out var indexes);
                if (current.ValueKind != JsonValueKind.Object)
                    throw McpException.InvalidParams($"Reference '${reference}': '{name}' is not inside an object.");

                var found = false;
                foreach (var prop in current.EnumerateObject())
                {
                    if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        current = prop.Value;
                        found = true;
                        break;
                    }
                }
                if (!found) throw McpException.InvalidParams($"Reference '${reference}': property '{name}' not found.");
                current = ApplyIndexes(current, indexes, reference);
            }
            return current;
        }

        private static string SplitIndexers(string segment, out List<int> indexes)
        {
            indexes = new List<int>();
            var bracket = segment.IndexOf('[');
            if (bracket < 0) return segment;

            var name = segment.Substring(0, bracket);
            var rest = segment.Substring(bracket);
            while (rest.StartsWith("[", StringComparison.Ordinal))
            {
                var close = rest.IndexOf(']');
                if (close < 0) break;
                indexes.Add(int.Parse(rest.Substring(1, close - 1), CultureInfo.InvariantCulture));
                rest = rest.Substring(close + 1);
            }
            return name;
        }

        private static JsonElement ApplyIndexes(JsonElement current, List<int> indexes, string reference)
        {
            foreach (var index in indexes)
            {
                if (current.ValueKind != JsonValueKind.Array || index < 0 || index >= current.GetArrayLength())
                    throw McpException.InvalidParams($"Reference '${reference}': index [{index}] out of range.");
                current = current[index];
            }
            return current;
        }
    }
}
