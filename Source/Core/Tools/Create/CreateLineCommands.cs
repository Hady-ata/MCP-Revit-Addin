using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Create
{
    internal static class LineHelper
    {
        public static IList<Curve> ReadCurves(ParamReader p)
        {
            if (p.Has("curves")) return p.GetArray("curves").Select(c => GeometryParser.ParseCurve(p, c)).ToList();
            if (p.Has("points"))
            {
                var pts = p.GetArray("points").Select(e => p.ParseXyz(e)).ToList();
                if (pts.Count < 2) throw McpException.InvalidParams("'points' needs at least 2 points.");
                var list = new List<Curve>();
                for (var i = 0; i < pts.Count - 1; i++) list.Add(GeometryParser.CreateLine(pts[i], pts[i + 1]));
                if (p.GetBool("closed", false)) list.Add(GeometryParser.CreateLine(pts[pts.Count - 1], pts[0]));
                return list;
            }
            return new List<Curve> { GeometryParser.ReadCurve(p) };
        }

        /// <summary>Finds a line style (subcategory of Lines) by name, e.g. "Thin Lines".</summary>
        public static GraphicsStyle FindLineStyle(Document doc, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var lines = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
            foreach (Category sub in lines.SubCategories)
                if (ElementResolver.NameEquals(sub.Name, name))
                    return sub.GetGraphicsStyle(GraphicsStyleType.Projection);
            throw McpException.NotFound($"Line style '{name}' not found.");
        }
    }

    /// <summary>
    /// create_model_line – 3D model lines (sketch plane created automatically per curve).
    /// Example: {"points":[[0,0,0],[5000,0,0],[5000,5000,0]],"lineStyle":"Medium Lines"}
    /// </summary>
    public sealed class CreateModelLineCommand : ModelCommandBase
    {
        public override string Name => "create_model_line";
        public override string Category => "Create";
        public override string Description => "Create model lines. Geometry: start+end(+mid) | curve | curves | points (polyline, closed). Optional lineStyle.";
        public override string ExampleParams => "{\"points\":[[0,0,0],[5000,0,0],[5000,5000,0]],\"lineStyle\":\"Medium Lines\"}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var style = LineHelper.FindLineStyle(doc, ctx.Params.GetString("lineStyle"));
            var ids = new List<ElementId>();
            foreach (var curve in LineHelper.ReadCurves(ctx.Params))
            {
                var plane = SketchPlane.Create(doc, GeometryParser.PlaneForCurve(curve));
                var mc = doc.Create.NewModelCurve(curve, plane);
                if (style != null) mc.LineStyle = style;
                ids.Add(mc.Id);
            }
            return ElementSerializer.Created(doc, ids, ctx.Units);
        }
    }

    /// <summary>
    /// create_detail_line – view-specific 2D lines (Z is flattened onto plan views).
    /// Example: {"viewId":789,"start":[0,0],"end":[3000,0],"lineStyle":"Thin Lines"}
    /// </summary>
    public sealed class CreateDetailLineCommand : ModelCommandBase
    {
        public override string Name => "create_detail_line";
        public override string Category => "Create";
        public override string Description => "Create detail lines in a view (viewId|viewName, default active). Geometry as create_model_line. Optional lineStyle.";
        public override string ExampleParams => "{\"start\":[0,0],\"end\":[3000,0],\"lineStyle\":\"Thin Lines\"}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var view = ElementResolver.ResolveView(ctx);
            var style = LineHelper.FindLineStyle(doc, ctx.Params.GetString("lineStyle"));
            var z = view is ViewPlan plan && plan.GenLevel != null ? plan.GenLevel.Elevation : (double?)null;

            var ids = new List<ElementId>();
            foreach (var curve in LineHelper.ReadCurves(ctx.Params))
            {
                var c = z.HasValue ? curve.CreateTransformed(Transform.CreateTranslation(new XYZ(0, 0, z.Value - curve.GetEndPoint(0).Z))) : curve;
                var dc = doc.Create.NewDetailCurve(view, c);
                if (style != null) dc.LineStyle = style;
                ids.Add(dc.Id);
            }
            return ElementSerializer.Created(doc, ids, ctx.Units);
        }
    }

    /// <summary>
    /// create_reference_plane – named reference planes.
    /// Example: {"start":[0,0,0],"end":[0,10000,0],"name":"Axis-1"}
    /// </summary>
    public sealed class CreateReferencePlaneCommand : ModelCommandBase
    {
        public override string Name => "create_reference_plane";
        public override string Category => "Create";
        public override string Description => "Create a reference plane through start/end (bubble/free ends). Optional cutVector (default [0,0,1]), viewId, name.";
        public override string ExampleParams => "{\"start\":[0,0,0],\"end\":[0,10000,0],\"name\":\"Axis-1\"}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var view = ElementResolver.ResolveView(ctx, required: true);
            var plane = doc.Create.NewReferencePlane(p.RequireXyz("start"), p.RequireXyz("end"), p.GetDirection("cutVector", XYZ.BasisZ), view);
            var name = p.GetString("name");
            if (!string.IsNullOrWhiteSpace(name)) plane.Name = name;
            return ElementSerializer.Created(plane, ctx.Units);
        }
    }
}
