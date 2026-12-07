using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core;
using MCP.Services;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Query
{
    /// <summary>
    /// get_elements – filtered, paged element search.
    /// Example: {"category":"OST_Walls","levelName":"Level 1","limit":50}
    /// Result:  {"total":12,"offset":0,"count":12,"elements":[{"id":..,"name":..,"category":..,...}]}
    /// </summary>
    public sealed class GetElementsCommand : QueryCommandBase
    {
        public override string Name => "get_elements";

        public override string Description =>
            "Find elements. Filters: ids, category|categories (e.g. OST_Walls), class (Wall, FamilyInstance, Room...), " +
            "viewId, levelId|levelName, familyName, typeName, includeTypes, parameterFilters " +
            "[{name, op: equals|notEquals|contains|startsWith|greater|less|exists, value}]. " +
            "Paging: limit (default 100, max 5000), offset. includeParameters=true returns all parameters.";

        public override string ExampleParams =>
            "{\"category\":\"OST_Walls\",\"levelName\":\"Level 1\",\"parameterFilters\":[{\"name\":\"Comments\",\"op\":\"contains\",\"value\":\"MCP\"}],\"limit\":50}";

        public override object Execute(CommandContext ctx)
        {
            var p = ctx.Params;
            var limit = System.Math.Max(1, System.Math.Min(p.GetInt("limit", 100), 5000));
            var offset = System.Math.Max(0, p.GetInt("offset", 0));
            var detailed = p.GetBool("includeParameters", false);

            var all = ElementQuery.Collect(ctx, p).ToList();
            var page = all.Skip(offset).Take(limit)
                .Select(e => detailed ? ElementSerializer.Detail(e, ctx.Units, false) : ElementSerializer.Summary(e, ctx.Units))
                .ToList();

            return new Dictionary<string, object>
            {
                ["total"] = all.Count,
                ["offset"] = offset,
                ["count"] = page.Count,
                ["units"] = ctx.Units.Symbol,
                ["elements"] = page
            };
        }
    }

    /// <summary>
    /// get_element_info – full details (all instance + type parameters, bbox, host...) for ids.
    /// Example: {"elementIds":[123456]}
    /// </summary>
    public sealed class GetElementInfoCommand : QueryCommandBase
    {
        public override string Name => "get_element_info";
        public override string Description => "Full details of elements: parameters, type parameters, location, bounding box, host. Params: elementIds | elementId.";
        public override string ExampleParams => "{\"elementIds\":[123456]}";

        public override object Execute(CommandContext ctx)
        {
            var ids = ctx.Params.RequireTargetIds();
            return new
            {
                units = ctx.Units.Symbol,
                elements = ElementResolver.RequireElements(ctx.Document, ids)
                    .Select(e => ElementSerializer.Detail(e, ctx.Units, ctx.Params.GetBool("includeTypeParameters", true)))
                    .ToList()
            };
        }
    }

    /// <summary>
    /// get_types – element types available for creation (wall types, family symbols, ...).
    /// Example: {"category":"OST_Doors"}  or  {"class":"WallType"}
    /// </summary>
    public sealed class GetTypesCommand : QueryCommandBase
    {
        public override string Name => "get_types";
        public override string Description =>
            "List element types to use with create_* commands. Params: category (e.g. OST_Doors) and/or class " +
            "(WallType, FloorType, RoofType, CeilingType, FamilySymbol, ViewFamilyType, TextNoteType...), familyName, limit.";
        public override string ExampleParams => "{\"category\":\"OST_Doors\"}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var collector = new FilteredElementCollector(doc).WhereElementIsElementType();

            var category = p.GetString("category");
            if (!string.IsNullOrWhiteSpace(category)) collector.OfCategory(ElementResolver.ParseCategory(doc, category));

            var cls = p.GetString("class");
            if (!string.IsNullOrWhiteSpace(cls)) collector.OfClass(ElementQuery.ResolveClass(cls));

            if (string.IsNullOrWhiteSpace(category) && string.IsNullOrWhiteSpace(cls))
                throw McpException.InvalidParams("Pass 'category' and/or 'class'.");

            var family = p.GetString("familyName");
            var types = collector.Cast<ElementType>()
                .Where(t => string.IsNullOrWhiteSpace(family) || ElementResolver.NameEquals(t.FamilyName, family))
                .OrderBy(t => t.FamilyName).ThenBy(t => t.Name)
                .Take(System.Math.Max(1, p.GetInt("limit", 500)))
                .Select(t => new Dictionary<string, object>
                {
                    ["id"] = t.Id.GetIdValue(),
                    ["familyName"] = t.FamilyName,
                    ["typeName"] = t.Name,
                    ["category"] = t.Category?.Name,
                    ["class"] = t.GetType().Name,
                    ["isActive"] = (t as FamilySymbol)?.IsActive
                })
                .ToList();

            return new { count = types.Count, types };
        }
    }

    /// <summary>get_levels – all levels ordered by elevation. Example: {}</summary>
    public sealed class GetLevelsCommand : QueryCommandBase
    {
        public override string Name => "get_levels";
        public override string Description => "List levels (id, name, elevation in request units), ordered by elevation.";

        public override object Execute(CommandContext ctx) => new
        {
            units = ctx.Units.Symbol,
            levels = new FilteredElementCollector(ctx.Document).OfClass(typeof(Level)).Cast<Level>()
                .OrderBy(l => l.Elevation)
                .Select(l => new { id = l.Id.GetIdValue(), name = l.Name, elevation = ctx.Units.FromInternal(l.Elevation) })
                .ToList()
        };
    }

    /// <summary>get_views – views and sheets. Example: {"viewType":"FloorPlan"}</summary>
    public sealed class GetViewsCommand : QueryCommandBase
    {
        public override string Name => "get_views";
        public override string Description =>
            "List views. Params: viewType (FloorPlan, CeilingPlan, Section, Elevation, ThreeD, DrawingSheet, Schedule, DraftingView...), includeTemplates (default false).";
        public override string ExampleParams => "{\"viewType\":\"FloorPlan\"}";

        public override object Execute(CommandContext ctx)
        {
            var p = ctx.Params;
            var templates = p.GetBool("includeTemplates", false);
            var typeFilter = p.GetString("viewType");
            var active = ctx.UIDocument?.ActiveView?.Id;

            var views = new FilteredElementCollector(ctx.Document).OfClass(typeof(View)).Cast<View>()
                .Where(v => templates || !v.IsTemplate)
                .Where(v => string.IsNullOrWhiteSpace(typeFilter) || ElementResolver.NameEquals(v.ViewType.ToString(), typeFilter))
                .OrderBy(v => v.ViewType.ToString()).ThenBy(v => v.Name)
                .Select(v => new Dictionary<string, object>
                {
                    ["id"] = v.Id.GetIdValue(),
                    ["name"] = v.Name,
                    ["viewType"] = v.ViewType.ToString(),
                    ["isTemplate"] = v.IsTemplate,
                    ["levelName"] = v.GenLevel?.Name,
                    ["scale"] = v.ViewType == ViewType.DrawingSheet || v.ViewType == ViewType.Schedule ? (int?)null : v.Scale,
                    ["sheetNumber"] = (v as ViewSheet)?.SheetNumber,
                    ["isActive"] = active != null && v.Id == active
                })
                .ToList();

            return new { count = views.Count, views };
        }
    }

    /// <summary>get_document_info – project / session information. Example: {}</summary>
    public sealed class GetDocumentInfoCommand : QueryCommandBase
    {
        public override string Name => "get_document_info";
        public override string Description => "Active document information: title, path, units, active view, phases, worksharing, Revit version.";

        public override object Execute(CommandContext ctx)
        {
            var app = ctx.UIApplication.Application;
            var result = new Dictionary<string, object>
            {
                ["revitVersion"] = app.VersionNumber,
                ["revitBuild"] = app.VersionBuild,
                ["addinBuiltFor"] = RevitCompat.CompiledForRevit,
                ["runtime"] = RevitCompat.RuntimeDescription,
                ["requestUnits"] = ctx.Units.Symbol,
                ["hasDocument"] = ctx.HasDocument
            };
            if (!ctx.HasDocument) return result;

            var doc = ctx.Document;
            result["title"] = doc.Title;
            result["path"] = doc.PathName;
            result["isFamilyDocument"] = doc.IsFamilyDocument;
            result["isWorkshared"] = doc.IsWorkshared;
            result["isModified"] = doc.IsModified;
            result["projectLengthUnit"] = doc.GetUnits().GetFormatOptions(SpecTypeId.Length).GetUnitTypeId().TypeId;
            result["activeView"] = ctx.UIDocument.ActiveView == null ? null : new
            {
                id = ctx.UIDocument.ActiveView.Id.GetIdValue(),
                name = ctx.UIDocument.ActiveView.Name,
                viewType = ctx.UIDocument.ActiveView.ViewType.ToString()
            };
            result["phases"] = doc.Phases.Cast<Phase>().Select(ph => new { id = ph.Id.GetIdValue(), name = ph.Name }).ToList();
            result["projectInfo"] = doc.ProjectInformation == null ? null : new
            {
                name = doc.ProjectInformation.Name,
                number = doc.ProjectInformation.Number,
                client = doc.ProjectInformation.ClientName,
                address = doc.ProjectInformation.Address
            };
            return result;
        }
    }

    /// <summary>get_selection – currently selected elements. Example: {}</summary>
    public sealed class GetSelectionCommand : QueryCommandBase
    {
        public override string Name => "get_selection";
        public override string Description => "Return the elements currently selected in the Revit UI.";

        public override object Execute(CommandContext ctx)
        {
            var uidoc = ElementResolver.RequireUIDocument(ctx);
            var elements = uidoc.Selection.GetElementIds().Select(uidoc.Document.GetElement).Where(e => e != null)
                .Select(e => ElementSerializer.Summary(e, ctx.Units)).ToList();
            return new { count = elements.Count, elements };
        }
    }

    /// <summary>
    /// set_selection – selects elements in the UI (no model change → no transaction).
    /// Example: {"elementIds":[123,456],"zoom":true}
    /// </summary>
    public sealed class SetSelectionCommand : QueryCommandBase
    {
        public override string Name => "set_selection";
        public override string Description => "Select elements in the Revit UI. Params: elementIds, zoom (bool, zoom to them).";
        public override string ExampleParams => "{\"elementIds\":[123456],\"zoom\":true}";

        public override object Execute(CommandContext ctx)
        {
            var uidoc = ElementResolver.RequireUIDocument(ctx);
            var ids = ctx.Params.GetElementIds("elementIds");
            uidoc.Selection.SetElementIds(ids);
            if (ctx.Params.GetBool("zoom", false) && ids.Count > 0) uidoc.ShowElements(ids);
            return new { selected = ids.Count };
        }
    }

    /// <summary>list_commands – catalog of every command (for MCP tool discovery). Example: {}</summary>
    public sealed class ListCommandsCommand : CommandBase
    {
        public override string Name => "list_commands";
        public override string Category => "Query";
        public override TransactionMode TransactionMode => TransactionMode.None;
        public override string Description => "List all available commands with descriptions and example params (use to build MCP tool definitions).";

        public override object Execute(CommandContext ctx) => new
        {
            commands = ctx.Dispatcher.Registry.All.Select(CommandCatalogService.ToInfo).ToList()
        };
    }
}
