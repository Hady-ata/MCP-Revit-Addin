using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Create
{
    /// <summary>
    /// create_direct_shape – the catch-all for geometry no native element covers: a solid
    /// (box, extrusion, cylinder, sphere) stored as a DirectShape in any model category.
    ///
    /// Examples:
    ///   {"shape":"box","min":[0,0,0],"max":[1000,1000,3000],"category":"OST_GenericModel","name":"Block A"}
    ///   {"shape":"extrusion","profile":[[0,0],[2000,0],[1000,1500]],"height":500,"baseZ":0}
    ///   {"shape":"cylinder","center":[0,0,0],"radius":300,"height":3000,"category":"OST_Columns"}
    ///   {"shape":"sphere","center":[0,0,1500],"radius":500}
    /// </summary>
    public sealed class CreateDirectShapeCommand : ModelCommandBase
    {
        public override string Name => "create_direct_shape";
        public override string Category => "Create";
        public override string Description =>
            "Create free-form solid geometry as a DirectShape. shape: box (min,max) | extrusion (profile, height, baseZ) | " +
            "cylinder (center, radius, height) | sphere (center, radius). category (default OST_GenericModel), name.";
        public override string ExampleParams =>
            "{\"shape\":\"box\",\"min\":[0,0,0],\"max\":[1000,1000,3000],\"category\":\"OST_GenericModel\",\"name\":\"Block A\"}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var category = ElementResolver.ParseCategory(doc, p.GetString("category", "OST_GenericModel"));
            var categoryId = RevitCompat.ToElementId(category);
            if (!DirectShape.IsValidCategoryId(categoryId, doc))
                throw McpException.InvalidParams($"Category {category} cannot hold DirectShape elements.");

            var solid = BuildSolid(p);
            var ds = DirectShape.CreateElement(doc, categoryId);
            ds.ApplicationId = "MCP";
            ds.ApplicationDataId = Guid.NewGuid().ToString();
            ds.SetShape(new List<GeometryObject> { solid });

            var name = p.GetString("name");
            if (!string.IsNullOrWhiteSpace(name)) ds.SetName(name);
            ParameterHelper.ApplyParameterMap(ds, p.GetObject("parameters"), ctx.Units);

            return ElementSerializer.Created(ds, ctx.Units, new Dictionary<string, object>
            {
                ["volume"] = ctx.Units.VolumeFromInternal(solid.Volume)
            });
        }

        private static Solid BuildSolid(ParamReader p)
        {
            var shape = (p.GetString("shape", "box") ?? "box").ToLowerInvariant();
            switch (shape)
            {
                case "box":
                {
                    var min = p.RequireXyz("min");
                    var max = p.RequireXyz("max");
                    if (max.Z - min.Z <= 0) throw McpException.InvalidParams("max.z must be greater than min.z.");
                    var loop = CurveLoop.Create(GeometryParser.Polygon(new[]
                    {
                        new XYZ(min.X, min.Y, min.Z), new XYZ(max.X, min.Y, min.Z),
                        new XYZ(max.X, max.Y, min.Z), new XYZ(min.X, max.Y, min.Z)
                    }));
                    return GeometryCreationUtilities.CreateExtrusionGeometry(new[] { loop }, XYZ.BasisZ, max.Z - min.Z);
                }
                case "extrusion":
                {
                    p.TryGet("profile", out var profile);
                    var loop = GeometryParser.ParseCurveLoop(p, profile);
                    var baseZ = p.GetLength("baseZ");
                    if (baseZ.HasValue)
                        loop = CurveLoop.CreateViaTransform(loop, Transform.CreateTranslation(new XYZ(0, 0, baseZ.Value - loop.GetPlane().Origin.Z)));
                    var direction = p.GetDirection("direction", XYZ.BasisZ);
                    return GeometryCreationUtilities.CreateExtrusionGeometry(new[] { loop }, direction, p.RequireLength("height"));
                }
                case "cylinder":
                {
                    var center = p.RequireXyz("center");
                    var r = p.RequireLength("radius");
                    var loop = new CurveLoop();
                    loop.Append(Arc.Create(center, r, 0, Math.PI, XYZ.BasisX, XYZ.BasisY));
                    loop.Append(Arc.Create(center, r, Math.PI, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY));
                    return GeometryCreationUtilities.CreateExtrusionGeometry(new[] { loop }, XYZ.BasisZ, p.RequireLength("height"));
                }
                case "sphere":
                {
                    var c = p.RequireXyz("center");
                    var r = p.RequireLength("radius");
                    // Half-disc profile in the XZ plane, revolved 360° about the vertical axis through the centre.
                    var top = c + r * XYZ.BasisZ;
                    var bottom = c - r * XYZ.BasisZ;
                    var loop = new CurveLoop();
                    loop.Append(Arc.Create(top, bottom, c + r * XYZ.BasisX));
                    loop.Append(Line.CreateBound(bottom, top));
                    var frame = new Frame(c, XYZ.BasisX, XYZ.BasisY, XYZ.BasisZ);
                    return GeometryCreationUtilities.CreateRevolvedGeometry(frame, new[] { loop }, 0, 2 * Math.PI);
                }
                default:
                    throw McpException.InvalidParams("shape must be box, extrusion, cylinder or sphere.");
            }
        }
    }
}
