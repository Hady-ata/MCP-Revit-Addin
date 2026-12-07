using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Create
{
    /// <summary>Default dimensions used when a client omits them (internal feet).</summary>
    internal static class Defaults
    {
        public static readonly double Height = UnitUtils.ConvertToInternalUnits(3000, UnitTypeId.Millimeters);
    }

    /// <summary>
    /// create_wall – straight, arc, polyline (chain of walls) or vertical-profile walls.
    ///
    /// Examples (units default to mm):
    ///   {"start":[0,0,0],"end":[5000,0,0],"levelName":"Level 1","height":3000,"typeName":"Generic - 200mm"}
    ///   {"start":[0,0,0],"end":[5000,0,0],"mid":[2500,1000,0]}                    (arc wall)
    ///   {"points":[[0,0],[6000,0],[6000,4000],[0,4000]],"closed":true,"topLevelName":"Level 2"}
    ///   {"profile":[[0,0,0],[4000,0,0],[4000,0,3000],[0,0,4000]]}               (vertical profile)
    /// Result: {"elementId":..,"elementIds":[..],"elements":[..]}
    /// </summary>
    public sealed class CreateWallCommand : ModelCommandBase
    {
        public override string Name => "create_wall";
        public override string Category => "Create";

        public override string Description =>
            "Create walls. Geometry: start+end (+mid for arc) | curve | points (chain, closed=true to close loop) | profile (vertical profile, points in wall plane). " +
            "Options: typeId|typeName, levelId|levelName, height, baseOffset, topLevelId|topLevelName, topOffset, " +
            "locationLine (WallCenterline, CoreCenterline, FinishFaceExterior, FinishFaceInterior, CoreExterior, CoreInterior), " +
            "flip, structural, parameters {name:value}.";

        public override string ExampleParams =>
            "{\"start\":[0,0,0],\"end\":[5000,0,0],\"levelName\":\"Level 1\",\"height\":3000,\"typeName\":\"Generic - 200mm\"}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var wallType = ElementResolver.ResolveType<WallType>(ctx, ElementTypeGroup.WallType);
            var level = ElementResolver.ResolveLevel(ctx);
            var topLevel = ElementResolver.ResolveLevel(ctx, "topLevel", required: false);
            var height = p.GetLength("height", Defaults.Height);
            var baseOffset = p.GetLength("baseOffset", 0.0);
            var flip = p.GetBool("flip", false);
            var structural = p.GetBool("structural", false);

            var walls = new List<Wall>();

            if (p.Has("profile"))
            {
                // Vertical profile wall: closed loop lying in a vertical plane.
                p.TryGet("profile", out var profileJson);
                var curves = GeometryParser.ParseProfileCurves(p, profileJson);
                walls.Add(Wall.Create(doc, curves, wallType.Id, level.Id, structural));
            }
            else if (p.Has("points"))
            {
                var pts = p.GetArray("points").Select(e => p.ParseXyz(e)).ToList();
                if (pts.Count < 2) throw McpException.InvalidParams("'points' needs at least 2 points.");
                var count = p.GetBool("closed", false) ? pts.Count : pts.Count - 1;
                for (var i = 0; i < count; i++)
                {
                    var line = GeometryParser.CreateLine(Flatten(pts[i], level), Flatten(pts[(i + 1) % pts.Count], level));
                    walls.Add(Wall.Create(doc, line, wallType.Id, level.Id, height, baseOffset, flip, structural));
                }
            }
            else
            {
                var curve = GeometryParser.ReadCurve(p);
                walls.Add(Wall.Create(doc, curve, wallType.Id, level.Id, height, baseOffset, flip, structural));
            }

            var locationLine = p.GetString("locationLine");
            var parameters = p.GetObject("parameters");

            foreach (var wall in walls)
            {
                if (topLevel != null)
                {
                    wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)?.Set(topLevel.Id);
                    wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET)?.Set(p.GetLength("topOffset", 0.0));
                }

                if (!string.IsNullOrWhiteSpace(locationLine))
                    wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)?.Set((int)p.GetEnum("locationLine", WallLocationLine.WallCenterline));

                ParameterHelper.ApplyParameterMap(wall, parameters, ctx.Units);
            }

            return ElementSerializer.Created(doc, walls.Select(w => w.Id), ctx.Units,
                new Dictionary<string, object> { ["wallType"] = wallType.Name, ["level"] = level.Name });
        }

        /// <summary>Wall location lines are placed at the level; Z of input points is ignored.</summary>
        private static XYZ Flatten(XYZ p, Level level) => new XYZ(p.X, p.Y, level.Elevation);
    }
}
