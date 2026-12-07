using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Create
{
    /// <summary>
    /// create_floor – floor (or structural slab) from a closed boundary, with optional holes.
    /// Example: {"profile":[[0,0],[6000,0],[6000,4000],[0,4000]],"levelName":"Level 1","typeName":"Generic 150mm"}
    /// Multiple loops: {"profiles":[outer,[hole1],...]}
    /// </summary>
    public sealed class CreateFloorCommand : ModelCommandBase
    {
        public override string Name => "create_floor";
        public override string Category => "Create";

        public override string Description =>
            "Create a floor. Params: profile (closed points/curves) or profiles [outer, holes...], typeId|typeName, " +
            "levelId|levelName, offset (height above level), structural (bool), parameters {name:value}.";

        public override string ExampleParams =>
            "{\"profile\":[[0,0],[6000,0],[6000,4000],[0,4000]],\"levelName\":\"Level 1\",\"offset\":0}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var type = ElementResolver.ResolveType<FloorType>(ctx, ElementTypeGroup.FloorType,
                filter: t => t.Category?.GetBuiltInCategory() == BuiltInCategory.OST_Floors);
            var level = ElementResolver.ResolveLevel(ctx);
            var loops = GeometryParser.ReadLoops(p);

            var floor = Floor.Create(doc, loops, type.Id, level.Id, p.GetBool("structural", false), null, 0.0);

            var offset = p.GetLength("offset");
            if (offset.HasValue) floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)?.Set(offset.Value);

            ParameterHelper.ApplyParameterMap(floor, p.GetObject("parameters"), ctx.Units);
            return ElementSerializer.Created(floor, ctx.Units);
        }
    }

    /// <summary>
    /// create_ceiling – ceiling from a closed boundary.
    /// Example: {"profile":{"type":"rectangle","min":[0,0],"max":[6000,4000]},"levelName":"Level 1","offset":2700}
    /// </summary>
    public sealed class CreateCeilingCommand : ModelCommandBase
    {
        public override string Name => "create_ceiling";
        public override string Category => "Create";
        public override string Description =>
            "Create a ceiling. Params: profile|profiles, typeId|typeName, levelId|levelName, offset (height above level), parameters.";
        public override string ExampleParams =>
            "{\"profile\":{\"type\":\"rectangle\",\"min\":[0,0],\"max\":[6000,4000]},\"levelName\":\"Level 1\",\"offset\":2700}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var type = ElementResolver.ResolveType<CeilingType>(ctx, ElementTypeGroup.CeilingType);
            var level = ElementResolver.ResolveLevel(ctx);

            var ceiling = Ceiling.Create(doc, GeometryParser.ReadLoops(p), type.Id, level.Id);

            var offset = p.GetLength("offset");
            if (offset.HasValue) ceiling.get_Parameter(BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM)?.Set(offset.Value);

            ParameterHelper.ApplyParameterMap(ceiling, p.GetObject("parameters"), ctx.Units);
            return ElementSerializer.Created(ceiling, ctx.Units);
        }
    }

    /// <summary>
    /// create_roof – footprint roof; every edge (or the listed edges) slopes at "slope" degrees.
    /// Example: {"profile":[[0,0],[8000,0],[8000,6000],[0,6000]],"levelName":"Roof","slope":30,"slopedEdges":[0,2]}
    /// Flat roof: omit "slope".
    /// </summary>
    public sealed class CreateRoofCommand : ModelCommandBase
    {
        public override string Name => "create_roof";
        public override string Category => "Create";
        public override string Description =>
            "Create a footprint roof. Params: profile (closed), typeId|typeName, levelId|levelName, offset (base offset), " +
            "slope (degrees, omit for flat), slopedEdges (indices of profile edges that slope; default all), overhang, parameters.";
        public override string ExampleParams =>
            "{\"profile\":[[0,0],[8000,0],[8000,6000],[0,6000]],\"levelName\":\"Level 2\",\"slope\":30,\"slopedEdges\":[0,2]}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var type = ElementResolver.ResolveType<RoofType>(ctx, ElementTypeGroup.RoofType);
            var level = ElementResolver.ResolveLevel(ctx);

            if (!p.TryGet("profile", out var profile) && !p.TryGet("points", out profile))
                throw McpException.InvalidParams("'profile' is required.");

            var curves = GeometryParser.ParseProfileCurves(p, profile)
                .Select(c => FlattenTo(c, level.Elevation)).ToList();

            var footprint = doc.Create.NewFootPrintRoof(GeometryParser.ToCurveArray(curves), level, type, out ModelCurveArray mapping);

            var slope = p.GetAngle("slope");
            var overhang = p.GetLength("overhang");
            var sloped = p.Has("slopedEdges")
                ? new HashSet<int>(p.GetArray("slopedEdges").Select(e => (int)ParamReader.ToDouble(e, "slopedEdges")))
                : null;

            var index = 0;
            foreach (ModelCurve edge in mapping)
            {
                var defines = slope.HasValue && (sloped == null || sloped.Contains(index));
                footprint.set_DefinesSlope(edge, defines);
                if (defines) footprint.set_SlopeAngle(edge, Math.Tan(slope.Value));
                if (overhang.HasValue) footprint.set_Overhang(edge, overhang.Value);
                index++;
            }

            var offset = p.GetLength("offset");
            if (offset.HasValue) footprint.get_Parameter(BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM)?.Set(offset.Value);

            ParameterHelper.ApplyParameterMap(footprint, p.GetObject("parameters"), ctx.Units);
            return ElementSerializer.Created(footprint, ctx.Units, new Dictionary<string, object> { ["edgeCount"] = index });
        }

        private static Curve FlattenTo(Curve c, double z)
        {
            var t = Transform.CreateTranslation(new XYZ(0, 0, z - c.GetEndPoint(0).Z));
            return c.CreateTransformed(t);
        }
    }

    /// <summary>
    /// create_opening – openings in walls, floors/roofs/ceilings, or vertical shafts.
    /// Examples:
    ///   {"kind":"wall","hostId":123,"distance":1500,"width":900,"sillHeight":0,"height":2100}
    ///   {"kind":"wall","hostId":123,"min":[1000,0,0],"max":[1900,0,2100]}
    ///   {"kind":"host","hostId":456,"profile":{"type":"rectangle","min":[1000,1000],"max":[2000,2000]}}
    ///   {"kind":"shaft","baseLevelName":"Level 1","topLevelName":"Level 3","profile":[[0,0],[1000,0],[1000,1000],[0,1000]]}
    /// </summary>
    public sealed class CreateOpeningCommand : ModelCommandBase
    {
        public override string Name => "create_opening";
        public override string Category => "Create";
        public override string Description =>
            "Create an opening. kind=wall: hostId + (distance along wall, width, sillHeight, height) or (min,max corner points). " +
            "kind=host: hostId (floor/roof/ceiling) + profile. kind=shaft: baseLevel*/topLevel* + profile.";
        public override string ExampleParams => "{\"kind\":\"wall\",\"hostId\":123456,\"distance\":1500,\"width\":900,\"sillHeight\":0,\"height\":2100}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var kind = (p.GetString("kind", "wall") ?? "wall").ToLowerInvariant();
            Opening opening;

            switch (kind)
            {
                case "wall":
                {
                    var wall = ElementResolver.RequireElement<Wall>(doc, p.RequireElementId("hostId"));
                    XYZ min, max;
                    if (p.Has("min"))
                    {
                        min = p.RequireXyz("min");
                        max = p.RequireXyz("max");
                    }
                    else
                    {
                        var line = (wall.Location as LocationCurve)?.Curve as Line
                                   ?? throw McpException.InvalidParams("distance/width form requires a straight wall; use min/max.");
                        var baseZ = doc.GetElement(wall.LevelId) is Level lvl ? lvl.Elevation : 0.0;
                        baseZ += wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.AsDouble() ?? 0.0;
                        var dir = line.Direction;
                        var d = p.RequireLength("distance");
                        var w = p.RequireLength("width");
                        var sill = p.GetLength("sillHeight", 0.0);
                        var h = p.RequireLength("height");
                        var start = line.GetEndPoint(0);
                        min = new XYZ(start.X, start.Y, baseZ + sill) + dir * (d - w / 2);
                        max = new XYZ(start.X, start.Y, baseZ + sill + h) + dir * (d + w / 2);
                    }
                    opening = doc.Create.NewOpening(wall, min, max);
                    break;
                }
                case "host":
                case "floor":
                case "roof":
                case "ceiling":
                {
                    var host = ElementResolver.RequireElement(doc, p.RequireElementId("hostId"));
                    p.TryGet("profile", out var profile);
                    var curves = GeometryParser.ToCurveArray(GeometryParser.ParseProfileCurves(p, profile));
                    opening = doc.Create.NewOpening(host, curves, p.GetBool("perpendicular", true));
                    break;
                }
                case "shaft":
                {
                    var bottom = ElementResolver.ResolveLevel(ctx, "baseLevel");
                    var top = ElementResolver.ResolveLevel(ctx, "topLevel");
                    p.TryGet("profile", out var profile);
                    var curves = GeometryParser.ToCurveArray(GeometryParser.ParseProfileCurves(p, profile));
                    opening = doc.Create.NewOpening(bottom, top, curves);
                    break;
                }
                default:
                    throw McpException.InvalidParams("kind must be wall, host or shaft.");
            }

            return ElementSerializer.Created(opening, ctx.Units);
        }
    }
}
