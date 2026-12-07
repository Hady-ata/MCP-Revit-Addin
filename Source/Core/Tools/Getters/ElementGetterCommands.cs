using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using MCP.Core.Compat;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Getters
{
    // Getters that take element ids or a category. An element that cannot be answered gets its own
    // error row; the rest of the answer is still returned.

    public sealed class GetCurveLocationCommand : QueryCommandBase
    {
        public override string Name => "get_curve_location_by_element_ids";
        public override string Category => Listing.Category;

        public override string Description =>
            "Reads the location curve of line-based elements such as walls, beams, pipes and grids: category, curveType, " +
            "length_mm, and start and end points in mm. An element without a location curve gets an error row with " +
            "errorCode NO_LOCATION_CURVE.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("elementIds", "Element ids.", "integer", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var results = new List<Dictionary<string, object>>();

            foreach (var id in ToolSupport.RequireIds(context.Params))
            {
                var element = doc.GetElement(id);
                if (element == null)
                {
                    results.Add(ToolSupport.ElementError(id.GetIdValue(), "ELEMENT_NOT_FOUND", "There is no element with this id."));
                    continue;
                }

                var curve = (element.Location as LocationCurve)?.Curve ?? (element as Grid)?.Curve;
                if (curve == null)
                {
                    results.Add(ToolSupport.ElementError(id.GetIdValue(), "NO_LOCATION_CURVE", "Element does not have a curve location."));
                    continue;
                }

                var row = new Dictionary<string, object>
                {
                    ["elementId"] = id.GetIdValue(),
                    ["category"] = element.Category?.Name,
                    ["curveType"] = curve.GetType().Name,
                    ["length_mm"] = Metric.Mm(curve.Length)
                };
                if (curve.IsBound)
                {
                    row["start"] = ToolSupport.PointMm(curve.GetEndPoint(0));
                    row["end"] = ToolSupport.PointMm(curve.GetEndPoint(1));
                }
                results.Add(row);
            }

            return new Dictionary<string, object> { ["status"] = "success", ["count"] = results.Count, ["results"] = results };
        }
    }

    public sealed class GetViewPlacementsOnSheetCommand : QueryCommandBase
    {
        public override string Name => "get_view_placements_on_sheet";
        public override string Category => Listing.Category;

        public override string Description =>
            "Lists the views placed on a sheet: viewId, viewName, viewportId, and x and y of the centre of each viewport " +
            "box in mm on the sheet.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Integer("sheetId", "Element id of the sheet.", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var sheet = doc.GetElement(context.Params.RequireElementId("sheetId")) as ViewSheet
                        ?? throw McpException.NotFound("There is no sheet with that id.");

            var views = sheet.GetAllViewports().Select(id => doc.GetElement(id)).OfType<Viewport>().Select(vp =>
            {
                var centre = vp.GetBoxCenter();
                return new Dictionary<string, object>
                {
                    ["viewId"] = vp.ViewId.GetIdValue(),
                    ["viewName"] = doc.GetElement(vp.ViewId)?.Name,
                    ["viewportId"] = vp.Id.GetIdValue(),
                    ["x"] = Metric.Mm(centre.X),
                    ["y"] = Metric.Mm(centre.Y)
                };
            }).ToList();

            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["units"] = "mm on the sheet (viewport box centre)",
                ["views"] = views
            };
        }
    }

    public sealed class GetScheduleDataCommand : QueryCommandBase
    {
        public override string Name => "get_schedule_data";
        public override string Category => Listing.Category;

        public override string Description =>
            "Reads the table of a schedule: headers (the column names) and rows (arrays of cell text as Revit shows it). " +
            "Find the id with get_all_views, type Schedule. Paged with limit and offset: the answer has total, returned, " +
            "and nextOffset while more remain.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Integer("scheduleId", "Element id of the schedule.", required: true)
            .Paging(500, "rows")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var schedule = doc.GetElement(context.Params.RequireElementId("scheduleId")) as ViewSchedule
                           ?? throw McpException.NotFound("There is no schedule with that id.");

            var body = schedule.GetTableData().GetSectionData(SectionType.Body);
            var columns = body.NumberOfColumns;
            var hasHeaderRow = schedule.Definition.ShowHeaders && body.NumberOfRows > 0;

            // With headers shown, the first body row is the header row; otherwise the field headings stand in.
            var headers = new List<string>();
            for (var c = 0; c < columns; c++)
                headers.Add(hasHeaderRow ? schedule.GetCellText(SectionType.Body, 0, c) : string.Empty);

            var rows = new List<List<string>>();
            for (var r = hasHeaderRow ? 1 : 0; r < body.NumberOfRows; r++)
            {
                var row = new List<string>();
                for (var c = 0; c < columns; c++) row.Add(schedule.GetCellText(SectionType.Body, r, c));
                rows.Add(row);
            }

            var page = Paging.Take(rows, context.Params, 500);
            var result = new Dictionary<string, object>
            {
                ["status"] = "success",
                ["id"] = schedule.Id.GetIdValue(),
                ["name"] = schedule.Name,
                ["headers"] = headers,
                ["rows"] = page.Items,
                ["rowCount"] = rows.Count,
                ["columnCount"] = columns
            };
            page.WriteTo(result);
            return result;
        }
    }

    public sealed class GetCategoryParametersCommand : QueryCommandBase
    {
        public override string Name => "get_category_parameters";
        public override string Category => Listing.Category;

        public override string Description =>
            "Lists the parameters found on the elements of a category, instance and type, each with its storage type " +
            "(String, Integer, Double, ElementId) and whether it is read-only. The list is read from the elements in the " +
            "model, so a category with no elements returns none.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("categoryName", "Category name, e.g. 'Walls', 'Doors'.", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var category = ToolSupport.FindCategory(doc, context.Params.RequireString("categoryName"));
            var definitions = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            var seenTypes = new HashSet<ElementId>();

            foreach (var element in ToolSupport.ElementsOf(doc, category))
            {
                Collect(element, "instance", definitions);
                var typeId = element.GetTypeId();
                if (typeId != ElementId.InvalidElementId && seenTypes.Add(typeId))
                    Collect(doc.GetElement(typeId), "type", definitions);
            }

            var list = definitions.Values.OrderBy(d => (string)d["name"], StringComparer.OrdinalIgnoreCase).ToList();
            return new Dictionary<string, object> { ["status"] = "ok", ["parameterDefinitions"] = list, ["count"] = list.Count };
        }

        private static void Collect(Element element, string scope, Dictionary<string, Dictionary<string, object>> into)
        {
            if (element == null) return;
            foreach (Parameter p in element.Parameters)
            {
                var name = p.Definition?.Name;
                if (string.IsNullOrEmpty(name) || into.ContainsKey(name)) continue;
                into[name] = new Dictionary<string, object>
                {
                    ["name"] = name,
                    ["storageType"] = p.StorageType.ToString(),
                    ["scope"] = scope,
                    ["isReadOnly"] = p.IsReadOnly
                };
            }
        }
    }

    public sealed class GetCategoryParameterValuesCommand : QueryCommandBase
    {
        public override string Name => "get_category_parameter_values";
        public override string Category => Listing.Category;

        public override string Description =>
            "Reads the named parameters of every element of a category, from the instance and then from its type: id, name " +
            "and values. Numbers are lengths in mm, areas in m2, volumes in m3, angles in degrees, and other measured values " +
            "in the project's display unit, the same units set_parameters_by_element_ids takes. 'notFound' lists names no " +
            "element carries. Paged with limit and offset: the answer has total, returned, and nextOffset while more remain.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("categoryName", "Category name, e.g. 'Doors'.", required: true)
            .Array("paramNames", "Parameter names to read.", "string", required: true)
            .Paging(500, "elements")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var category = ToolSupport.FindCategory(doc, context.Params.RequireString("categoryName"));
            var names = context.Params.GetStringList("paramNames");
            if (names == null || names.Count == 0) throw McpException.InvalidParams("'paramNames' must list at least one parameter name.");

            var elements = ToolSupport.ElementsOf(doc, category);
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 'notFound' is about the whole category, not the page, so every element is looked at once.
            foreach (var element in elements)
                foreach (var name in names)
                    if (!found.Contains(name) && ParameterHelper.Find(element, name, includeType: true) != null) found.Add(name);

            var page = Paging.Take(elements, context.Params, 500);
            var rows = page.Items.Select(element =>
            {
                var values = new Dictionary<string, object>();
                foreach (var name in names)
                {
                    var p = ParameterHelper.Find(element, name, includeType: true);
                    if (p != null) values[name] = Listing.ParameterValue(p);
                }
                return new Dictionary<string, object>
                {
                    ["id"] = element.Id.GetIdValue(),
                    ["name"] = element.Name,
                    ["values"] = values
                };
            }).ToList();

            var result = new Dictionary<string, object>
            {
                ["count"] = page.Total,
                ["units"] = Listing.ValueUnits,
                ["elements"] = rows,
                ["notFound"] = names.Where(n => !found.Contains(n)).ToList()
            };
            page.WriteTo(result);
            return result;
        }
    }

    public sealed class GetRoomsForElementsCommand : QueryCommandBase
    {
        public override string Name => "get_rooms_for_elements";
        public override string Category => Listing.Category;

        public override string Description =>
            "Finds the room each element is in, for family instances such as doors, furniture and equipment, using the " +
            "rooms of the host model or of a linked model. Each hit has the element id, the room id, number and name, and " +
            "the source ('host' or 'linked'). Elements that are in no room are left out.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("elementIds", "Element ids to locate.", "integer", required: true)
            .Integer("linkDocumentId", "Element id of a RevitLinkInstance whose rooms to use. Default -1 uses the host model's rooms.", false, -1)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var linkId = context.Params.GetInt("linkDocumentId", -1);

            Document roomDoc = doc;
            Transform toRoomDoc = Transform.Identity;
            var source = "host";
            if (linkId > 0)
            {
                var link = doc.GetElement(RevitCompat.ToElementId(linkId)) as RevitLinkInstance
                           ?? throw McpException.NotFound($"There is no linked model instance with id {linkId}.");
                roomDoc = link.GetLinkDocument() ?? throw McpException.InvalidParams("That link is not loaded.");
                toRoomDoc = link.GetTotalTransform().Inverse;
                source = "linked";
            }

            var rooms = new List<Dictionary<string, object>>();
            foreach (var id in ToolSupport.RequireIds(context.Params))
            {
                var element = doc.GetElement(id);
                if (element == null) continue;

                Room room = null;
                if (linkId <= 0 && element is FamilyInstance instance)
                    room = instance.Room ?? instance.ToRoom ?? instance.FromRoom;

                if (room == null)
                {
                    var point = (element.Location as LocationPoint)?.Point ?? Middle(element);
                    if (point != null) room = roomDoc.GetRoomAtPoint(toRoomDoc.OfPoint(point));
                }
                if (room == null) continue;

                rooms.Add(new Dictionary<string, object>
                {
                    ["elementId"] = id.GetIdValue(),
                    ["roomId"] = room.Id.GetIdValue(),
                    ["roomNumber"] = room.Number,
                    ["roomName"] = Listing.Text(room, BuiltInParameter.ROOM_NAME),
                    ["level"] = room.Level?.Name,
                    ["source"] = source
                });
            }

            return new Dictionary<string, object> { ["status"] = "success", ["rooms"] = rooms };
        }

        private static XYZ Middle(Element element)
        {
            var box = element.get_BoundingBox(null);
            return box == null ? null : (box.Min + box.Max) / 2.0;
        }
    }
}
