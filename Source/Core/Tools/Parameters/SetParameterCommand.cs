using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Parameters
{
    /// <summary>
    /// set_parameter – sets one or many parameter values in ONE transaction (one undo step).
    ///
    /// Forms accepted:
    ///   {"elementId":123,"parameter":"Comments","value":"Checked by MCP"}
    ///   {"elementIds":[1,2,3],"parameter":"Mark","value":"W-01"}
    ///   {"updates":[{"elementId":1,"parameter":"Unconnected Height","value":3000},
    ///               {"elementId":2,"parameter":"Fire Rating","value":"2 hr","target":"type"}]}
    ///
    /// "parameter" may be a display name, BuiltInParameter name or shared parameter GUID.
    /// "target":"type" writes to the element's type (affects all instances of that type).
    /// Any failure rolls back every update in the request.
    /// </summary>
    public sealed class SetParameterCommand : ModelCommandBase
    {
        public override string Name => "set_parameter";
        public override string Category => "Parameters";

        public override string Description =>
            "Set parameter values. Params: elementId|elementIds + parameter + value, or updates:[{elementId, parameter, value, target}]. " +
            "target: instance (default) | type. Numbers for lengths use request units, angles degrees; strings on numeric " +
            "parameters are parsed with project units (e.g. \"1200 mm\"). All-or-nothing.";

        public override string ExampleParams =>
            "{\"updates\":[{\"elementId\":123456,\"parameter\":\"Comments\",\"value\":\"Set by MCP\"},{\"elementId\":123456,\"parameter\":\"Unconnected Height\",\"value\":3000}]}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var updates = new List<ParamReader>();

            if (ctx.Params.Has("updates"))
            {
                updates.AddRange(ctx.Params.GetArray("updates").Select(ctx.Params.For));
            }
            else
            {
                // Expand {elementIds, parameter, value} into one update per element.
                foreach (var id in ctx.Params.RequireTargetIds())
                {
                    var json = new Dictionary<string, object>
                    {
                        ["elementId"] = id.GetIdValue(),
                        ["parameter"] = ctx.Params.RequireString("parameter"),
                        ["target"] = ctx.Params.GetString("target", "instance")
                    };
                    var obj = JsonCompat.ToElement(json);
                    updates.Add(new ParamReader(Merge(obj, ctx.Params.Root), ctx.Units));
                }
            }

            if (updates.Count == 0) throw McpException.InvalidParams("No updates given.");

            var results = new List<object>();
            foreach (var u in updates)
            {
                var element = ElementResolver.RequireElement(doc, u.RequireElementId("elementId"));
                var paramName = u.RequireString("parameter");
                var target = (u.GetString("target", "instance") ?? "instance").ToLowerInvariant();

                var owner = target == "type" ? doc.GetElement(element.GetTypeId()) ?? throw McpException.InvalidParams($"Element {element.Id.GetIdValue()} has no type.") : element;
                var parameter = ParameterHelper.Find(owner, paramName)
                    ?? throw McpException.NotFound($"Parameter '{paramName}' not found on {(target == "type" ? "type of " : "")}element {element.Id.GetIdValue()}.");

                if (!u.TryGet("value", out var value)) throw McpException.InvalidParams($"'value' missing for parameter '{paramName}'.");

                var before = ParameterHelper.GetValue(parameter, ctx.Units);
                ParameterHelper.SetValue(parameter, value, ctx.Units);

                results.Add(new
                {
                    elementId = owner.Id.GetIdValue(),
                    parameter = parameter.Definition.Name,
                    oldValue = before,
                    newValue = ParameterHelper.GetValue(parameter, ctx.Units),
                    displayValue = parameter.StorageType == StorageType.String ? parameter.AsString() : parameter.AsValueString()
                });
            }

            return new { updated = results.Count, results };
        }

        /// <summary>Adds "value" from the root params onto a generated update object.</summary>
        private static JsonElement Merge(JsonElement update, JsonElement root)
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(update.GetRawText());
            foreach (var prop in root.EnumerateObject())
                if (string.Equals(prop.Name, "value", System.StringComparison.OrdinalIgnoreCase))
                    dict["value"] = prop.Value;
            return JsonCompat.ToElement(dict);
        }
    }
}
