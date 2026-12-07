using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Create
{
    /// <summary>
    /// create_family_instance – the generic "place any loadable family" command.
    /// The placement method is chosen from the parameters supplied:
    ///
    ///   hostId + point                → hosted (doors, windows, wall-hosted fixtures)
    ///   hostId + face [+ point]       → face-based on a host face: top | bottom | exterior | interior
    ///   start+end | curve             → line-based (generic line-based families, beams, ...)
    ///   viewId + point                → view-specific (detail components, annotation symbols)
    ///   point (+ level)               → level-based / work-plane free (furniture, equipment, ...)
    ///
    /// Examples:
    ///   {"category":"OST_Doors","familyName":"Single-Flush","typeName":"0915 x 2134mm","hostId":123,"point":[1500,0,0]}
    ///   {"category":"OST_Furniture","typeName":"Desk","point":[2000,3000,0],"rotation":90}
    ///   {"category":"OST_LightingFixtures","hostId":456,"face":"bottom","point":[1000,1000,2700]}
    /// </summary>
    public sealed class CreateFamilyInstanceCommand : ModelCommandBase
    {
        public override string Name => "create_family_instance";
        public override string Category => "Create";

        public override string Description =>
            "Place a loadable family instance (doors, windows, furniture, fixtures, equipment, generic models, detail items...). " +
            "Type: typeId | familyName+typeName (+category to narrow, e.g. OST_Doors). Placement: point (+levelId|levelName), " +
            "hostId+point (hosted), hostId+face (top|bottom|exterior|interior, face-based), start+end (line-based), viewId+point (view-based). " +
            "Options: rotation (deg about Z), structuralType (NonStructural, Beam, Brace, Column, Footing), flipFacing, flipHand, " +
            "points:[...] to place several copies, parameters {name:value}.";

        public override string ExampleParams =>
            "{\"category\":\"OST_Doors\",\"familyName\":\"Single-Flush\",\"hostId\":123456,\"point\":[1500,0,0],\"levelName\":\"Level 1\"}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;

            var categories = p.GetStringList("category").Select(c => ElementResolver.ParseCategory(doc, c)).ToArray();
            var symbol = ElementResolver.ResolveFamilySymbol(ctx, categories);
            var structuralType = p.GetEnum("structuralType", StructuralType.NonStructural);
            var host = p.Has("hostId") ? ElementResolver.RequireElement(doc, p.RequireElementId("hostId")) : null;
            var view = p.Has("viewId") ? ElementResolver.RequireElement<View>(doc, p.RequireElementId("viewId")) : null;

            var instances = new List<FamilyInstance>();

            if (p.Has("start") || p.Has("curve"))
            {
                var level = ElementResolver.ResolveLevel(ctx);
                instances.Add(doc.Create.NewFamilyInstance(GeometryParser.ReadCurve(p), symbol, level, structuralType));
            }
            else
            {
                var points = p.Has("points")
                    ? p.GetArray("points").Select(e => p.ParseXyz(e)).ToList()
                    : new List<XYZ> { p.GetXyz("point") ?? XYZ.Zero };

                foreach (var point in points)
                    instances.Add(PlaceAtPoint(ctx, symbol, point, host, view, structuralType));
            }

            var rotation = p.GetAngle("rotation");
            var parameters = p.GetObject("parameters");
            foreach (var fi in instances)
            {
                if (rotation.HasValue && Math.Abs(rotation.Value) > 1e-9 && fi.Location is LocationPoint lp)
                    ElementTransformUtils.RotateElement(doc, fi.Id, Line.CreateUnbound(lp.Point, XYZ.BasisZ), rotation.Value);
                if (p.GetBool("flipFacing", false) && fi.CanFlipFacing) fi.flipFacing();
                if (p.GetBool("flipHand", false) && fi.CanFlipHand) fi.flipHand();
                ParameterHelper.ApplyParameterMap(fi, parameters, ctx.Units);
            }

            return ElementSerializer.Created(doc, instances.Select(i => i.Id), ctx.Units,
                new Dictionary<string, object> { ["family"] = symbol.FamilyName, ["type"] = symbol.Name });
        }

        private static FamilyInstance PlaceAtPoint(CommandContext ctx, FamilySymbol symbol, XYZ point, Element host, View view,
                                                  StructuralType structuralType)
        {
            var doc = ctx.Document;
            var face = ctx.Params.GetString("face");

            if (host != null && !string.IsNullOrWhiteSpace(face))
            {
                var reference = HostFace(host, face);
                var refDir = ctx.Params.GetDirection("referenceDirection", XYZ.BasisX);
                // Project the point on the face so the instance sits exactly on it.
                var geomFace = host.GetGeometryObjectFromReference(reference) as Face;
                var projected = geomFace?.Project(point)?.XYZPoint ?? point;
                if (geomFace is PlanarFace planar && Math.Abs(planar.FaceNormal.DotProduct(refDir)) > 0.999)
                    refDir = planar.FaceNormal.CrossProduct(XYZ.BasisZ).IsZeroLength() ? XYZ.BasisY : planar.FaceNormal.CrossProduct(XYZ.BasisZ).Normalize();
                return doc.Create.NewFamilyInstance(reference, projected, refDir, symbol);
            }

            if (host != null)
            {
                var level = ElementResolver.ResolveLevel(ctx, required: false)
                            ?? doc.GetElement(host.LevelId) as Level
                            ?? ElementResolver.ResolveLevel(ctx);
                return doc.Create.NewFamilyInstance(point, symbol, host, level, structuralType);
            }

            if (view != null)
                return doc.Create.NewFamilyInstance(point, symbol, view);

            var lvl = ElementResolver.ResolveLevel(ctx);
            return doc.Create.NewFamilyInstance(point, symbol, lvl, structuralType);
        }

        /// <summary>Picks a face reference of a host object (wall / floor / roof / ceiling).</summary>
        private static Reference HostFace(Element host, string face)
        {
            if (!(host is HostObject hostObject))
                throw McpException.InvalidParams("'face' placement requires a wall, floor, roof or ceiling host.");

            IList<Reference> refs;
            switch (face.Trim().ToLowerInvariant())
            {
                case "top": refs = HostObjectUtils.GetTopFaces(hostObject); break;
                case "bottom": refs = HostObjectUtils.GetBottomFaces(hostObject); break;
                case "exterior": refs = HostObjectUtils.GetSideFaces(hostObject, ShellLayerType.Exterior); break;
                case "interior": refs = HostObjectUtils.GetSideFaces(hostObject, ShellLayerType.Interior); break;
                default: throw McpException.InvalidParams("face must be top, bottom, exterior or interior.");
            }
            return refs.FirstOrDefault() ?? throw McpException.NotFound($"Host has no {face} face.");
        }
    }
}
