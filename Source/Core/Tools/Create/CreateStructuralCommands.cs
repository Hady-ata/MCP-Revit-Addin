using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using MCP.Core.Compat;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Create
{
    /// <summary>
    /// create_column – architectural or structural columns at one or many points.
    /// Example: {"points":[[0,0],[6000,0],[6000,6000]],"baseLevelName":"Level 1","topLevelName":"Level 2","structural":true}
    /// </summary>
    public sealed class CreateColumnCommand : ModelCommandBase
    {
        public override string Name => "create_column";
        public override string Category => "Create";
        public override string Description =>
            "Create columns. Params: point | points, structural (default true → OST_StructuralColumns, false → OST_Columns), " +
            "typeId | familyName/typeName, baseLevelId|baseLevelName (or levelName), baseOffset, topLevelId|topLevelName, topOffset, " +
            "height (used when no top level), rotation (deg), parameters.";
        public override string ExampleParams =>
            "{\"points\":[[0,0],[6000,0]],\"baseLevelName\":\"Level 1\",\"topLevelName\":\"Level 2\",\"structural\":true}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var structural = p.GetBool("structural", true);
            var symbol = ElementResolver.ResolveFamilySymbol(ctx, structural ? BuiltInCategory.OST_StructuralColumns : BuiltInCategory.OST_Columns);

            var baseLevel = ElementResolver.ResolveLevel(ctx, "baseLevel", required: false) ?? ElementResolver.ResolveLevel(ctx);
            var topLevel = ElementResolver.ResolveLevel(ctx, "topLevel", required: false);
            var points = p.Has("points") ? p.GetArray("points").Select(e => p.ParseXyz(e)).ToList() : new List<XYZ> { p.RequireXyz("point") };
            var rotation = p.GetAngle("rotation");

            var ids = new List<ElementId>();
            foreach (var pt in points)
            {
                var location = new XYZ(pt.X, pt.Y, baseLevel.Elevation);
                var column = doc.Create.NewFamilyInstance(location, symbol, baseLevel,
                    structural ? StructuralType.Column : StructuralType.NonStructural);

                column.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM)?.Set(baseLevel.Id);
                column.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM)?.Set(p.GetLength("baseOffset", 0.0));

                if (topLevel != null)
                {
                    column.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM)?.Set(topLevel.Id);
                    column.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM)?.Set(p.GetLength("topOffset", 0.0));
                }
                else
                {
                    column.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM)?.Set(baseLevel.Id);
                    column.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM)?.Set(p.GetLength("height", Defaults.Height));
                }

                if (rotation.HasValue)
                    ElementTransformUtils.RotateElement(doc, column.Id, Line.CreateUnbound(location, XYZ.BasisZ), rotation.Value);

                ParameterHelper.ApplyParameterMap(column, p.GetObject("parameters"), ctx.Units);
                ids.Add(column.Id);
            }

            return ElementSerializer.Created(doc, ids, ctx.Units);
        }
    }

    /// <summary>
    /// create_beam – structural framing (beams / braces) along one or many lines.
    /// Example: {"start":[0,0,3000],"end":[6000,0,3000],"levelName":"Level 2","familyName":"W Shapes","typeName":"W12X26"}
    /// </summary>
    public sealed class CreateBeamCommand : ModelCommandBase
    {
        public override string Name => "create_beam";
        public override string Category => "Create";
        public override string Description =>
            "Create structural framing. Params: start+end (+mid for curved) | curve | curves:[...], kind (beam|brace), " +
            "typeId | familyName/typeName, levelId|levelName (reference level), zJustification (Top, Center, Origin, Bottom), parameters.";
        public override string ExampleParams =>
            "{\"start\":[0,0,3000],\"end\":[6000,0,3000],\"levelName\":\"Level 2\"}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var symbol = ElementResolver.ResolveFamilySymbol(ctx, BuiltInCategory.OST_StructuralFraming);
            var level = ElementResolver.ResolveLevel(ctx);
            var kind = (p.GetString("kind", "beam") ?? "beam").ToLowerInvariant() == "brace" ? StructuralType.Brace : StructuralType.Beam;

            var curves = p.Has("curves")
                ? p.GetArray("curves").Select(c => GeometryParser.ParseCurve(p, c)).ToList()
                : new List<Curve> { GeometryParser.ReadCurve(p) };

            var ids = new List<ElementId>();
            foreach (var curve in curves)
            {
                var beam = doc.Create.NewFamilyInstance(curve, symbol, level, kind);
                if (p.Has("zJustification"))
                    beam.get_Parameter(BuiltInParameter.Z_JUSTIFICATION)?.Set((int)p.GetEnum("zJustification", ZJustification.Top));
                ParameterHelper.ApplyParameterMap(beam, p.GetObject("parameters"), ctx.Units);
                ids.Add(beam.Id);
            }
            return ElementSerializer.Created(doc, ids, ctx.Units);
        }
    }

    /// <summary>
    /// create_foundation – isolated footings, wall foundations or foundation slabs.
    /// Examples:
    ///   {"kind":"isolated","points":[[0,0],[6000,0]],"levelName":"Level 1"}
    ///   {"kind":"wall","wallIds":[123,456],"typeName":"Bearing Footing - 900 x 300"}
    ///   {"kind":"slab","profile":[[0,0],[10000,0],[10000,8000],[0,8000]],"levelName":"Level 1"}
    /// </summary>
    public sealed class CreateFoundationCommand : ModelCommandBase
    {
        public override string Name => "create_foundation";
        public override string Category => "Create";
        public override string Description =>
            "Create foundations. kind=isolated: point|points + level + family type (OST_StructuralFoundation). " +
            "kind=wall: wallIds (+ typeId|typeName of WallFoundationType). kind=slab: profile + level + typeName (foundation slab floor type).";
        public override string ExampleParams => "{\"kind\":\"wall\",\"wallIds\":[123456]}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var kind = (p.GetString("kind", "isolated") ?? "isolated").ToLowerInvariant();
            var ids = new List<ElementId>();

            switch (kind)
            {
                case "isolated":
                {
                    var symbol = ElementResolver.ResolveFamilySymbol(ctx, BuiltInCategory.OST_StructuralFoundation);
                    var level = ElementResolver.ResolveLevel(ctx);
                    var points = p.Has("points") ? p.GetArray("points").Select(e => p.ParseXyz(e)).ToList() : new List<XYZ> { p.RequireXyz("point") };
                    foreach (var pt in points)
                        ids.Add(doc.Create.NewFamilyInstance(new XYZ(pt.X, pt.Y, level.Elevation), symbol, level, StructuralType.Footing).Id);
                    break;
                }
                case "wall":
                {
                    var type = ElementResolver.ResolveType<WallFoundationType>(ctx);
                    foreach (var wallId in p.RequireTargetIds("wallIds", "wallId"))
                    {
                        ElementResolver.RequireElement<Wall>(doc, wallId);
                        ids.Add(WallFoundation.Create(doc, type.Id, wallId).Id);
                    }
                    break;
                }
                case "slab":
                {
                    var type = ElementResolver.ResolveType<FloorType>(ctx,
                        filter: t => t.Category?.GetBuiltInCategory() == BuiltInCategory.OST_StructuralFoundation);
                    var level = ElementResolver.ResolveLevel(ctx);
                    ids.Add(Floor.Create(doc, GeometryParser.ReadLoops(p), type.Id, level.Id, true, null, 0.0).Id);
                    break;
                }
                default:
                    throw McpException.InvalidParams("kind must be isolated, wall or slab.");
            }

            foreach (var id in ids) ParameterHelper.ApplyParameterMap(doc.GetElement(id), p.GetObject("parameters"), ctx.Units);
            return ElementSerializer.Created(doc, ids, ctx.Units);
        }
    }
}
