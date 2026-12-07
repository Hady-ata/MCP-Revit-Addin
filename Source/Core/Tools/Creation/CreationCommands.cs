using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using MCP.Core.Compat;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Creation
{
    // Tools that add elements. Each call is one transaction, so one Undo step. Coordinates are mm.
    // Result keys follow docs/reference and differ from tool to tool on purpose.

    internal static class CreationSupport
    {
        public const string Category = "Create";

        public static List<JsonElement> RequireItems(CommandContext context, string name)
        {
            var items = context.Params.GetArray(name)?.ToList();
            if (items == null || items.Count == 0) throw McpException.InvalidParams($"'{name}' must be an array with at least one item.");
            return items;
        }

        public static FamilySymbol FindSymbol(Document doc, string familyName, string typeName)
        {
            var symbols = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                .Where(s => ToolSupport.Same(s.FamilyName, familyName)).ToList();
            if (symbols.Count == 0)
                throw McpException.NotFound($"Family '{familyName}' not found. List the families with get_all_families.");

            if (string.IsNullOrWhiteSpace(typeName)) return symbols[0];
            return symbols.FirstOrDefault(s => ToolSupport.Same(s.Name, typeName))
                   ?? throw McpException.NotFound($"Family '{familyName}' has no type '{typeName}'. Types: {string.Join(", ", symbols.Select(s => s.Name))}.");
        }

        /// <summary>The level a view works on: its own for a plan, else the lowest level of the model.</summary>
        public static Level LevelOf(Document doc, View view) =>
            view.GenLevel ?? new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).FirstOrDefault();

        /// <summary>Drops a point onto the plane a view draws in, so a detail element can be created from it.</summary>
        public static XYZ OnViewPlane(View view, XYZ point)
        {
            var normal = view.ViewDirection;
            return point - normal.DotProduct(point - view.Origin) * normal;
        }
    }

    public sealed class CreateWallsCommand : ModelCommandBase
    {
        public override string Name => "create_walls";
        public override string Category => CreationSupport.Category;

        public override string Description =>
            "Creates several straight walls in one step. wallTypeName and levelName are matched without regard to case " +
            "(list wall types with get_all_family_types, category 'Walls'). 'walls' is an array of " +
            "{ start: {x, y, z}, end: {x, y, z} } in mm; z is ignored, the walls stand on the level. height is the wall " +
            "height in mm (default 3000), baseOffset the offset above the level in mm (default 0), structural makes them " +
            "structural walls. Example walls: [{\"start\":{\"x\":0,\"y\":0,\"z\":0},\"end\":{\"x\":5000,\"y\":0,\"z\":0}}].";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("wallTypeName", "Wall type name.", required: true)
            .String("levelName", "Level the walls stand on.", required: true)
            .ArrayOf("walls", "Array of { start: {x, y, z}, end: {x, y, z} } in mm.", null, required: true)
            .Number("height", "Wall height in mm (default 3000).", false, 3000)
            .Number("baseOffset", "Offset of the wall base above the level in mm (default 0).", false, 0)
            .Boolean("structural", "Create structural walls. Default false.", false, false)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var typeName = context.Params.RequireString("wallTypeName");
            var levelName = context.Params.RequireString("levelName");
            var type = ToolSupport.FindType<WallType>(doc, typeName, "Wall type");
            var level = ToolSupport.FindLevel(doc, levelName);
            var height = context.Params.GetDouble("height", 3000);
            var baseOffset = context.Params.GetDouble("baseOffset", 0);
            var structural = context.Params.GetBool("structural", false);
            if (height <= 0) throw McpException.InvalidParams("'height' must be above zero.");

            var ids = new List<long>();
            var index = 0;
            foreach (var item in CreationSupport.RequireItems(context, "walls"))
            {
                var what = $"walls[{index++}]";
                var start = ToolSupport.Point(item, "start", what);
                var end = ToolSupport.Point(item, "end", what);
                var a = new XYZ(start.X, start.Y, level.Elevation);
                var b = new XYZ(end.X, end.Y, level.Elevation);
                if (a.DistanceTo(b) < doc.Application.ShortCurveTolerance)
                    throw McpException.InvalidParams($"{what}: start and end are the same point.");

                var wall = Wall.Create(doc, Line.CreateBound(a, b), type.Id, level.Id, Metric.FromMm(height), Metric.FromMm(baseOffset), false, structural);
                ids.Add(wall.Id.GetIdValue());
            }

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["wallType"] = typeName,
                ["level"] = levelName,
                ["height_mm"] = height,
                ["walls_created"] = ids.Count,
                ["wall_element_ids"] = ids
            };
        }
    }

    public sealed class CreateFloorCommand : ModelCommandBase
    {
        public override string Name => "create_floor";
        public override string Category => CreationSupport.Category;

        public override string Description =>
            "Creates one floor from a closed boundary. 'points' is an array of {x, y} in mm in order around the outline, at " +
            "least three; the loop is closed for you. 'offset' is the height above the level in mm. floorTypeName and " +
            "levelName are matched without regard to case (list floor types with get_all_family_types, category 'Floors').";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("floorTypeName", "Floor type name.", required: true)
            .String("levelName", "Level name.", required: true)
            .ArrayOf("points", "Boundary points {x, y} in mm, in order.", null, required: true)
            .Number("offset", "Offset above the level in mm (default 0).", false, 0)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var type = ToolSupport.FindType<FloorType>(doc, context.Params.RequireString("floorTypeName"), "Floor type");
            var level = ToolSupport.FindLevel(doc, context.Params.RequireString("levelName"));
            var offset = context.Params.GetDouble("offset", 0);

            var points = CreationSupport.RequireItems(context, "points")
                .Select((p, i) => ToolSupport.Point(p, $"points[{i}]"))
                .Select(p => new XYZ(p.X, p.Y, level.Elevation)).ToList();
            var floor = Floors.Create(doc, type, level, new[] { points }, offset);

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["floorId"] = floor.Id.GetIdValue(),
                ["floorType"] = type.Name,
                ["level"] = level.Name,
                ["pointCount"] = points.Count,
                ["offset_mm"] = offset
            };
        }
    }

    /// <summary>Floor creation shared by create_floor and create_floor_from_rooms.</summary>
    internal static class Floors
    {
        /// <param name="loops">The outer boundary first, then any openings. Each loop is closed here.</param>
        public static Floor Create(Document doc, FloorType type, Level level, IEnumerable<IList<XYZ>> loops, double offsetMm)
        {
            var tolerance = doc.Application.ShortCurveTolerance;
            var curveLoops = new List<CurveLoop>();

            foreach (var raw in loops)
            {
                // Drop repeated points, including a last point that repeats the first.
                var points = new List<XYZ>();
                foreach (var p in raw)
                    if (points.Count == 0 || points[points.Count - 1].DistanceTo(p) > tolerance) points.Add(p);
                if (points.Count > 1 && points[0].DistanceTo(points[points.Count - 1]) <= tolerance) points.RemoveAt(points.Count - 1);
                if (points.Count < 3) throw McpException.InvalidParams("A floor boundary needs at least three different points.");

                var loop = new CurveLoop();
                for (var i = 0; i < points.Count; i++)
                    loop.Append(Line.CreateBound(points[i], points[(i + 1) % points.Count]));
                curveLoops.Add(loop);
            }

            var floor = Floor.Create(doc, curveLoops, type.Id, level.Id);
            if (Math.Abs(offsetMm) > 1e-9)
                floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)?.Set(Metric.FromMm(offsetMm));
            return floor;
        }
    }

    public sealed class CreateFloorFromRoomsCommand : ModelCommandBase
    {
        public override string Name => "create_floor_from_rooms";
        public override string Category => CreationSupport.Category;

        public override string Description =>
            "Creates one floor per room from the room's boundary, on the room's level. Inner boundary loops, such as a column " +
            "inside the room, become openings. All arguments are optional. floorTypeName: floor type to use; without it a type " +
            "whose name contains 'Generic' is used, else the first floor type. offsetMm: height above the room's level in mm. " +
            "roomIds: the rooms to use. selectedOnly: use the rooms selected in Revit. With neither, every placed room is used. " +
            "A room whose boundary cannot be turned into a floor is reported in skippedRooms.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("floorTypeName", "Floor type name. Default: a type containing 'Generic', else the first floor type.")
            .Number("offsetMm", "Offset above the room's level in mm (default 0).", false, 0)
            .Boolean("selectedOnly", "Use only the rooms selected in Revit. Default false.", false, false)
            .Array("roomIds", "Room element ids to use. Overrides selectedOnly.", "integer")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var typeName = context.Params.GetString("floorTypeName");
            var offset = context.Params.GetDouble("offsetMm", 0);

            FloorType type;
            if (!string.IsNullOrWhiteSpace(typeName)) type = ToolSupport.FindType<FloorType>(doc, typeName, "Floor type");
            else
            {
                var types = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>()
                    .Where(t => t.Category != null && t.Category.GetBuiltInCategory() == BuiltInCategory.OST_Floors).ToList();
                type = types.FirstOrDefault(t => t.Name.IndexOf("Generic", StringComparison.OrdinalIgnoreCase) >= 0) ?? types.FirstOrDefault()
                       ?? throw McpException.NotFound("The model has no floor types.");
            }

            var rooms = Rooms(context).Where(r => r.Area > 0).ToList();
            var created = new List<Dictionary<string, object>>();
            var skipped = new List<Dictionary<string, object>>();
            var options = new SpatialElementBoundaryOptions();

            foreach (var room in rooms)
            {
                var label = $"{room.Number} - {room.Name}";
                try
                {
                    var level = room.Level ?? throw new InvalidOperationException("The room has no level.");
                    var loops = room.GetBoundarySegments(options)
                        .Select(loop => (IList<XYZ>)loop.SelectMany(segment => segment.GetCurve().Tessellate().Skip(1))
                            .Select(p => new XYZ(p.X, p.Y, level.Elevation)).ToList())
                        .Where(loop => loop.Count >= 3)
                        .OrderByDescending(Area) // the outer boundary encloses the most
                        .ToList();
                    if (loops.Count == 0) throw new InvalidOperationException("The room has no closed boundary.");

                    using (var step = new SubTransaction(doc))
                    {
                        step.Start();
                        try
                        {
                            var floor = Floors.Create(doc, type, level, loops, offset);
                            step.Commit();
                            created.Add(new Dictionary<string, object>
                            {
                                ["roomId"] = room.Id.GetIdValue(), ["roomName"] = label, ["floorId"] = floor.Id.GetIdValue()
                            });
                        }
                        catch
                        {
                            step.RollBack();
                            throw;
                        }
                    }
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is InvalidOperationException || ex is McpException)
                {
                    skipped.Add(new Dictionary<string, object>
                    {
                        ["roomId"] = room.Id.GetIdValue(), ["roomName"] = label, ["reason"] = ex.Message
                    });
                }
            }

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["floorType"] = type.Name,
                ["offset_mm"] = offset,
                ["roomsFound"] = rooms.Count,
                ["created"] = created.Count,
                ["skipped"] = skipped.Count,
                ["createdFloors"] = created,
                ["skippedRooms"] = skipped
            };
        }

        private static IEnumerable<Autodesk.Revit.DB.Architecture.Room> Rooms(CommandContext context)
        {
            var doc = context.Document;
            var ids = context.Params.GetElementIds("roomIds");
            if (ids != null && ids.Count > 0)
                return ids.Select(id => doc.GetElement(id)).OfType<Autodesk.Revit.DB.Architecture.Room>();

            if (context.Params.GetBool("selectedOnly", false))
                return context.UIDocument.Selection.GetElementIds().Select(id => doc.GetElement(id)).OfType<Autodesk.Revit.DB.Architecture.Room>();

            return new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                .OfType<Autodesk.Revit.DB.Architecture.Room>();
        }

        private static double Area(IList<XYZ> points)
        {
            double sum = 0;
            for (var i = 0; i < points.Count; i++)
            {
                var a = points[i];
                var b = points[(i + 1) % points.Count];
                sum += a.X * b.Y - b.X * a.Y;
            }
            return Math.Abs(sum / 2.0);
        }
    }

    public sealed class CreateDetailLinesCommand : ModelCommandBase
    {
        public override string Name => "create_detail_lines";
        public override string Category => CreationSupport.Category;

        public override string Description =>
            "Draws detail lines in a view (plan, section, drafting view), with no family needed; useful for diagrams. " +
            "viewName: the view to draw in. 'lines': array of { start: {x, y, z}, end: {x, y, z} } in mm; points are dropped " +
            "onto the view's plane. lineStyle: optional line style name such as 'Thin Lines' or 'Hidden'. A line that cannot " +
            "be drawn is reported in skipped_details and the others are kept.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("viewName", "Name of the view to draw in.", required: true)
            .ArrayOf("lines", "Array of { start: {x, y, z}, end: {x, y, z} } in mm.", null, required: true)
            .String("lineStyle", "Line style name, e.g. 'Thin Lines', 'Medium Lines', 'Hidden'. Default: the view's current style.")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var view = ToolSupport.FindView(doc, context.Params.RequireString("viewName"));
            var styleName = context.Params.GetString("lineStyle");

            var ids = new List<long>();
            var skipped = new List<Dictionary<string, object>>();
            GraphicsStyle style = null;
            var index = 0;

            foreach (var item in CreationSupport.RequireItems(context, "lines"))
            {
                var what = $"lines[{index}]";
                try
                {
                    var start = CreationSupport.OnViewPlane(view, ToolSupport.Point(item, "start", what));
                    var end = CreationSupport.OnViewPlane(view, ToolSupport.Point(item, "end", what));
                    var line = doc.Create.NewDetailCurve(view, Line.CreateBound(start, end));

                    if (!string.IsNullOrWhiteSpace(styleName))
                    {
                        if (style == null)
                            style = line.GetLineStyleIds().Select(id => doc.GetElement(id)).OfType<GraphicsStyle>()
                                        .FirstOrDefault(s => ToolSupport.Same(s.Name, styleName))
                                    ?? throw McpException.NotFound($"Line style '{styleName}' not found.");
                        line.LineStyle = style;
                    }
                    ids.Add(line.Id.GetIdValue());
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || (ex is McpException && style == null && ids.Count > 0))
                {
                    skipped.Add(new Dictionary<string, object> { ["index"] = index, ["reason"] = ex.Message });
                }
                index++;
            }

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["view"] = view.Name,
                ["lines_created"] = ids.Count,
                ["lines_skipped"] = skipped.Count,
                ["element_ids"] = ids,
                ["skipped_details"] = skipped
            };
        }
    }

    public sealed class CreateWorksetsCommand : ModelCommandBase
    {
        public override string Name => "create_worksets";
        public override string Category => CreationSupport.Category;

        public override string Description =>
            "Creates user worksets by name in a workshared model. Names that already exist are skipped and reported. Fails " +
            "when worksharing is not enabled in the document.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("names", "Workset names to create.", "string", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            if (!doc.IsWorkshared) throw McpException.InvalidParams("Worksharing is not enabled in this document.");

            var names = context.Params.GetStringList("names");
            if (names == null || names.Count == 0) throw McpException.InvalidParams("'names' must list at least one workset name.");

            var created = new List<Dictionary<string, object>>();
            var skipped = new List<Dictionary<string, object>>();
            foreach (var name in names.Select(n => n?.Trim()).Where(n => !string.IsNullOrEmpty(n)))
            {
                if (!WorksetTable.IsWorksetNameUnique(doc, name))
                {
                    skipped.Add(new Dictionary<string, object> { ["name"] = name, ["reason"] = "A workset with this name already exists." });
                    continue;
                }
                var workset = Workset.Create(doc, name);
                created.Add(new Dictionary<string, object> { ["id"] = workset.Id.IntegerValue, ["name"] = workset.Name });
            }

            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["created"] = created,
                ["skipped"] = skipped,
                ["count"] = created.Count
            };
        }
    }

    public sealed class CreatePointBasedFamilyCommand : ModelCommandBase
    {
        public override string Name => "create_point_based_family";
        public override string Category => CreationSupport.Category;

        public override string Description =>
            "Places several instances of a point-based family in one step. familyName: the family. typeName: optional type of " +
            "that family; default its first type. viewName: the view to place in; its level is used, and view-based families " +
            "such as detail items are placed in the view itself. 'points': array of {x, y, z} in mm. Columns are placed as " +
            "structural columns. Hosted families (doors, windows) need a host and cannot be placed with this tool.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("familyName", "Family name.", required: true)
            .String("viewName", "View to place the instances in.", required: true)
            .ArrayOf("points", "Array of {x, y, z} in mm.", null, required: true)
            .String("typeName", "Type of that family. Default: its first type.", false, "")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var symbol = CreationSupport.FindSymbol(doc, context.Params.RequireString("familyName"), context.Params.GetString("typeName"));
            var view = ToolSupport.FindView(doc, context.Params.RequireString("viewName"));
            if (!symbol.IsActive) symbol.Activate();

            var placement = symbol.Family.FamilyPlacementType;
            if (placement == FamilyPlacementType.OneLevelBasedHosted)
                throw McpException.InvalidParams($"Family '{symbol.FamilyName}' is hosted (it needs a wall or another host) and cannot be placed by point.");
            if (Listing(placement))
                throw McpException.InvalidParams($"Family '{symbol.FamilyName}' is line-based. Use create_line_based_family.");

            var level = CreationSupport.LevelOf(doc, view);
            var category = symbol.Category?.GetBuiltInCategory();
            var structural = category == BuiltInCategory.OST_StructuralColumns ? StructuralType.Column
                : category == BuiltInCategory.OST_StructuralFoundation ? StructuralType.Footing
                : StructuralType.NonStructural;

            var ids = new List<long>();
            var index = 0;
            foreach (var item in CreationSupport.RequireItems(context, "points"))
            {
                var point = ToolSupport.Point(item, $"points[{index++}]");
                FamilyInstance instance;
                if (placement == FamilyPlacementType.ViewBased)
                    instance = doc.Create.NewFamilyInstance(CreationSupport.OnViewPlane(view, point), symbol, view);
                else if (level != null)
                    instance = doc.Create.NewFamilyInstance(new XYZ(point.X, point.Y, level.Elevation + point.Z), symbol, level, structural);
                else
                    instance = doc.Create.NewFamilyInstance(point, symbol, structural);
                ids.Add(instance.Id.GetIdValue());
            }

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["family"] = symbol.FamilyName,
                ["type"] = symbol.Name,
                ["view"] = view.Name,
                ["instances_created"] = ids.Count,
                ["element_ids"] = ids
            };
        }

        private static bool Listing(FamilyPlacementType type) =>
            type == FamilyPlacementType.CurveBased || type == FamilyPlacementType.CurveBasedDetail ||
            type == FamilyPlacementType.CurveDrivenStructural;
    }

    public sealed class CreateLineBasedFamilyCommand : ModelCommandBase
    {
        public override string Name => "create_line_based_family";
        public override string Category => CreationSupport.Category;

        public override string Description =>
            "Places several instances of a line-based family in one step, such as beams or line-based detail components. " +
            "familyName: the family. typeName: optional type; default its first type. viewName: the view to place in; its " +
            "level is used. 'families': array of { start: {x, y, z}, end: {x, y, z} } in mm, one instance each.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("familyName", "Family name.", required: true)
            .String("viewName", "View to place the instances in.", required: true)
            .ArrayOf("families", "Array of { start: {x, y, z}, end: {x, y, z} } in mm.", null, required: true)
            .String("typeName", "Type of that family, e.g. 'UB305x165x40'. Default: its first type.", false, "")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var symbol = CreationSupport.FindSymbol(doc, context.Params.RequireString("familyName"), context.Params.GetString("typeName"));
            var view = ToolSupport.FindView(doc, context.Params.RequireString("viewName"));
            if (!symbol.IsActive) symbol.Activate();

            var placement = symbol.Family.FamilyPlacementType;
            if (placement != FamilyPlacementType.CurveBased && placement != FamilyPlacementType.CurveBasedDetail &&
                placement != FamilyPlacementType.CurveDrivenStructural)
                throw McpException.InvalidParams($"Family '{symbol.FamilyName}' is not line-based (it is {placement}). Use create_point_based_family.");

            var level = CreationSupport.LevelOf(doc, view) ?? throw McpException.NotFound("The model has no levels.");
            var ids = new List<long>();
            var index = 0;
            foreach (var item in CreationSupport.RequireItems(context, "families"))
            {
                var what = $"families[{index++}]";
                var start = ToolSupport.Point(item, "start", what);
                var end = ToolSupport.Point(item, "end", what);

                FamilyInstance instance;
                if (placement == FamilyPlacementType.CurveBasedDetail)
                {
                    var line = Line.CreateBound(CreationSupport.OnViewPlane(view, start), CreationSupport.OnViewPlane(view, end));
                    instance = doc.Create.NewFamilyInstance(line, symbol, view);
                }
                else
                {
                    var a = new XYZ(start.X, start.Y, level.Elevation + start.Z);
                    var b = new XYZ(end.X, end.Y, level.Elevation + end.Z);
                    var type = placement == FamilyPlacementType.CurveDrivenStructural ? StructuralType.Beam : StructuralType.NonStructural;
                    instance = doc.Create.NewFamilyInstance(Line.CreateBound(a, b), symbol, level, type);
                }
                ids.Add(instance.Id.GetIdValue());
            }

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["family"] = symbol.FamilyName,
                ["type"] = symbol.Name,
                ["view"] = view.Name,
                ["instances_created"] = ids.Count,
                ["element_ids"] = ids
            };
        }
    }
}
