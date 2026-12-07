using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using MCP.Core.Compat;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Getters
{
    // The "get_all_*" tools: one list of one kind of thing each, read-only. Names, arguments and
    // result fields follow docs/reference; lengths are mm, areas m2.

    /// <summary>Shared pieces of the list tools.</summary>
    internal static class Listing
    {
        public const string Category = "Getters";

        public static long Id(Element e) => e.Id.GetIdValue();

        public static bool Matches(string value, string filter) =>
            string.IsNullOrWhiteSpace(filter) || string.Equals(value, filter.Trim(), StringComparison.OrdinalIgnoreCase);

        public static bool Contains(string value, string search) =>
            string.IsNullOrWhiteSpace(search) || (value ?? string.Empty).IndexOf(search.Trim(), StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>Text of a parameter, or null when it is empty (an empty text is reported as null).</summary>
        public static string Text(Element e, BuiltInParameter parameter)
        {
            var p = e.get_Parameter(parameter);
            if (p == null || !p.HasValue) return null;
            var text = p.AsString() ?? p.AsValueString();
            return string.IsNullOrEmpty(text) ? null : text;
        }

        public static void AddParameters(Dictionary<string, object> row, Element e, bool include)
        {
            if (include) row["parameters"] = ParameterMap(e);
        }

        /// <summary>
        /// Every instance parameter as name → value: text as text, yes/no and integers as numbers, element
        /// references as ids, and measured values in the tool units (mm, m2, m3, degrees; anything else in
        /// the project's display unit). When two parameters share a name the first one is kept.
        /// </summary>
        public static Dictionary<string, object> ParameterMap(Element e)
        {
            var map = new Dictionary<string, object>();
            foreach (Parameter p in e.Parameters)
            {
                var name = p.Definition?.Name;
                if (string.IsNullOrEmpty(name) || map.ContainsKey(name)) continue;
                map[name] = ParameterValue(p);
            }
            return map;
        }

        /// <summary>The 'units' text of answers that carry parameter values.</summary>
        public const string ValueUnits =
            "lengths mm, areas m², volumes m³, angles degrees, other measured values in the project's display units";

        public static object ParameterValue(Parameter p)
        {
            switch (p.StorageType)
            {
                case StorageType.String: return p.AsString();
                case StorageType.Integer: return p.AsInteger();
                case StorageType.ElementId: return p.AsElementId().GetIdValue();
                case StorageType.Double:
                    var value = p.AsDouble();
                    try
                    {
                        var spec = p.Definition.GetDataType();
                        if (spec == SpecTypeId.Length) return Metric.Mm(value);
                        if (spec == SpecTypeId.Area) return Metric.M2(value);
                        if (spec == SpecTypeId.Volume) return Metric.M3(value);
                        if (spec == SpecTypeId.Angle) return Math.Round(value * 180.0 / Math.PI, 6);
                        return Math.Round(UnitUtils.ConvertFromInternalUnits(value, p.GetUnitTypeId()), 6);
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException)
                    {
                        return value; // a number without a unit
                    }
                default: return null;
            }
        }

        public static string PlacementName(FamilyPlacementType type) => type.ToString();

        public static bool IsLineBased(FamilyPlacementType type) =>
            type == FamilyPlacementType.CurveBased || type == FamilyPlacementType.CurveBasedDetail ||
            type == FamilyPlacementType.CurveDrivenStructural;

        public static bool IsFaceBased(FamilyPlacementType type) => type == FamilyPlacementType.WorkPlaneBased;
    }

    public sealed class GetAllLevelsCommand : QueryCommandBase
    {
        public override string Name => "get_all_levels";
        public override string Category => Listing.Category;

        public override string Description =>
            "Lists the levels of the open model from lowest to highest: id, name and elevationMm (mm). " +
            "includeParameters adds every parameter of each level.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Boolean("includeParameters", "Also return every parameter of each level (a larger answer). Default false.", false, false)
            .Build();

        public override object Execute(CommandContext context)
        {
            var withParameters = context.Params.GetBool("includeParameters", false);
            var levels = new FilteredElementCollector(context.Document).OfClass(typeof(Level)).Cast<Level>()
                .OrderBy(l => l.Elevation)
                .Select(l =>
                {
                    var row = new Dictionary<string, object>
                    {
                        ["id"] = Listing.Id(l),
                        ["name"] = l.Name,
                        ["elevationMm"] = Metric.Mm(l.Elevation)
                    };
                    Listing.AddParameters(row, l, withParameters);
                    return row;
                })
                .ToList();

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["count"] = levels.Count,
                ["units"] = "mm",
                ["levels"] = levels
            };
        }
    }

    public sealed class GetAllGridsCommand : QueryCommandBase
    {
        public override string Name => "get_all_grids";
        public override string Category => Listing.Category;

        public override string Description =>
            "Lists the grids of the open model: id, name, isCurved, and the geometry in mm. A straight grid has " +
            "startX, startY, endX, endY; an arc grid has centerX, centerY, radius. includeParameters adds every " +
            "parameter of each grid.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Boolean("includeParameters", "Also return every parameter of each grid (a larger answer). Default false.", false, false)
            .Build();

        public override object Execute(CommandContext context)
        {
            var withParameters = context.Params.GetBool("includeParameters", false);
            var grids = new List<Dictionary<string, object>>();

            foreach (var grid in new FilteredElementCollector(context.Document).OfClass(typeof(Grid)).Cast<Grid>().OrderBy(g => g.Name))
            {
                var row = new Dictionary<string, object>
                {
                    ["id"] = Listing.Id(grid),
                    ["name"] = grid.Name,
                    ["isCurved"] = grid.IsCurved
                };

                if (grid.Curve is Arc arc)
                {
                    row["centerX"] = Metric.Mm(arc.Center.X);
                    row["centerY"] = Metric.Mm(arc.Center.Y);
                    row["radius"] = Metric.Mm(arc.Radius);
                }
                else if (grid.Curve != null)
                {
                    var start = grid.Curve.GetEndPoint(0);
                    var end = grid.Curve.GetEndPoint(1);
                    row["startX"] = Metric.Mm(start.X);
                    row["startY"] = Metric.Mm(start.Y);
                    row["endX"] = Metric.Mm(end.X);
                    row["endY"] = Metric.Mm(end.Y);
                }

                Listing.AddParameters(row, grid, withParameters);
                grids.Add(row);
            }

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["count"] = grids.Count,
                ["units"] = "mm",
                ["grids"] = grids
            };
        }
    }

    public sealed class GetAllRoomsCommand : QueryCommandBase
    {
        public override string Name => "get_all_rooms";
        public override string Category => Listing.Category;

        public override string Description =>
            "Lists the placed rooms (area above zero), by level then number: id, number, name, level, areaM2 (m2), " +
            "department, comments and the location point x, y, z (mm). 'level' keeps one level; includeParameters " +
            "adds every parameter of each room. Paged with limit and offset: the answer has total, returned, and " +
            "nextOffset while more remain.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("level", "Level name to keep, e.g. 'Level 1'. Empty keeps all levels.", false, "")
            .Boolean("includeParameters", "Also return every parameter of each room (a much larger answer). Default false.", false, false)
            .Paging(200, "rooms")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var levelFilter = context.Params.GetString("level", string.Empty);
            var withParameters = context.Params.GetBool("includeParameters", false);

            var rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms)
                .WhereElementIsNotElementType().OfType<Room>()
                .Where(r => r.Area > 0 && Listing.Matches(r.Level?.Name, levelFilter))
                .OrderBy(r => r.Level?.Elevation ?? 0).ThenBy(r => r.Number, NaturalComparer.Instance)
                .ToList();

            var page = Paging.Take(rooms, context.Params, 200);
            var rows = page.Items.Select(r =>
            {
                var point = (r.Location as LocationPoint)?.Point;
                var row = new Dictionary<string, object>
                {
                    ["id"] = Listing.Id(r),
                    ["number"] = r.Number,
                    ["name"] = r.Name, // Revit's room name carries the number: "Office 101"
                    ["level"] = r.Level?.Name,
                    ["areaM2"] = Metric.M2(r.Area),
                    ["department"] = Listing.Text(r, BuiltInParameter.ROOM_DEPARTMENT),
                    ["comments"] = Listing.Text(r, BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
                };
                if (point != null)
                {
                    row["x"] = Metric.Mm(point.X);
                    row["y"] = Metric.Mm(point.Y);
                    row["z"] = Metric.Mm(point.Z);
                }
                Listing.AddParameters(row, r, withParameters);
                return row;
            }).ToList();

            var result = new Dictionary<string, object>
            {
                ["status"] = "success",
                ["count"] = page.Total,
                ["units"] = "x/y/z mm, area m²",
                ["rooms"] = rows
            };
            page.WriteTo(result);
            return result;
        }
    }

    public sealed class GetAllViewsCommand : QueryCommandBase
    {
        public override string Name => "get_all_views";
        public override string Category => Listing.Category;

        public override string Description =>
            "Lists the views of the open model, view templates left out: id, name, type (FloorPlan, CeilingPlan, " +
            "Section, Elevation, ThreeD, Schedule, DrawingSheet, ...), isTemplate and canBePrinted. 'type' keeps one " +
            "view type and 'search' keeps names containing a text. Paged with limit and offset: the answer has total, " +
            "returned, and nextOffset while more remain.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("type", "View type to keep, e.g. 'FloorPlan', 'Section', 'Schedule', 'ThreeD'. Empty keeps all.", false, "")
            .String("search", "Text the view name must contain. Empty keeps all.", false, "")
            .Paging(300, "views")
            .Build();

        public override object Execute(CommandContext context)
        {
            var type = context.Params.GetString("type", string.Empty);
            var search = context.Params.GetString("search", string.Empty);

            var views = new FilteredElementCollector(context.Document).OfClass(typeof(View)).Cast<View>()
                .Where(v => !v.IsTemplate && Listing.Matches(v.ViewType.ToString(), type) && Listing.Contains(v.Name, search))
                .ToList();

            var page = Paging.Take(views, context.Params, 300);
            var result = new Dictionary<string, object>
            {
                ["status"] = "success",
                ["count"] = page.Total,
                ["views"] = page.Items.Select(v => new Dictionary<string, object>
                {
                    ["id"] = Listing.Id(v),
                    ["name"] = v.Name,
                    ["type"] = v.ViewType.ToString(),
                    ["isTemplate"] = v.IsTemplate,
                    ["canBePrinted"] = v.CanBePrinted
                }).ToList()
            };
            page.WriteTo(result);
            return result;
        }
    }

    public sealed class GetAllSheetsCommand : QueryCommandBase
    {
        public override string Name => "get_all_sheets";
        public override string Category => Listing.Category;

        public override string Description =>
            "Lists the sheets of the open model: id, number, name, isPlaceholder, discipline, titleBlock and " +
            "revisionCount. Paged with limit and offset: the answer has total, returned, and nextOffset while more remain.";

        public override object InputSchema { get; } = ToolSchema.Create().Paging(300, "sheets").Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var sheets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().ToList();
            var page = Paging.Take(sheets, context.Params, 300);

            var result = new Dictionary<string, object>
            {
                ["status"] = "success",
                ["count"] = page.Total,
                ["sheets"] = page.Items.Select(s =>
                {
                    var titleBlock = new FilteredElementCollector(doc, s.Id).OfCategory(BuiltInCategory.OST_TitleBlocks)
                        .WhereElementIsNotElementType().FirstOrDefault();
                    var discipline = s.LookupParameter("Discipline");
                    return new Dictionary<string, object>
                    {
                        ["id"] = Listing.Id(s),
                        ["number"] = s.SheetNumber,
                        ["name"] = s.Name,
                        ["isPlaceholder"] = s.IsPlaceholder,
                        ["discipline"] = discipline != null && discipline.HasValue ? (discipline.AsString() ?? discipline.AsValueString()) : null,
                        ["titleBlock"] = titleBlock?.Name,
                        ["revisionCount"] = s.GetAllRevisionIds().Count
                    };
                }).ToList()
            };
            page.WriteTo(result);
            return result;
        }
    }

    public sealed class GetAllFamiliesCommand : QueryCommandBase
    {
        public override string Name => "get_all_families";
        public override string Category => Listing.Category;

        public override string Description =>
            "Lists the loadable families in the open model: id, name, category, typeCount, placementType, isLineBased, " +
            "isFaceBased and isInPlace. Paged with limit and offset: the answer has total, returned, and nextOffset " +
            "while more remain.";

        public override object InputSchema { get; } = ToolSchema.Create().Paging(300, "families").Build();

        public override object Execute(CommandContext context)
        {
            var families = new FilteredElementCollector(context.Document).OfClass(typeof(Family)).Cast<Family>().ToList();
            var page = Paging.Take(families, context.Params, 300);

            var result = new Dictionary<string, object>
            {
                ["status"] = "success",
                ["count"] = page.Total,
                ["families"] = page.Items.Select(f => new Dictionary<string, object>
                {
                    ["id"] = Listing.Id(f),
                    ["name"] = f.Name,
                    ["category"] = f.FamilyCategory?.Name,
                    ["typeCount"] = f.GetFamilySymbolIds().Count,
                    ["placementType"] = Listing.PlacementName(f.FamilyPlacementType),
                    ["isLineBased"] = Listing.IsLineBased(f.FamilyPlacementType),
                    ["isFaceBased"] = Listing.IsFaceBased(f.FamilyPlacementType),
                    ["isInPlace"] = f.IsInPlace
                }).ToList()
            };
            page.WriteTo(result);
            return result;
        }
    }

    public sealed class GetAllFamilyTypesCommand : QueryCommandBase
    {
        public override string Name => "get_all_family_types";
        public override string Category => Listing.Category;

        public override string Description =>
            "Lists element types. Loadable family types come with typeId, typeName, familyName, category, placementType, " +
            "isLineBased and isFaceBased; system types such as wall, floor, roof, ceiling, pipe and duct types come with " +
            "isSystemType true. These are the type names the create tools expect. Pass 'category' to keep the answer " +
            "small. Paged with limit and offset: the answer has total, returned, and nextOffset while more remain.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("category", "Category name to keep, e.g. 'Walls', 'Floors', 'Doors', 'Title Blocks'. Empty keeps all.", false, "")
            .Boolean("includeSystemTypes", "Include system types (walls, floors, ...). Default true.", false, true)
            .Paging(300, "types")
            .Build();

        public override object Execute(CommandContext context)
        {
            var category = context.Params.GetString("category", string.Empty);
            var withSystem = context.Params.GetBool("includeSystemTypes", true);

            var types = new FilteredElementCollector(context.Document).WhereElementIsElementType().Cast<ElementType>()
                .Where(t => t.Category != null && Listing.Matches(t.Category.Name, category))
                .Where(t => t is FamilySymbol || (withSystem && !string.IsNullOrEmpty(t.FamilyName)))
                .ToList();

            var page = Paging.Take(types, context.Params, 300);
            var result = new Dictionary<string, object>
            {
                ["status"] = "success",
                ["count"] = page.Total,
                ["types"] = page.Items.Select(t =>
                {
                    var row = new Dictionary<string, object>
                    {
                        ["typeId"] = Listing.Id(t),
                        ["typeName"] = t.Name,
                        ["familyName"] = t.FamilyName,
                        ["category"] = t.Category.Name,
                        ["isSystemType"] = !(t is FamilySymbol)
                    };
                    if (t is FamilySymbol symbol && symbol.Family != null)
                    {
                        var placement = symbol.Family.FamilyPlacementType;
                        row["placementType"] = Listing.PlacementName(placement);
                        row["isLineBased"] = Listing.IsLineBased(placement);
                        row["isFaceBased"] = Listing.IsFaceBased(placement);
                    }
                    return row;
                }).ToList()
            };
            page.WriteTo(result);
            return result;
        }
    }

    public sealed class GetAllWarningsCommand : QueryCommandBase
    {
        public override string Name => "get_all_warnings";
        public override string Category => Listing.Category;

        public override string Description =>
            "Lists the warnings of the open model, each with its description, severity and the ids of the elements involved.";

        public override object InputSchema { get; } = ToolSchema.Create().Build();

        public override object Execute(CommandContext context)
        {
            var warnings = context.Document.GetWarnings().Select(w => new Dictionary<string, object>
            {
                ["description"] = w.GetDescriptionText(),
                ["severity"] = w.GetSeverity().ToString(),
                ["elementIds"] = w.GetFailingElements().Select(id => id.GetIdValue()).ToList(),
                ["additionalElementIds"] = w.GetAdditionalElements().Select(id => id.GetIdValue()).ToList()
            }).ToList();

            return new Dictionary<string, object> { ["warnings"] = warnings, ["count"] = warnings.Count };
        }
    }

    public sealed class GetAllWorksetsCommand : QueryCommandBase
    {
        public override string Name => "get_all_work_sets";
        public override string Category => Listing.Category;

        public override string Description =>
            "Lists the user worksets of the open model: id, name, kind and isEditable. A model that is not workshared " +
            "has the single workset Revit gives it.";

        public override object InputSchema { get; } = ToolSchema.Create().Build();

        public override object Execute(CommandContext context)
        {
            var worksets = new FilteredWorksetCollector(context.Document).OfKind(WorksetKind.UserWorkset)
                .Select(w => new Dictionary<string, object>
                {
                    ["id"] = w.Id.IntegerValue,
                    ["name"] = w.Name,
                    ["kind"] = w.Kind.ToString(),
                    ["isEditable"] = w.IsEditable
                }).ToList();

            return new Dictionary<string, object> { ["worksets"] = worksets, ["count"] = worksets.Count };
        }
    }

    public sealed class GetViewSetsCommand : QueryCommandBase
    {
        public override string Name => "get_view_sets";
        public override string Category => Listing.Category;

        public override string Description =>
            "Lists the view/sheet sets saved in the model (the sets used for printing), each with the sheets and views it holds.";

        public override object InputSchema { get; } = ToolSchema.Create().Build();

        public override object Execute(CommandContext context)
        {
            var sets = new FilteredElementCollector(context.Document).OfClass(typeof(ViewSheetSet)).Cast<ViewSheetSet>()
                .OrderBy(s => s.Name)
                .Select(s =>
                {
                    var sheets = new List<Dictionary<string, object>>();
                    var views = new List<Dictionary<string, object>>();
                    foreach (View v in s.Views)
                    {
                        if (v is ViewSheet sheet)
                            sheets.Add(new Dictionary<string, object> { ["id"] = Listing.Id(sheet), ["number"] = sheet.SheetNumber, ["name"] = sheet.Name });
                        else
                            views.Add(new Dictionary<string, object> { ["id"] = Listing.Id(v), ["name"] = v.Name, ["type"] = v.ViewType.ToString() });
                    }
                    return new Dictionary<string, object>
                    {
                        ["id"] = Listing.Id(s),
                        ["name"] = s.Name,
                        ["sheets"] = sheets,
                        ["views"] = views
                    };
                }).ToList();

            return new Dictionary<string, object> { ["viewSets"] = sets };
        }
    }

    public sealed class GetElementsInActiveViewCommand : QueryCommandBase
    {
        public override string Name => "get_elements_in_active_view";
        public override string Category => Listing.Category;

        public override string Description =>
            "Lists the elements visible in the active view: id, name, category. Without 'category' the answer also has " +
            "countsByCategory, so call it once unfiltered to see what is there and then filter. Paged with limit and " +
            "offset: the answer has total, returned, and nextOffset while more remain.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("category", "Category name to keep, e.g. 'Walls', 'Doors', 'Structural Columns'. Empty keeps all.", false, "")
            .Paging(200, "elements")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var view = doc.ActiveView ?? throw new McpException(McpErrorCodes.NotFound, "There is no active view.");
            var category = context.Params.GetString("category", string.Empty);

            var visible = new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType()
                .Where(e => e.Category != null)
                .ToList();

            var result = new Dictionary<string, object>
            {
                ["success"] = true,
                ["viewId"] = Listing.Id(view),
                ["viewName"] = view.Name
            };

            var kept = visible.Where(e => Listing.Matches(e.Category.Name, category)).ToList();
            var page = Paging.Take(kept, context.Params, 200);
            result["count"] = page.Total;

            if (string.IsNullOrWhiteSpace(category))
                result["countsByCategory"] = visible.GroupBy(e => e.Category.Name)
                    .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
                    .ToDictionary(g => g.Key, g => (object)g.Count());

            result["elements"] = page.Items.Select(e => new Dictionary<string, object>
            {
                ["id"] = Listing.Id(e),
                ["name"] = e.Name,
                ["category"] = e.Category.Name
            }).ToList();
            page.WriteTo(result);
            return result;
        }
    }

    /// <summary>Orders "2" before "10" and "A2" before "A10", the way room and sheet numbers are read.</summary>
    internal sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new NaturalComparer();

        public int Compare(string a, string b)
        {
            a = a ?? string.Empty;
            b = b ?? string.Empty;
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
                {
                    var si = i;
                    var sj = j;
                    while (i < a.Length && char.IsDigit(a[i])) i++;
                    while (j < b.Length && char.IsDigit(b[j])) j++;
                    var na = a.Substring(si, i - si).TrimStart('0');
                    var nb = b.Substring(sj, j - sj).TrimStart('0');
                    if (na.Length != nb.Length) return na.Length.CompareTo(nb.Length);
                    var c = string.CompareOrdinal(na, nb);
                    if (c != 0) return c;
                }
                else
                {
                    var c = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
                    if (c != 0) return c;
                    i++;
                    j++;
                }
            }
            return (a.Length - i).CompareTo(b.Length - j);
        }
    }
}
