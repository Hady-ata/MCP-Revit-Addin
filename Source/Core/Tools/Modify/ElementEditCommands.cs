using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Modify
{
    /// <summary>delete_elements – Example: {"elementIds":[1,2,3]}</summary>
    public sealed class DeleteElementsCommand : ModelCommandBase
    {
        public override string Name => "delete_elements";
        public override string Category => "Modify";
        public override string Description => "Delete elements (and their dependents). Params: elementIds|elementId. Returns all deleted ids.";
        public override string ExampleParams => "{\"elementIds\":[123456]}";

        public override object Execute(CommandContext ctx)
        {
            var ids = ctx.Params.RequireTargetIds();
            ElementResolver.RequireElements(ctx.Document, ids); // fail fast on unknown ids
            var deleted = ctx.Document.Delete(ids);
            return new { requested = ids.Count, deletedCount = deleted.Count, deletedIds = deleted.Select(i => i.GetIdValue()).ToList() };
        }
    }

    /// <summary>change_type – Example: {"elementIds":[1,2],"typeName":"Generic - 300mm"}</summary>
    public sealed class ChangeTypeCommand : ModelCommandBase
    {
        public override string Name => "change_type";
        public override string Category => "Modify";
        public override string Description => "Change the type of elements. Params: elementIds, typeId | typeName (searched among types valid for the first element).";
        public override string ExampleParams => "{\"elementIds\":[123456],\"typeName\":\"Generic - 300mm\"}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var elements = ElementResolver.RequireElements(doc, ctx.Params.RequireTargetIds());

            var typeId = ctx.Params.GetElementId("typeId");
            if (typeId == null)
            {
                var name = ctx.Params.RequireString("typeName");
                var valid = elements[0].GetValidTypes();
                typeId = valid.FirstOrDefault(id =>
                {
                    var t = doc.GetElement(id) as ElementType;
                    return t != null && (ElementResolver.NameEquals(t.Name, name) || ElementResolver.NameEquals(ElementResolver.FullTypeName(t), name));
                }) ?? throw McpException.NotFound($"Type '{name}' is not valid for element {elements[0].Id}.",
                         new { available = valid.Select(i => doc.GetElement(i) as ElementType).Where(t => t != null).Select(ElementResolver.FullTypeName).ToList() });
            }

            foreach (var e in elements) e.ChangeTypeId(typeId);
            return ElementSerializer.Created(doc, elements.Select(e => e.Id), ctx.Units);
        }
    }

    /// <summary>
    /// join_geometry – join / unjoin / switch join order between pairs.
    /// Example: {"action":"join","firstId":1,"secondIds":[2,3]}
    /// </summary>
    public sealed class JoinGeometryCommand : ModelCommandBase
    {
        public override string Name => "join_geometry";
        public override string Category => "Modify";
        public override string Description => "Join geometry. Params: action (join|unjoin|switch), firstId, secondIds|secondId.";
        public override string ExampleParams => "{\"action\":\"join\",\"firstId\":111,\"secondIds\":[222]}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var first = ElementResolver.RequireElement(doc, ctx.Params.RequireElementId("firstId"));
            var action = (ctx.Params.GetString("action", "join") ?? "join").ToLowerInvariant();
            var results = new List<object>();

            foreach (var second in ElementResolver.RequireElements(doc, ctx.Params.RequireTargetIds("secondIds", "secondId")))
            {
                var joined = JoinGeometryUtils.AreElementsJoined(doc, first, second);
                switch (action)
                {
                    case "join":
                        if (!joined) JoinGeometryUtils.JoinGeometry(doc, first, second);
                        break;
                    case "unjoin":
                        if (joined) JoinGeometryUtils.UnjoinGeometry(doc, first, second);
                        break;
                    case "switch":
                        if (!joined) throw McpException.InvalidParams($"Elements {first.Id} and {second.Id} are not joined.");
                        JoinGeometryUtils.SwitchJoinOrder(doc, first, second);
                        break;
                    default:
                        throw McpException.InvalidParams("action must be join, unjoin or switch.");
                }
                results.Add(new { secondId = second.Id.GetIdValue(), joined = JoinGeometryUtils.AreElementsJoined(doc, first, second) });
            }
            return new { firstId = first.Id.GetIdValue(), action, results };
        }
    }

    /// <summary>
    /// duplicate_type – new type from an existing one, with parameter values and (for walls/floors/roofs/ceilings) thickness.
    /// Example: {"sourceTypeName":"Generic - 200mm","class":"WallType","newName":"Concrete 250","thickness":250,"parameters":{"Fire Rating":"2 hr"}}
    /// </summary>
    public sealed class DuplicateTypeCommand : ModelCommandBase
    {
        public override string Name => "duplicate_type";
        public override string Category => "Modify";
        public override string Description =>
            "Duplicate an element type. Params: sourceTypeId | sourceTypeName (+ class e.g. WallType/FloorType/FamilySymbol), newName, " +
            "thickness (compound structure layer width for wall/floor/roof/ceiling types; layerIndex optional), parameters {name:value} (e.g. Width, Height for doors).";
        public override string ExampleParams =>
            "{\"sourceTypeName\":\"Generic - 200mm\",\"class\":\"WallType\",\"newName\":\"Concrete 250\",\"thickness\":250}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            ElementType source;

            var sourceId = p.GetElementId("sourceTypeId");
            if (sourceId != null)
            {
                source = ElementResolver.RequireElement<ElementType>(doc, sourceId);
            }
            else
            {
                var name = p.RequireString("sourceTypeName");
                var cls = p.GetString("class");
                var collector = new FilteredElementCollector(doc).WhereElementIsElementType();
                if (!string.IsNullOrWhiteSpace(cls)) collector.OfClass(ElementQuery.ResolveClass(cls));
                source = collector.Cast<ElementType>().FirstOrDefault(t =>
                             ElementResolver.NameEquals(t.Name, name) || ElementResolver.NameEquals(ElementResolver.FullTypeName(t), name))
                         ?? throw McpException.NotFound($"Type '{name}' not found.");
            }

            var newType = source.Duplicate(p.RequireString("newName"));

            var thickness = p.GetLength("thickness");
            if (thickness.HasValue)
            {
                if (!(newType is HostObjAttributes host))
                    throw McpException.InvalidParams("'thickness' applies to wall, floor, roof and ceiling types only.");
                var cs = host.GetCompoundStructure() ?? throw McpException.InvalidParams("Type has no compound structure.");
                var layer = p.Has("layerIndex") ? p.GetInt("layerIndex", 0)
                    : cs.LayerCount == 1 ? 0
                    : cs.StructuralMaterialIndex >= 0 ? cs.StructuralMaterialIndex
                    : cs.GetFirstCoreLayerIndex();
                cs.SetLayerWidth(layer, thickness.Value);
                host.SetCompoundStructure(cs);
            }

            ParameterHelper.ApplyParameterMap(newType, p.GetObject("parameters"), ctx.Units);
            return new
            {
                typeId = newType.Id.GetIdValue(),
                elementId = newType.Id.GetIdValue(),
                name = newType.Name,
                familyName = newType.FamilyName,
                sourceTypeId = source.Id.GetIdValue()
            };
        }
    }

    /// <summary>pin_elements – Example: {"elementIds":[1,2],"pinned":true}</summary>
    public sealed class PinElementsCommand : ModelCommandBase
    {
        public override string Name => "pin_elements";
        public override string Category => "Modify";
        public override string Description => "Pin or unpin elements. Params: elementIds, pinned (default true).";
        public override string ExampleParams => "{\"elementIds\":[123456],\"pinned\":true}";

        public override object Execute(CommandContext ctx)
        {
            var pinned = ctx.Params.GetBool("pinned", true);
            var elements = ElementResolver.RequireElements(ctx.Document, ctx.Params.RequireTargetIds());
            foreach (var e in elements) e.Pinned = pinned;
            return new { count = elements.Count, pinned };
        }
    }

    /// <summary>
    /// group_elements – create a model group, or ungroup.
    /// Examples: {"action":"group","elementIds":[1,2,3],"name":"Typical Bay"}   {"action":"ungroup","elementId":99}
    /// </summary>
    public sealed class GroupElementsCommand : ModelCommandBase
    {
        public override string Name => "group_elements";
        public override string Category => "Modify";
        public override string Description => "action=group: elementIds (+ name for the group type). action=ungroup: elementId of a group (returns member ids).";
        public override string ExampleParams => "{\"action\":\"group\",\"elementIds\":[1,2,3],\"name\":\"Typical Bay\"}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var action = (ctx.Params.GetString("action", "group") ?? "group").ToLowerInvariant();

            if (action == "ungroup")
            {
                var group = ElementResolver.RequireElement<Group>(doc, ctx.Params.RequireTargetIds()[0]);
                var members = group.UngroupMembers();
                return ElementSerializer.Created(doc, members, ctx.Units);
            }

            var newGroup = doc.Create.NewGroup(ctx.Params.RequireTargetIds());
            var name = ctx.Params.GetString("name");
            if (!string.IsNullOrWhiteSpace(name)) newGroup.GroupType.Name = name;
            return ElementSerializer.Created(newGroup, ctx.Units);
        }
    }
}
