using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Modify
{
    /// <summary>move_elements – translate. Example: {"elementIds":[1,2],"vector":[1000,0,0]}</summary>
    public sealed class MoveElementsCommand : ModelCommandBase
    {
        public override string Name => "move_elements";
        public override string Category => "Modify";
        public override string Description => "Move elements by a vector. Params: elementIds|elementId, vector [dx,dy,dz].";
        public override string ExampleParams => "{\"elementIds\":[123456],\"vector\":[1000,0,0]}";

        public override object Execute(CommandContext ctx)
        {
            var ids = ctx.Params.RequireTargetIds();
            ElementTransformUtils.MoveElements(ctx.Document, ids, ctx.Params.RequireXyz("vector"));
            return ElementSerializer.Created(ctx.Document, ids, ctx.Units);
        }
    }

    /// <summary>
    /// copy_elements – copies, optionally repeated N times along the vector.
    /// Example: {"elementIds":[1],"vector":[0,3000,0],"count":4}
    /// </summary>
    public sealed class CopyElementsCommand : ModelCommandBase
    {
        public override string Name => "copy_elements";
        public override string Category => "Modify";
        public override string Description => "Copy elements by a vector. Params: elementIds, vector, count (number of copies, default 1, each offset by vector).";
        public override string ExampleParams => "{\"elementIds\":[123456],\"vector\":[0,3000,0],\"count\":3}";

        public override object Execute(CommandContext ctx)
        {
            var ids = ctx.Params.RequireTargetIds();
            var vector = ctx.Params.RequireXyz("vector");
            var count = System.Math.Max(1, ctx.Params.GetInt("count", 1));
            var created = new List<ElementId>();
            for (var i = 1; i <= count; i++)
                created.AddRange(ElementTransformUtils.CopyElements(ctx.Document, ids, vector * i));
            return ElementSerializer.Created(ctx.Document, created, ctx.Units);
        }
    }

    /// <summary>
    /// rotate_elements – about a vertical axis (or a given axis).
    /// Example: {"elementIds":[1],"angle":90,"center":[0,0,0]}
    /// </summary>
    public sealed class RotateElementsCommand : ModelCommandBase
    {
        public override string Name => "rotate_elements";
        public override string Category => "Modify";
        public override string Description =>
            "Rotate elements. Params: elementIds, angle (degrees, CCW), center (point on axis; default = combined bounding-box centre), axis (direction, default [0,0,1]).";
        public override string ExampleParams => "{\"elementIds\":[123456],\"angle\":90}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var ids = ctx.Params.RequireTargetIds();
            var center = ctx.Params.GetXyz("center") ?? Center(doc, ids);
            var axis = Line.CreateUnbound(center, ctx.Params.GetDirection("axis", XYZ.BasisZ));
            var angle = ctx.Params.GetAngle("angle") ?? throw McpException.InvalidParams("'angle' (degrees) is required.");
            ElementTransformUtils.RotateElements(doc, ids, axis, angle);
            return ElementSerializer.Created(doc, ids, ctx.Units);
        }

        internal static XYZ Center(Document doc, IEnumerable<ElementId> ids)
        {
            var boxes = ids.Select(doc.GetElement).Select(e => e?.get_BoundingBox(null)).Where(b => b != null).ToList();
            if (boxes.Count == 0) throw McpException.InvalidParams("Cannot compute centre; pass 'center'.");
            var min = new XYZ(boxes.Min(b => b.Min.X), boxes.Min(b => b.Min.Y), boxes.Min(b => b.Min.Z));
            var max = new XYZ(boxes.Max(b => b.Max.X), boxes.Max(b => b.Max.Y), boxes.Max(b => b.Max.Z));
            return (min + max) / 2;
        }
    }

    /// <summary>
    /// mirror_elements – mirror about a plane (vertical plane through a line by default).
    /// Example: {"elementIds":[1],"start":[0,0],"end":[0,1000],"copy":true}
    /// </summary>
    public sealed class MirrorElementsCommand : ModelCommandBase
    {
        public override string Name => "mirror_elements";
        public override string Category => "Modify";
        public override string Description =>
            "Mirror elements. Plane given by start+end (vertical plane through that line) or origin+normal. copy (default true) keeps originals.";
        public override string ExampleParams => "{\"elementIds\":[123456],\"start\":[0,0],\"end\":[0,1000],\"copy\":true}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var ids = p.RequireTargetIds();

            Plane plane;
            if (p.Has("normal"))
            {
                plane = Plane.CreateByNormalAndOrigin(p.GetDirection("normal", XYZ.BasisX), p.GetXyz("origin") ?? XYZ.Zero);
            }
            else
            {
                var a = p.RequireXyz("start");
                var b = p.RequireXyz("end");
                var dir = new XYZ(b.X - a.X, b.Y - a.Y, 0);
                if (dir.IsZeroLength()) throw McpException.InvalidParams("start and end must differ in plan.");
                plane = Plane.CreateByNormalAndOrigin(dir.Normalize().CrossProduct(XYZ.BasisZ), a);
            }

            var copy = p.GetBool("copy", true);
            var before = new HashSet<long>(new FilteredElementCollector(doc).WhereElementIsNotElementType().ToElementIds().Select(i => i.GetIdValue()));
            ElementTransformUtils.MirrorElements(doc, ids, plane, copy);

            if (!copy) return ElementSerializer.Created(doc, ids, ctx.Units);

            doc.Regenerate();
            var created = new FilteredElementCollector(doc).WhereElementIsNotElementType().ToElementIds()
                .Where(i => !before.Contains(i.GetIdValue())).ToList();
            return ElementSerializer.Created(doc, created, ctx.Units);
        }
    }

    /// <summary>
    /// array_elements – linear or radial arrays (associative group array or plain copies).
    /// Examples:
    ///   {"elementIds":[1],"kind":"linear","count":5,"vector":[3000,0,0]}
    ///   {"elementIds":[1],"kind":"radial","count":8,"angle":360,"center":[0,0,0],"associative":false}
    /// </summary>
    public sealed class ArrayElementsCommand : ModelCommandBase
    {
        public override string Name => "array_elements";
        public override string Category => "Modify";
        public override string Description =>
            "Array elements. kind=linear: count, vector (spacing between members). kind=radial: count, angle (total sweep, deg), center. " +
            "associative (default false = independent copies), viewId (needed for some view-specific elements).";
        public override string ExampleParams => "{\"elementIds\":[123456],\"kind\":\"linear\",\"count\":5,\"vector\":[3000,0,0]}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var ids = p.RequireTargetIds();
            var count = p.GetInt("count", 2);
            if (count < 2) throw McpException.InvalidParams("count must be at least 2.");
            var view = ElementResolver.ResolveView(ctx, required: false) ?? ctx.UIDocument?.ActiveView;
            var associative = p.GetBool("associative", false);
            var kind = (p.GetString("kind", "linear") ?? "linear").ToLowerInvariant();

            if (kind == "radial")
            {
                var center = p.GetXyz("center") ?? RotateElementsCommand.Center(doc, ids);
                var axis = Line.CreateBound(center, center + XYZ.BasisZ);
                var sweep = p.GetAngle("angle") ?? 2 * System.Math.PI;
                // For a full circle the last member would overlap the first: divide by count, else by count-1.
                var step = System.Math.Abs(sweep - 2 * System.Math.PI) < 1e-6 ? sweep / count : sweep / (count - 1);

                if (associative)
                {
                    var array = RadialArray.Create(doc, view, ids, count, axis, step * (count - 1), ArrayAnchorMember.Last);
                    return ElementSerializer.Created(array, ctx.Units);
                }
                var copies = new List<ElementId>();
                for (var i = 1; i < count; i++)
                {
                    var copy = ElementTransformUtils.CopyElements(doc, ids, XYZ.Zero);
                    ElementTransformUtils.RotateElements(doc, copy, Line.CreateUnbound(center, XYZ.BasisZ), step * i);
                    copies.AddRange(copy);
                }
                return ElementSerializer.Created(doc, copies, ctx.Units);
            }

            var vector = p.RequireXyz("vector");
            if (associative)
            {
                var array = LinearArray.Create(doc, view, ids, count, vector, ArrayAnchorMember.Second);
                return ElementSerializer.Created(array, ctx.Units);
            }
            var created = LinearArray.ArrayElementsWithoutAssociation(doc, view, ids, count, vector, ArrayAnchorMember.Second);
            return ElementSerializer.Created(doc, created, ctx.Units);
        }
    }
}
