using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Views
{
    /// <summary>
    /// create_view – plans, sections, elevations, 3D and drafting views.
    /// Examples:
    ///   {"viewType":"floor_plan","levelName":"Level 2","name":"L2 - Furniture","scale":50}
    ///   {"viewType":"section","start":[0,0,0],"end":[8000,0,0],"height":6000,"depth":3000}
    ///   {"viewType":"3d","name":"MCP 3D","sectionBoxElementIds":[1,2,3]}
    ///   {"viewType":"elevation","point":[4000,-5000,0],"planViewName":"Level 1","direction":"north"}
    /// </summary>
    public sealed class CreateViewCommand : ModelCommandBase
    {
        public override string Name => "create_view";
        public override string Category => "Views";
        public override string Description =>
            "Create a view. viewType: floor_plan | ceiling_plan | structural_plan (level*) | section (start, end, height, depth) | " +
            "elevation (point, planViewId|planViewName, direction north|south|east|west) | 3d (sectionBoxElementIds optional) | drafting. " +
            "Common: name, scale, detailLevel (Coarse|Medium|Fine), templateName, viewFamilyTypeName.";
        public override string ExampleParams => "{\"viewType\":\"floor_plan\",\"levelName\":\"Level 1\",\"name\":\"L1 - MCP\",\"scale\":100}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var vftName = p.GetString("viewFamilyTypeName");
            View view;

            switch ((p.RequireString("viewType")).ToLowerInvariant().Replace(" ", "_"))
            {
                case "floor_plan":
                case "floorplan":
                    view = ViewPlan.Create(doc, ElementResolver.ResolveViewFamilyType(doc, ViewFamily.FloorPlan, vftName).Id, ElementResolver.ResolveLevel(ctx).Id);
                    break;
                case "ceiling_plan":
                case "ceilingplan":
                    view = ViewPlan.Create(doc, ElementResolver.ResolveViewFamilyType(doc, ViewFamily.CeilingPlan, vftName).Id, ElementResolver.ResolveLevel(ctx).Id);
                    break;
                case "structural_plan":
                case "structuralplan":
                    view = ViewPlan.Create(doc, ElementResolver.ResolveViewFamilyType(doc, ViewFamily.StructuralPlan, vftName).Id, ElementResolver.ResolveLevel(ctx).Id);
                    break;
                case "section":
                    view = CreateSection(ctx, ElementResolver.ResolveViewFamilyType(doc, ViewFamily.Section, vftName));
                    break;
                case "elevation":
                    view = CreateElevation(ctx, ElementResolver.ResolveViewFamilyType(doc, ViewFamily.Elevation, vftName));
                    break;
                case "3d":
                case "three_d":
                case "threed":
                    view = Create3D(ctx, ElementResolver.ResolveViewFamilyType(doc, ViewFamily.ThreeDimensional, vftName));
                    break;
                case "drafting":
                    view = ViewDrafting.Create(doc, ElementResolver.ResolveViewFamilyType(doc, ViewFamily.Drafting, vftName).Id);
                    break;
                default:
                    throw McpException.InvalidParams("Unsupported viewType.");
            }

            ApplyCommon(ctx, view);
            return ElementSerializer.Created(view, ctx.Units, new Dictionary<string, object> { ["viewName"] = view.Name, ["viewType"] = view.ViewType.ToString() });
        }

        private static View CreateSection(CommandContext ctx, ViewFamilyType vft)
        {
            var p = ctx.Params;
            var start = p.RequireXyz("start");
            var end = p.RequireXyz("end");
            var height = p.GetLength("height", UnitUtils.ConvertToInternalUnits(6000, UnitTypeId.Millimeters));
            var depth = p.GetLength("depth", UnitUtils.ConvertToInternalUnits(3000, UnitTypeId.Millimeters));

            var flat = new XYZ(end.X - start.X, end.Y - start.Y, 0);
            if (flat.IsZeroLength()) throw McpException.InvalidParams("Section start and end must differ in plan.");
            var dir = flat.Normalize();
            // The section looks along -BasisZ, i.e. towards the LEFT of the start→end direction.
            var viewDir = dir.CrossProduct(XYZ.BasisZ);
            var half = flat.GetLength() / 2;

            var t = Transform.Identity;
            t.Origin = new XYZ((start.X + end.X) / 2, (start.Y + end.Y) / 2, start.Z);
            t.BasisX = dir;
            t.BasisY = XYZ.BasisZ;
            t.BasisZ = viewDir;

            var box = new BoundingBoxXYZ
            {
                Transform = t,
                Min = new XYZ(-half, 0, 0),
                Max = new XYZ(half, height, depth)
            };
            return ViewSection.CreateSection(ctx.Document, vft.Id, box);
        }

        private static View CreateElevation(CommandContext ctx, ViewFamilyType vft)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var plan = ElementResolver.ResolveView(ctx, "planViewId", "planViewName") as ViewPlan
                       ?? throw McpException.InvalidParams("Elevations need a plan view (planViewId|planViewName).");
            var marker = ElevationMarker.CreateElevationMarker(doc, vft.Id, p.RequireXyz("point"), p.GetInt("scale", 100));
            // Marker slots: 0 = west, 1 = north, 2 = east, 3 = south (looking direction).
            var index = 1;
            switch ((p.GetString("direction", "north") ?? "north").ToLowerInvariant())
            {
                case "west": index = 0; break;
                case "north": index = 1; break;
                case "east": index = 2; break;
                case "south": index = 3; break;
            }
            return marker.CreateElevation(doc, plan.Id, index);
        }

        private static View Create3D(CommandContext ctx, ViewFamilyType vft)
        {
            var doc = ctx.Document;
            var view = View3D.CreateIsometric(doc, vft.Id);
            var ids = ctx.Params.GetElementIds("sectionBoxElementIds");
            if (ids.Count > 0)
            {
                var boxes = ids.Select(doc.GetElement).Select(e => e?.get_BoundingBox(null)).Where(b => b != null).ToList();
                if (boxes.Count > 0)
                {
                    var margin = ctx.Params.GetLength("margin", UnitUtils.ConvertToInternalUnits(500, UnitTypeId.Millimeters));
                    view.SetSectionBox(new BoundingBoxXYZ
                    {
                        Min = new XYZ(boxes.Min(b => b.Min.X) - margin, boxes.Min(b => b.Min.Y) - margin, boxes.Min(b => b.Min.Z) - margin),
                        Max = new XYZ(boxes.Max(b => b.Max.X) + margin, boxes.Max(b => b.Max.Y) + margin, boxes.Max(b => b.Max.Z) + margin)
                    });
                    view.IsSectionBoxActive = true;
                }
            }
            return view;
        }

        private static void ApplyCommon(CommandContext ctx, View view)
        {
            var p = ctx.Params;
            var name = p.GetString("name");
            if (!string.IsNullOrWhiteSpace(name)) view.Name = name;
            if (p.Has("scale") && !(view is View3D v3 && v3.IsPerspective))
                view.Scale = p.GetInt("scale", view.Scale);
            if (p.Has("detailLevel")) view.DetailLevel = p.GetEnum("detailLevel", ViewDetailLevel.Medium);

            var templateName = p.GetString("templateName");
            if (!string.IsNullOrWhiteSpace(templateName))
            {
                var template = new FilteredElementCollector(ctx.Document).OfClass(typeof(View)).Cast<View>()
                                   .FirstOrDefault(v => v.IsTemplate && ElementResolver.NameEquals(v.Name, templateName))
                               ?? throw McpException.NotFound($"View template '{templateName}' not found.");
                view.ViewTemplateId = template.Id;
            }
        }
    }

    /// <summary>
    /// create_sheet – sheet with optional title block and placed views/schedules.
    /// Example: {"sheetNumber":"A-101","name":"Ground Floor","titleBlockName":"A1 metric","views":[{"viewId":111,"point":[400,300]}]}
    /// </summary>
    public sealed class CreateSheetCommand : ModelCommandBase
    {
        public override string Name => "create_sheet";
        public override string Category => "Views";
        public override string Description =>
            "Create a sheet. Params: sheetNumber, name, titleBlockId | titleBlockName (family type of OST_TitleBlocks; 'none' for no title block), " +
            "views: [{viewId, point:[x,y] (sheet coordinates, request units; default sheet centre)}] or viewIds. Schedules are placed too.";
        public override string ExampleParams => "{\"sheetNumber\":\"A-101\",\"name\":\"Ground Floor\",\"viewIds\":[111]}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;

            var titleBlockId = ElementId.InvalidElementId;
            var tbName = p.GetString("titleBlockName");
            if (p.Has("titleBlockId"))
            {
                titleBlockId = p.RequireElementId("titleBlockId");
            }
            else if (!ElementResolver.NameEquals(tbName, "none"))
            {
                var tbs = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_TitleBlocks)
                    .Cast<FamilySymbol>().ToList();
                var tb = string.IsNullOrWhiteSpace(tbName)
                    ? tbs.FirstOrDefault()
                    : tbs.FirstOrDefault(s => ElementResolver.NameEquals(s.Name, tbName) || ElementResolver.NameEquals(ElementResolver.FullTypeName(s), tbName))
                      ?? throw McpException.NotFound($"Title block '{tbName}' not found.");
                if (tb != null) titleBlockId = tb.Id;
            }

            var sheet = ViewSheet.Create(doc, titleBlockId);
            var number = p.GetString("sheetNumber");
            if (!string.IsNullOrWhiteSpace(number)) sheet.SheetNumber = number;
            var name = p.GetString("name");
            if (!string.IsNullOrWhiteSpace(name)) sheet.Name = name;
            doc.Regenerate();

            var placements = new List<(ElementId id, XYZ point)>();
            foreach (var v in p.GetArray("views").Select(p.For))
                placements.Add((v.RequireElementId("viewId"), v.GetXyz("point")));
            foreach (var id in p.GetElementIds("viewIds"))
                placements.Add((id, null));

            var outline = sheet.Outline;
            var centre = new XYZ((outline.Min.U + outline.Max.U) / 2, (outline.Min.V + outline.Max.V) / 2, 0);

            var placed = new List<object>();
            foreach (var (viewId, point) in placements)
            {
                var view = ElementResolver.RequireElement<View>(doc, viewId);
                var at = point ?? centre;
                if (view is ViewSchedule)
                {
                    var inst = ScheduleSheetInstance.Create(doc, sheet.Id, viewId, at);
                    placed.Add(new { viewId = viewId.GetIdValue(), scheduleInstanceId = inst.Id.GetIdValue() });
                    continue;
                }
                if (!Viewport.CanAddViewToSheet(doc, sheet.Id, viewId))
                    throw McpException.InvalidParams($"View '{view.Name}' cannot be placed (already on a sheet or unsupported).");
                var vp = Viewport.Create(doc, sheet.Id, viewId, at);
                placed.Add(new { viewId = viewId.GetIdValue(), viewportId = vp.Id.GetIdValue() });
            }

            return ElementSerializer.Created(sheet, ctx.Units, new Dictionary<string, object>
            {
                ["sheetNumber"] = sheet.SheetNumber,
                ["sheetName"] = sheet.Name,
                ["placed"] = placed
            });
        }
    }

    /// <summary>
    /// set_active_view – opens/activates a view in the UI.
    /// Manual mode: the active view cannot be changed while a transaction is open.
    /// Example: {"viewName":"Level 1"}
    /// </summary>
    public sealed class SetActiveViewCommand : CommandBase
    {
        public override string Name => "set_active_view";
        public override string Category => "Views";
        public override TransactionMode TransactionMode => TransactionMode.Manual;
        public override string Description => "Activate (open) a view. Params: viewId | viewName.";
        public override string ExampleParams => "{\"viewName\":\"Level 1\"}";

        public override object Execute(CommandContext ctx)
        {
            var uidoc = ElementResolver.RequireUIDocument(ctx);
            if (uidoc.Document.IsModifiable)
                throw new McpException(McpErrorCodes.TransactionFailed, "Cannot change the active view inside a transaction.");
            var view = ElementResolver.ResolveView(ctx);
            if (view.IsTemplate) throw McpException.InvalidParams("View templates cannot be activated.");
            uidoc.ActiveView = view;
            return new { viewId = view.Id.GetIdValue(), name = view.Name };
        }
    }

    /// <summary>
    /// isolate_hide – temporary isolate/hide, permanent hide/unhide, or reset.
    /// Example: {"action":"isolate","elementIds":[1,2,3]}
    /// </summary>
    public sealed class IsolateHideCommand : ModelCommandBase
    {
        public override string Name => "isolate_hide";
        public override string Category => "Views";
        public override string Description =>
            "Control visibility in a view (viewId|viewName, default active). action: isolate | hide (temporary) | isolate_category | hide_category (temporary, by categories) | " +
            "hide_permanent | unhide (permanent) | reset (clear temporary hide/isolate). Params: elementIds or categories.";
        public override string ExampleParams => "{\"action\":\"isolate\",\"elementIds\":[123456]}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var view = ElementResolver.ResolveView(ctx);
            var action = (p.RequireString("action")).ToLowerInvariant();

            switch (action)
            {
                case "isolate": view.IsolateElementsTemporary(p.RequireTargetIds()); break;
                case "hide": view.HideElementsTemporary(p.RequireTargetIds()); break;
                case "isolate_category": view.IsolateCategoriesTemporary(Categories(doc, p)); break;
                case "hide_category": view.HideCategoriesTemporary(Categories(doc, p)); break;
                case "hide_permanent": view.HideElements(p.RequireTargetIds()); break;
                case "unhide": view.UnhideElements(p.RequireTargetIds()); break;
                case "reset": view.DisableTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate); break;
                default: throw McpException.InvalidParams("Unknown action.");
            }
            return new { viewId = view.Id.GetIdValue(), action };
        }

        private static IList<ElementId> Categories(Document doc, ParamReader p)
        {
            var list = p.GetStringList("categories");
            if (list.Count == 0) throw McpException.InvalidParams("'categories' is required.");
            return list.Select(c => RevitCompat.ToElementId(ElementResolver.ParseCategory(doc, c))).ToList();
        }
    }

    /// <summary>
    /// override_graphics – per-element colour / transparency / halftone overrides in a view (or reset).
    /// Example: {"elementIds":[1,2],"color":"#14213D","transparency":30}
    /// </summary>
    public sealed class OverrideGraphicsCommand : ModelCommandBase
    {
        public override string Name => "override_graphics";
        public override string Category => "Views";
        public override string Description =>
            "Override element graphics in a view (viewId|viewName, default active). Params: elementIds, color (#RRGGBB: lines + solid surface fill), " +
            "transparency (0-100), halftone (bool), reset (bool, clears overrides).";
        public override string ExampleParams => "{\"elementIds\":[123456],\"color\":\"#14213D\",\"transparency\":30}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var view = ElementResolver.ResolveView(ctx);
            var ids = p.RequireTargetIds();
            var ogs = new OverrideGraphicSettings();

            if (!p.GetBool("reset", false))
            {
                var hex = p.GetString("color");
                if (!string.IsNullOrWhiteSpace(hex))
                {
                    var color = ParseColor(hex);
                    ogs.SetProjectionLineColor(color);
                    ogs.SetCutLineColor(color);
                    var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                        .FirstOrDefault(f => f.GetFillPattern().IsSolidFill);
                    if (solid != null)
                    {
                        ogs.SetSurfaceForegroundPatternId(solid.Id);
                        ogs.SetSurfaceForegroundPatternColor(color);
                        ogs.SetCutForegroundPatternId(solid.Id);
                        ogs.SetCutForegroundPatternColor(color);
                    }
                }
                if (p.Has("transparency")) ogs.SetSurfaceTransparency(System.Math.Max(0, System.Math.Min(100, p.GetInt("transparency", 0))));
                if (p.Has("halftone")) ogs.SetHalftone(p.GetBool("halftone", false));
            }

            foreach (var id in ids) view.SetElementOverrides(id, ogs);
            return new { viewId = view.Id.GetIdValue(), count = ids.Count };
        }

        private static Color ParseColor(string hex)
        {
            var h = hex.Trim().TrimStart('#');
            if (h.Length != 6) throw McpException.InvalidParams("color must be #RRGGBB.");
            byte Part(int i) => System.Convert.ToByte(h.Substring(i, 2), 16);
            return new Color(Part(0), Part(2), Part(4));
        }
    }
}
