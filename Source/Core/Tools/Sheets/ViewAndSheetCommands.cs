using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Sheets
{
    // Views, sheets, viewports and view images.

    internal static class SheetSupport
    {
        public const string Category = "Views and sheets";

        public static List<JsonElement> RequireItems(CommandContext context, string name)
        {
            var items = context.Params.GetArray(name)?.ToList();
            if (items == null || items.Count == 0) throw McpException.InvalidParams($"'{name}' must be an array with at least one item.");
            return items;
        }

        /// <summary>Sheet coordinates as given ('mm' default, or 'feet'), in feet.</summary>
        public static double Scale(CommandContext context)
        {
            var unit = (context.Params.GetString("units", "mm") ?? "mm").Trim().ToLowerInvariant();
            if (unit == "mm") return 1.0 / 304.8;
            if (unit == "feet" || unit == "ft") return 1.0;
            throw McpException.InvalidParams("'units' must be 'mm' or 'feet'.");
        }

        public static Dictionary<string, object> Row(long sheetId, long viewId, long viewportId) => new Dictionary<string, object>
        {
            ["sheetId"] = sheetId, ["viewId"] = viewId, ["viewportId"] = viewportId
        };

        public static Dictionary<string, object> Skip(long sheetId, long viewId, string reason) => new Dictionary<string, object>
        {
            ["sheetId"] = sheetId, ["viewId"] = viewId, ["reason"] = reason
        };

        /// <summary>
        /// Puts a view (or a schedule) on a sheet at a point. Returns the viewport id, or a reason it could
        /// not be placed.
        /// </summary>
        public static long? Place(Document doc, ViewSheet sheet, View view, XYZ point, out string reason)
        {
            reason = null;
            if (view is ViewSchedule)
                return ScheduleSheetInstance.Create(doc, sheet.Id, view.Id, point).Id.GetIdValue();

            if (!Viewport.CanAddViewToSheet(doc, sheet.Id, view.Id))
            {
                reason = "Revit cannot add this view to the sheet: it is already on a sheet, or it is a kind of view that cannot be placed.";
                return null;
            }

            var viewport = Viewport.Create(doc, sheet.Id, view.Id, point);
            if (viewport == null)
            {
                reason = "Revit did not place it. A view with nothing drawn in it cannot go on a sheet.";
                return null;
            }
            return viewport.Id.GetIdValue();
        }

        /// <summary>Runs one item of a batch so that its failure undoes only that item.</summary>
        public static bool Try(Document doc, Action step, out string reason)
        {
            reason = null;
            using (var sub = new SubTransaction(doc))
            {
                sub.Start();
                try
                {
                    step();
                    sub.Commit();
                    return true;
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is McpException || ex is InvalidOperationException)
                {
                    if (sub.HasStarted() && !sub.HasEnded()) sub.RollBack();
                    reason = ex.Message;
                    return false;
                }
            }
        }
    }

    public sealed class CreateViewsBatchCommand : ModelCommandBase
    {
        public override string Name => "create_views_batch";
        public override string Category => SheetSupport.Category;

        public override string Description =>
            "Creates several views in one step; a view that fails is skipped and reported, the others are kept. Each item of " +
            "'views' has viewType, optional name and optional viewFamilyTypeName, and by type: " +
            "floorplan, ceilingplan, structuralplan: levelName (required). " +
            "areaplan: levelName, and areaScheme (default the first scheme). " +
            "3d: nothing more. drafting: scale (default 100). " +
            "section, detail: start {x, y} and end {x, y} in mm, drawn like a section line: the view looks to the LEFT of " +
            "start to end (drawn west to east it looks north). Optional bottom and top in mm as absolute elevations (default " +
            "1 m below the lowest level to 4 m above the highest) and depth in mm (default 5000). " +
            "elevation: origin {x, y} in mm, facing 'north', 'east', 'south' or 'west' (the way it looks), and the plan that " +
            "holds the marker as hostViewId or levelName; optional scale (default 100). " +
            "Legends cannot be created by the Revit API. Example: [{\"viewType\":\"floorplan\",\"levelName\":\"Level 1\"," +
            "\"name\":\"L1 - Furniture\"},{\"viewType\":\"section\",\"start\":{\"x\":0,\"y\":5000},\"end\":{\"x\":20000,\"y\":5000}," +
            "\"name\":\"Section A\"}].";

        public override object InputSchema { get; } = ToolSchema.Create()
            .ArrayOf("views", "Array of view items, see the description.", null, required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var created = new List<Dictionary<string, object>>();
            var skipped = new List<Dictionary<string, object>>();

            foreach (var item in SheetSupport.RequireItems(context, "views"))
            {
                var kind = ToolSupport.Text(item, "viewType") ?? "";
                var name = ToolSupport.Text(item, "name");
                View view = null;

                var ok = SheetSupport.Try(doc, () =>
                {
                    view = Create(doc, item, kind.Trim().ToLowerInvariant().Replace(" ", "").Replace("_", ""));
                    if (!string.IsNullOrWhiteSpace(name)) view.Name = name.Trim();
                }, out var reason);

                if (ok)
                    created.Add(new Dictionary<string, object>
                    {
                        ["viewId"] = view.Id.GetIdValue(), ["viewName"] = view.Name, ["viewType"] = view.ViewType.ToString()
                    });
                else
                    skipped.Add(new Dictionary<string, object> { ["viewType"] = kind, ["name"] = name, ["reason"] = reason });
            }

            return new Dictionary<string, object> { ["success"] = true, ["created"] = created, ["skipped"] = skipped };
        }

        private static View Create(Document doc, JsonElement item, string kind)
        {
            switch (kind)
            {
                case "floorplan":
                    return ViewPlan.Create(doc, FamilyType(doc, item, ViewFamily.FloorPlan), Level(doc, item).Id);
                case "ceilingplan":
                    return ViewPlan.Create(doc, FamilyType(doc, item, ViewFamily.CeilingPlan), Level(doc, item).Id);
                case "structuralplan":
                    return ViewPlan.Create(doc, FamilyType(doc, item, ViewFamily.StructuralPlan), Level(doc, item).Id);
                case "areaplan":
                    return ViewPlan.CreateAreaPlan(doc, AreaScheme(doc, item), Level(doc, item).Id);
                case "3d":
                case "threed":
                    return View3D.CreateIsometric(doc, FamilyType(doc, item, ViewFamily.ThreeDimensional));
                case "drafting":
                {
                    var view = ViewDrafting.Create(doc, FamilyType(doc, item, ViewFamily.Drafting));
                    view.Scale = Scale(item);
                    return view;
                }
                case "section":
                    return ViewSection.CreateSection(doc, FamilyType(doc, item, ViewFamily.Section), SectionBox(doc, item));
                case "detail":
                    return ViewSection.CreateDetail(doc, FamilyType(doc, item, ViewFamily.Detail), SectionBox(doc, item));
                case "elevation":
                    return Elevation(doc, item);
                case "legend":
                    throw McpException.InvalidParams("Legends cannot be created by the Revit API.");
                default:
                    throw McpException.InvalidParams($"Unknown viewType '{kind}'. Use floorplan, ceilingplan, structuralplan, areaplan, 3d, drafting, section, detail or elevation.");
            }
        }

        private static Level Level(Document doc, JsonElement item)
        {
            var name = ToolSupport.Text(item, "levelName");
            if (string.IsNullOrWhiteSpace(name)) throw McpException.InvalidParams("This view type needs 'levelName'.");
            return ToolSupport.FindLevel(doc, name);
        }

        private static int Scale(JsonElement item)
        {
            var scale = (int)Math.Round(ToolSupport.Number(item, "scale", "view", 100));
            if (scale < 1) throw McpException.InvalidParams("'scale' must be 1 or more.");
            return scale;
        }

        private static ElementId FamilyType(Document doc, JsonElement item, ViewFamily family)
        {
            var types = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .Where(t => t.ViewFamily == family).ToList();
            if (types.Count == 0) throw McpException.NotFound($"The model has no view type for {family} views.");

            var wanted = ToolSupport.Text(item, "viewFamilyTypeName");
            if (string.IsNullOrWhiteSpace(wanted)) return types[0].Id;
            return (types.FirstOrDefault(t => ToolSupport.Same(t.Name, wanted))
                    ?? throw McpException.NotFound($"View type '{wanted}' not found. {family} types: {string.Join(", ", types.Select(t => t.Name))}.")).Id;
        }

        private static ElementId AreaScheme(Document doc, JsonElement item)
        {
            var schemes = new FilteredElementCollector(doc).OfClass(typeof(AreaScheme)).Cast<AreaScheme>().ToList();
            if (schemes.Count == 0) throw McpException.NotFound("The model has no area schemes.");

            var wanted = ToolSupport.Text(item, "areaScheme");
            if (string.IsNullOrWhiteSpace(wanted)) return schemes[0].Id;
            return (schemes.FirstOrDefault(s => ToolSupport.Same(s.Name, wanted))
                    ?? throw McpException.NotFound($"Area scheme '{wanted}' not found. Schemes: {string.Join(", ", schemes.Select(s => s.Name))}.")).Id;
        }

        /// <summary>
        /// The box of a section drawn from start to end and looking to the left of that direction.
        /// In the box, X runs along the line, Y is up, and Z points back at the viewer, so what is seen lies at negative Z.
        /// </summary>
        private static BoundingBoxXYZ SectionBox(Document doc, JsonElement item)
        {
            var start = ToolSupport.Point(item, "start", "section");
            var end = ToolSupport.Point(item, "end", "section");
            var a = new XYZ(start.X, start.Y, 0);
            var b = new XYZ(end.X, end.Y, 0);
            var length = a.DistanceTo(b);
            if (length < doc.Application.ShortCurveTolerance) throw McpException.InvalidParams("'start' and 'end' are the same point.");

            var elevations = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().Select(l => l.Elevation).ToList();
            var low = elevations.Count > 0 ? elevations.Min() : 0;
            var high = elevations.Count > 0 ? elevations.Max() : 0;
            var bottom = Metric.FromMm(ToolSupport.Number(item, "bottom", "section", Metric.Mm(low) - 1000));
            var top = Metric.FromMm(ToolSupport.Number(item, "top", "section", Metric.Mm(high) + 4000));
            var depth = Metric.FromMm(ToolSupport.Number(item, "depth", "section", 5000));
            if (top <= bottom) throw McpException.InvalidParams("'top' must be above 'bottom'.");
            if (depth <= 0) throw McpException.InvalidParams("'depth' must be above zero.");

            var along = (b - a).Normalize();
            var transform = Transform.Identity;
            transform.Origin = (a + b) / 2.0;
            transform.BasisX = along;
            transform.BasisY = XYZ.BasisZ;
            transform.BasisZ = along.CrossProduct(XYZ.BasisZ); // to the right of the line: towards the viewer

            return new BoundingBoxXYZ
            {
                Transform = transform,
                Min = new XYZ(-length / 2.0, bottom, -depth),
                Max = new XYZ(length / 2.0, top, 0)
            };
        }

        private static View Elevation(Document doc, JsonElement item)
        {
            var origin = ToolSupport.Point(item, "origin", "elevation");
            var facing = (ToolSupport.Text(item, "facing") ?? "").Trim().ToLowerInvariant();
            XYZ wanted;
            switch (facing)
            {
                case "north": wanted = XYZ.BasisY; break;
                case "south": wanted = -XYZ.BasisY; break;
                case "east": wanted = XYZ.BasisX; break;
                case "west": wanted = -XYZ.BasisX; break;
                default: throw McpException.InvalidParams("'facing' must be 'north', 'east', 'south' or 'west'.");
            }

            ViewPlan host;
            var hostId = ToolSupport.Long(item, "hostViewId");
            if (hostId.HasValue)
                host = ToolSupport.RequireView(doc, hostId.Value) as ViewPlan
                       ?? throw McpException.InvalidParams("'hostViewId' must be a plan view.");
            else
            {
                var level = Level(doc, item);
                host = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                           .Where(v => !v.IsTemplate && v.GenLevel != null && v.GenLevel.Id == level.Id)
                           .OrderBy(v => v.ViewType == ViewType.FloorPlan ? 0 : 1).FirstOrDefault()
                       ?? throw McpException.NotFound($"Level '{level.Name}' has no plan view to hold the elevation marker.");
            }

            var position = new XYZ(origin.X, origin.Y, host.GenLevel?.Elevation ?? 0);
            var marker = ElevationMarker.CreateElevationMarker(doc, FamilyType(doc, item, ViewFamily.Elevation), position, Scale(item));
            var view = marker.CreateElevation(doc, host.Id, 0);
            doc.Regenerate();

            // Whichever way the first elevation of a marker looks, turn the marker until it looks the way asked.
            var looking = -view.ViewDirection;
            var angle = Math.Atan2(looking.X * wanted.Y - looking.Y * wanted.X, looking.X * wanted.X + looking.Y * wanted.Y);
            if (Math.Abs(angle) > 1e-9)
                ElementTransformUtils.RotateElement(doc, marker.Id, Line.CreateBound(position, position + XYZ.BasisZ), angle);
            return view;
        }
    }

    public sealed class CreateSheetsBatchCommand : ModelCommandBase
    {
        public override string Name => "create_sheets_batch";
        public override string Category => SheetSupport.Category;

        public override string Description =>
            "Creates several sheets with one title block. titleBlockName is the title block type name (list them with " +
            "get_all_family_types, category 'Title Blocks'). 'sheets' is an array of {sheetNumber, sheetName}. A sheet number " +
            "that is already used, in the model or twice in the call, fails the whole call and nothing is created.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("titleBlockName", "Title block type name.", required: true)
            .ArrayOf("sheets", "Array of {sheetNumber, sheetName}.", null, required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var titleBlockName = context.Params.RequireString("titleBlockName");
            var titleBlocks = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_TitleBlocks)
                .Cast<FamilySymbol>().ToList();
            var titleBlock = titleBlocks.FirstOrDefault(t => ToolSupport.Same(t.Name, titleBlockName))
                             ?? titleBlocks.FirstOrDefault(t => ToolSupport.Same(t.FamilyName + ": " + t.Name, titleBlockName))
                             ?? throw McpException.NotFound($"Title block '{titleBlockName}' not found. Title blocks: {string.Join(", ", titleBlocks.Select(t => t.Name).Distinct())}.");

            var used = new HashSet<string>(new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
                .Select(s => s.SheetNumber), StringComparer.OrdinalIgnoreCase);
            var wanted = new List<KeyValuePair<string, string>>();
            foreach (var item in SheetSupport.RequireItems(context, "sheets"))
            {
                var number = ToolSupport.Text(item, "sheetNumber")?.Trim();
                if (string.IsNullOrEmpty(number)) throw McpException.InvalidParams("Every sheet needs a 'sheetNumber'.");
                if (!used.Add(number)) throw McpException.InvalidParams($"Sheet number '{number}' is already in use. Nothing was created.");
                wanted.Add(new KeyValuePair<string, string>(number, ToolSupport.Text(item, "sheetName")));
            }

            var created = new List<Dictionary<string, object>>();
            foreach (var pair in wanted)
            {
                var sheet = ViewSheet.Create(doc, titleBlock.Id);
                sheet.SheetNumber = pair.Key;
                if (!string.IsNullOrWhiteSpace(pair.Value)) sheet.Name = pair.Value.Trim();
                created.Add(new Dictionary<string, object> { ["sheetId"] = sheet.Id.GetIdValue(), ["sheetNumber"] = sheet.SheetNumber });
            }

            return new Dictionary<string, object> { ["success"] = true, ["createdSheets"] = created };
        }
    }

    public sealed class PlaceViewsOnSheetsBatchCommand : ModelCommandBase
    {
        public override string Name => "place_views_on_sheets_batch";
        public override string Category => SheetSupport.Category;

        public override string Description =>
            "Places views on sheets. 'sheets' is an array of {sheetId, views: [{viewId, x, y}]}; x, y is the centre of the " +
            "viewport on the sheet, in mm from the sheet origin (units 'feet' reads them in feet). Schedules are placed by " +
            "their top-left corner. A view that cannot be placed is reported in skipped with the reason: a view can be on " +
            "one sheet only, and an empty view cannot be placed.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .ArrayOf("sheets", "Array of {sheetId, views: [{viewId, x, y}]}.", null, required: true)
            .String("units", "'mm' (default) or 'feet'.", false, "mm")
            .Build();

        public override object Execute(CommandContext context) => Placement.Run(context, moveExisting: false);
    }

    public sealed class SetViewPlacementsOnSheetsBatchCommand : ModelCommandBase
    {
        public override string Name => "set_view_placements_on_sheets_batch";
        public override string Category => SheetSupport.Category;

        public override string Description =>
            "Sets where views sit on sheets. 'sheets' is an array of {sheetId, views: [{viewId, x, y}]}; x, y is the centre " +
            "of the viewport on the sheet in mm (units 'feet' reads them in feet). A view already on that sheet is moved " +
            "(reported in moved); a view not yet on it is placed (reported in placed). Read the current positions with " +
            "get_view_placements_on_sheet.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .ArrayOf("sheets", "Array of {sheetId, views: [{viewId, x, y}]}.", null, required: true)
            .String("units", "'mm' (default) or 'feet'.", false, "mm")
            .Build();

        public override object Execute(CommandContext context) => Placement.Run(context, moveExisting: true);
    }

    internal static class Placement
    {
        public static object Run(CommandContext context, bool moveExisting)
        {
            var doc = context.Document;
            var scale = SheetSupport.Scale(context);
            var placed = new List<Dictionary<string, object>>();
            var moved = new List<Dictionary<string, object>>();
            var skipped = new List<Dictionary<string, object>>();

            foreach (var sheetItem in SheetSupport.RequireItems(context, "sheets"))
            {
                var sheetId = ToolSupport.Long(sheetItem, "sheetId") ?? throw McpException.InvalidParams("Every item of 'sheets' needs a 'sheetId'.");
                var sheet = doc.GetElement(RevitCompat.ToElementId(sheetId)) as ViewSheet;
                if (!sheetItem.TryGetProperty("views", out var views) || views.ValueKind != JsonValueKind.Array)
                    throw McpException.InvalidParams($"Sheet {sheetId} needs 'views': [{{viewId, x, y}}].");

                foreach (var viewItem in views.EnumerateArray())
                {
                    var viewId = ToolSupport.Long(viewItem, "viewId") ?? throw McpException.InvalidParams($"Every view of sheet {sheetId} needs a 'viewId'.");
                    if (sheet == null)
                    {
                        skipped.Add(SheetSupport.Skip(sheetId, viewId, "Sheet not found."));
                        continue;
                    }
                    var view = doc.GetElement(RevitCompat.ToElementId(viewId)) as View;
                    if (view == null)
                    {
                        skipped.Add(SheetSupport.Skip(sheetId, viewId, "View not found."));
                        continue;
                    }

                    var point = new XYZ(ToolSupport.Number(viewItem, "x", "view") * scale, ToolSupport.Number(viewItem, "y", "view") * scale, 0);
                    string reason = null;
                    long? viewportId = null;
                    var wasMoved = false;

                    var ok = SheetSupport.Try(doc, () =>
                    {
                        var existing = moveExisting ? Existing(doc, sheet, view) : null;
                        if (existing is Viewport viewport)
                        {
                            viewport.SetBoxCenter(point);
                            viewportId = viewport.Id.GetIdValue();
                            wasMoved = true;
                        }
                        else if (existing is ScheduleSheetInstance schedule)
                        {
                            schedule.Point = point;
                            viewportId = schedule.Id.GetIdValue();
                            wasMoved = true;
                        }
                        else
                        {
                            viewportId = SheetSupport.Place(doc, sheet, view, point, out reason);
                        }
                    }, out var failure);

                    if (!ok || viewportId == null) skipped.Add(SheetSupport.Skip(sheetId, viewId, failure ?? reason));
                    else (wasMoved ? moved : placed).Add(SheetSupport.Row(sheetId, viewId, viewportId.Value));
                }
            }

            var result = new Dictionary<string, object> { ["success"] = true, ["placed"] = placed };
            if (moveExisting) result["moved"] = moved;
            result["skipped"] = skipped;
            return result;
        }

        private static Element Existing(Document doc, ViewSheet sheet, View view)
        {
            if (view is ViewSchedule)
                return new FilteredElementCollector(doc, sheet.Id).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
                    .FirstOrDefault(s => s.ScheduleId == view.Id);
            return sheet.GetAllViewports().Select(id => doc.GetElement(id)).OfType<Viewport>().FirstOrDefault(v => v.ViewId == view.Id);
        }
    }

    public sealed class CaptureViewCommand : QueryCommandBase
    {
        public override string Name => "capture_view";
        public override string Category => SheetSupport.Category;
        public override bool ReadOnly => false; // matches the reference: it writes an image file

        public override string Description =>
            "Captures a view as a PNG image and returns it, so the model can be looked at: after creating or changing " +
            "elements, or when asked what something looks like. With no arguments it captures the active view; viewId or " +
            "viewName picks a view or a sheet (a sheet also matches by number or 'number - name'; viewType tells views of " +
            "the same name apart). elementIds zooms the image onto those elements with a paddingMm margin, and isolate hides " +
            "everything else. The user's view is left as it was: zoom and isolate are applied and then undone.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Integer("viewId", "Element id of the view to capture. Omit for the active view.")
            .String("viewName", "View name, used when viewId is not given. Sheets also match by number or 'number - name'.")
            .Integer("pixelSize", "Image width in pixels, 256-4096. Default 1500.", false, 1500)
            .String("viewType", "With viewName, when names repeat: 'FloorPlan', 'CeilingPlan', 'Section', 'Elevation', '3D', 'Sheet'.")
            .Array("elementIds", "Element ids to zoom to, and to isolate when isolate is true.", "integer")
            .Boolean("zoomToElements", "Crop the image around elementIds. Default true when elementIds are given.")
            .Number("paddingMm", "Margin around the elements when zooming, in mm. Default 1000.", false, 1000)
            .Boolean("isolate", "Hide everything except elementIds in the image. Default false.", false, false)
            .Boolean("includeSketch", "Not available yet: accepted and ignored.", false, false)
            .Boolean("includeComments", "Not available yet: accepted and ignored.", false, false)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var args = context.Params;
            var view = Resolve(context);
            if (view.IsTemplate || !view.CanBePrinted)
                throw McpException.InvalidParams($"View '{view.Name}' cannot be captured as an image.");

            var pixels = Math.Max(256, Math.Min(args.GetInt("pixelSize", 1500), 4096));
            var ids = (args.GetElementIds("elementIds") ?? new List<ElementId>()).Where(id => doc.GetElement(id) != null).ToList();
            var isolate = args.GetBool("isolate", false) && ids.Count > 0;
            var zoom = ids.Count > 0 && args.GetBool("zoomToElements", true) && !(view is ViewSheet);
            if (args.GetBool("includeSketch", false) || args.GetBool("includeComments", false))
                context.Warnings.Add("includeSketch and includeComments are not available yet and were ignored.");

            var folder = Path.Combine(Path.GetTempPath(), "MCP", "Captures");
            Directory.CreateDirectory(folder);
            var prefix = Path.Combine(folder, "capture_" + Guid.NewGuid().ToString("N").Substring(0, 8));

            var options = new ImageExportOptions
            {
                ExportRange = ExportRange.SetOfViews,
                FilePath = prefix,
                ZoomType = ZoomFitType.FitToPage,
                FitDirection = FitDirectionType.Horizontal,
                PixelSize = pixels,
                HLRandWFViewsFileType = ImageFileType.PNG,
                ShadowViewsFileType = ImageFileType.PNG,
                ImageResolution = ImageResolution.DPI_150
            };
            options.SetViewsAndSheets(new List<ElementId> { view.Id });

            if (zoom || isolate)
            {
                // The crop and the isolation live only inside this transaction, which is rolled back.
                using (var transaction = new Transaction(doc, "MCP: capture_view"))
                {
                    transaction.Start();
                    try
                    {
                        if (isolate) view.IsolateElementsTemporary(ids);
                        if (zoom) Crop(view, ids, Metric.FromMm(Math.Max(0, args.GetDouble("paddingMm", 1000))));
                        doc.Regenerate();
                        doc.ExportImage(options);
                    }
                    finally
                    {
                        if (transaction.HasStarted() && !transaction.HasEnded()) transaction.RollBack();
                    }
                }
            }
            else
            {
                doc.ExportImage(options);
            }

            var file = new DirectoryInfo(folder).GetFiles(Path.GetFileName(prefix) + "*").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()
                       ?? throw new McpException(McpErrorCodes.RevitApiError, "Revit reported success but wrote no image file.");

            return new Dictionary<string, object>
            {
                ["message"] = $"Captured view '{view.Name}' ({view.ViewType}, id {view.Id.GetIdValue()}) at {pixels}px",
                ["viewId"] = view.Id.GetIdValue(),
                ["viewName"] = view.Name,
                ["viewType"] = view.ViewType.ToString(),
                ["files"] = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        ["path"] = file.FullName,
                        ["bytes"] = file.Length,
                        ["mimeType"] = "image/png",
                        ["base64"] = Convert.ToBase64String(File.ReadAllBytes(file.FullName))
                    }
                }
            };
        }

        private static View Resolve(CommandContext context)
        {
            var doc = context.Document;
            var id = context.Params.GetElementId("viewId");
            if (id != null && id != ElementId.InvalidElementId) return ToolSupport.RequireView(doc, id.GetIdValue());

            var name = context.Params.GetString("viewName");
            if (string.IsNullOrWhiteSpace(name)) return doc.ActiveView ?? throw McpException.InvalidParams("There is no active view.");

            var matches = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate)
                .Where(v => ToolSupport.Same(v.Name, name) ||
                            (v is ViewSheet s && (ToolSupport.Same(s.SheetNumber, name) || ToolSupport.Same(s.SheetNumber + " - " + s.Name, name))))
                .ToList();

            var type = context.Params.GetString("viewType");
            if (!string.IsNullOrWhiteSpace(type))
            {
                var wanted = type.Trim().ToLowerInvariant();
                if (wanted == "3d") wanted = "threed";
                if (wanted == "sheet") wanted = "drawingsheet";
                matches = matches.Where(v => v.ViewType.ToString().ToLowerInvariant() == wanted).ToList();
            }

            if (matches.Count == 0) throw McpException.NotFound($"View '{name}' not found. List the views with get_all_views.");
            return matches.FirstOrDefault(v => v.CanBePrinted) ?? matches[0];
        }

        /// <summary>Sets the view's crop to the box around the elements, as the view sees them, plus a margin.</summary>
        private static void Crop(View view, IList<ElementId> ids, double padding)
        {
            var crop = view.CropBox;
            if (crop == null) return;
            var toView = crop.Transform.Inverse;

            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var id in ids)
            {
                var element = view.Document.GetElement(id);
                var box = element.get_BoundingBox(view) ?? element.get_BoundingBox(null);
                if (box == null) continue;

                foreach (var x in new[] { box.Min.X, box.Max.X })
                foreach (var y in new[] { box.Min.Y, box.Max.Y })
                foreach (var z in new[] { box.Min.Z, box.Max.Z })
                {
                    var p = toView.OfPoint(box.Transform.OfPoint(new XYZ(x, y, z)));
                    minX = Math.Min(minX, p.X);
                    minY = Math.Min(minY, p.Y);
                    maxX = Math.Max(maxX, p.X);
                    maxY = Math.Max(maxY, p.Y);
                }
            }
            if (minX > maxX) return; // none of the elements has a size in this view

            crop.Min = new XYZ(minX - padding, minY - padding, crop.Min.Z);
            crop.Max = new XYZ(maxX + padding, maxY + padding, crop.Max.Z);
            view.CropBox = crop;
            view.CropBoxActive = true;
        }
    }
}
