using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Create
{
    /// <summary>
    /// create_text_note – text in a view.
    /// Example: {"text":"Checked by MCP","point":[0,0],"viewName":"Level 1","typeName":"2.5mm Arial"}
    /// </summary>
    public sealed class CreateTextNoteCommand : ModelCommandBase
    {
        public override string Name => "create_text_note";
        public override string Category => "Annotate";
        public override string Description => "Create a text note. Params: text, point, viewId|viewName (default active), typeId|typeName (TextNoteType), width (optional wrap width).";
        public override string ExampleParams => "{\"text\":\"Checked by MCP\",\"point\":[0,0]}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var view = ElementResolver.ResolveView(ctx);
            var type = ElementResolver.ResolveType<TextNoteType>(ctx, ElementTypeGroup.TextNoteType);
            var point = p.GetXyz("point") ?? XYZ.Zero;
            var text = p.RequireString("text");

            TextNote note;
            var width = p.GetLength("width");
            if (width.HasValue)
            {
                var options = new TextNoteOptions(type.Id) { HorizontalAlignment = HorizontalTextAlignment.Left };
                note = TextNote.Create(doc, view.Id, point, width.Value, text, options);
            }
            else
            {
                note = TextNote.Create(doc, view.Id, point, text, type.Id);
            }
            return ElementSerializer.Created(note, ctx.Units);
        }
    }

    /// <summary>
    /// create_dimension – linear dimension between elements that expose references
    /// (grids, levels, reference planes, walls (faces), family instances (center planes)).
    /// Example: {"elementIds":[111,222],"start":[0,-2000],"end":[6000,-2000],"viewName":"Level 1"}
    /// </summary>
    public sealed class CreateDimensionCommand : ModelCommandBase
    {
        public override string Name => "create_dimension";
        public override string Category => "Annotate";
        public override string Description =>
            "Create a linear dimension. Params: elementIds (2+ grids/levels/reference planes/walls/family instances), start+end (dimension line), " +
            "viewId|viewName (default active), wallFace (exterior|interior, default exterior), instanceReference (CenterLeftRight|CenterFrontBack...).";
        public override string ExampleParams => "{\"elementIds\":[111,222],\"start\":[0,-2000],\"end\":[6000,-2000]}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var view = ElementResolver.ResolveView(ctx);
            var elements = ElementResolver.RequireElements(doc, p.RequireTargetIds());
            if (elements.Count < 2) throw McpException.InvalidParams("At least two elements are required.");

            var refs = new ReferenceArray();
            foreach (var e in elements) refs.Append(ReferenceFor(e, p));

            var line = GeometryParser.CreateLine(p.RequireXyz("start"), p.RequireXyz("end"));
            var dim = doc.Create.NewDimension(view, line, refs);
            if (dim == null) throw new McpException(McpErrorCodes.RevitApiError, "Revit could not create the dimension (references not parallel?).");
            return ElementSerializer.Created(dim, ctx.Units, new Dictionary<string, object>
            {
                ["value"] = dim.Value.HasValue ? ctx.Units.FromInternal(dim.Value.Value) : (double?)null
            });
        }

        private static Reference ReferenceFor(Element e, ParamReader p)
        {
            switch (e)
            {
                case Grid _:
                case Level _:
                case ReferencePlane _:
                    return new Reference(e);
                case Wall wall:
                    var side = (p.GetString("wallFace", "exterior") ?? "exterior").ToLowerInvariant() == "interior"
                        ? ShellLayerType.Interior : ShellLayerType.Exterior;
                    return HostObjectUtils.GetSideFaces(wall, side).FirstOrDefault()
                           ?? throw McpException.NotFound($"Wall {e.Id} has no {side} face.");
                case FamilyInstance fi:
                    var type = p.GetEnum("instanceReference", FamilyInstanceReferenceType.CenterLeftRight);
                    return fi.GetReferences(type).FirstOrDefault()
                           ?? throw McpException.NotFound($"Family instance {e.Id} has no {type} reference.");
                default:
                    throw McpException.InvalidParams($"Cannot dimension to a {e.GetType().Name}.");
            }
        }
    }

    /// <summary>
    /// create_tag – tags elements by category (rooms get room tags).
    /// Example: {"elementIds":[123,456],"viewName":"Level 1","leader":false}
    /// </summary>
    public sealed class CreateTagCommand : ModelCommandBase
    {
        public override string Name => "create_tag";
        public override string Category => "Annotate";
        public override string Description =>
            "Tag elements in a view using the category's default tag. Params: elementIds, viewId|viewName (default active), " +
            "leader (bool), orientation (Horizontal|Vertical), offset ([x,y] from element center).";
        public override string ExampleParams => "{\"elementIds\":[123456],\"leader\":false}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var view = ElementResolver.ResolveView(ctx);
            var leader = p.GetBool("leader", false);
            var orientation = p.GetEnum("orientation", TagOrientation.Horizontal);
            var offset = p.GetXyz("offset") ?? XYZ.Zero;

            var ids = new List<ElementId>();
            foreach (var e in ElementResolver.RequireElements(doc, p.RequireTargetIds()))
            {
                var bb = e.get_BoundingBox(view) ?? e.get_BoundingBox(null)
                         ?? throw McpException.InvalidParams($"Element {e.Id} has no extent to tag.");
                var center = (bb.Min + bb.Max) / 2 + offset;

                if (e is Room room)
                {
                    var tag = doc.Create.NewRoomTag(new LinkElementId(room.Id), new UV(center.X, center.Y), view.Id);
                    if (tag != null) ids.Add(tag.Id);
                    continue;
                }

                var independent = IndependentTag.Create(doc, view.Id, new Reference(e), leader, TagMode.TM_ADDBY_CATEGORY, orientation, center);
                ids.Add(independent.Id);
            }
            return ElementSerializer.Created(doc, ids, ctx.Units);
        }
    }
}
