using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using MCP.Core.Compat;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Create
{
    /// <summary>
    /// create_level – new level, optionally with floor / ceiling plan views.
    /// Example: {"elevation":3000,"name":"Level 2","createFloorPlan":true}
    /// </summary>
    public sealed class CreateLevelCommand : ModelCommandBase
    {
        public override string Name => "create_level";
        public override string Category => "Create";
        public override string Description =>
            "Create a level. Params: elevation (required), name, createFloorPlan (default true), createCeilingPlan (default false).";
        public override string ExampleParams => "{\"elevation\":3000,\"name\":\"Level 2\",\"createFloorPlan\":true}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var level = Level.Create(doc, p.RequireLength("elevation"));
            var name = p.GetString("name");
            if (!string.IsNullOrWhiteSpace(name)) level.Name = name;

            var views = new List<object>();
            if (p.GetBool("createFloorPlan", true))
            {
                var plan = ViewPlan.Create(doc, ElementResolver.ResolveViewFamilyType(doc, ViewFamily.FloorPlan).Id, level.Id);
                views.Add(new { id = plan.Id.GetIdValue(), name = plan.Name, viewType = "FloorPlan" });
            }
            if (p.GetBool("createCeilingPlan", false))
            {
                var rcp = ViewPlan.Create(doc, ElementResolver.ResolveViewFamilyType(doc, ViewFamily.CeilingPlan).Id, level.Id);
                views.Add(new { id = rcp.Id.GetIdValue(), name = rcp.Name, viewType = "CeilingPlan" });
            }

            return ElementSerializer.Created(level, ctx.Units, new Dictionary<string, object> { ["views"] = views });
        }
    }

    /// <summary>
    /// create_grid – straight or arc grid lines; several at once with "grids".
    /// Example: {"grids":[{"start":[0,-1000],"end":[0,20000],"name":"A"},{"start":[6000,-1000],"end":[6000,20000],"name":"B"}]}
    /// </summary>
    public sealed class CreateGridCommand : ModelCommandBase
    {
        public override string Name => "create_grid";
        public override string Category => "Create";
        public override string Description =>
            "Create grids. Params: start+end (+mid for arc) and name, or grids:[{start,end,mid?,name}]. Optional typeName (GridType).";
        public override string ExampleParams =>
            "{\"grids\":[{\"start\":[0,-1000],\"end\":[0,20000],\"name\":\"A\"},{\"start\":[6000,-1000],\"end\":[6000,20000],\"name\":\"B\"}]}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var specs = p.Has("grids") ? p.GetArray("grids").Select(p.For).ToList() : new List<ParamReader> { p };
            var gridType = p.Has("typeName") || p.Has("typeId") ? ElementResolver.ResolveType<GridType>(ctx) : null;

            var ids = new List<ElementId>();
            foreach (var s in specs)
            {
                var curve = GeometryParser.ReadCurve(s);
                var grid = curve is Arc arc ? Grid.Create(doc, arc) : Grid.Create(doc, (Line)curve);
                var name = s.GetString("name");
                if (!string.IsNullOrWhiteSpace(name)) grid.Name = name;
                if (gridType != null) grid.ChangeTypeId(gridType.Id);
                ids.Add(grid.Id);
            }
            return ElementSerializer.Created(doc, ids, ctx.Units);
        }
    }

    /// <summary>
    /// create_room – place a room at a point, or auto-place rooms in every enclosed region of a level.
    /// Examples:
    ///   {"point":[3000,2000],"levelName":"Level 1","name":"Office","number":"101","tagViewId":789}
    ///   {"mode":"auto","levelName":"Level 1"}
    /// </summary>
    public sealed class CreateRoomCommand : ModelCommandBase
    {
        public override string Name => "create_room";
        public override string Category => "Create";
        public override string Description =>
            "Create rooms. mode=point (default): point + level, name, number, tagViewId (plan view to tag in). " +
            "mode=auto: places rooms in all empty enclosed regions of the level.";
        public override string ExampleParams => "{\"point\":[3000,2000],\"levelName\":\"Level 1\",\"name\":\"Office\",\"number\":\"101\"}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var level = ElementResolver.ResolveLevel(ctx);

            if ((p.GetString("mode", "point") ?? "point").ToLowerInvariant() == "auto")
            {
                var created = doc.Create.NewRooms2(level);
                return ElementSerializer.Created(doc, created, ctx.Units);
            }

            var pt = p.RequireXyz("point");
            var room = doc.Create.NewRoom(level, new UV(pt.X, pt.Y));
            if (room == null) throw new McpException(McpErrorCodes.RevitApiError, "Revit could not create a room at that point.");

            var name = p.GetString("name");
            var number = p.GetString("number");
            if (!string.IsNullOrWhiteSpace(name)) room.Name = name;
            if (!string.IsNullOrWhiteSpace(number)) room.Number = number;
            ParameterHelper.ApplyParameterMap(room, p.GetObject("parameters"), ctx.Units);

            var extra = new Dictionary<string, object>();
            var tagView = p.GetElementId("tagViewId");
            if (tagView != null)
            {
                var tag = doc.Create.NewRoomTag(new LinkElementId(room.Id), new UV(pt.X, pt.Y), tagView);
                extra["tagId"] = tag?.Id.GetIdValue();
            }

            doc.Regenerate();
            extra["area"] = ctx.Units.AreaFromInternal(room.Area);
            extra["enclosed"] = room.Area > 0;
            return ElementSerializer.Created(room, ctx.Units, extra);
        }
    }
}
