using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using MCP.Core.Compat;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Exports
{
    // File exports. They write files and leave the model as it is, so they are not read-only tools
    // but need no Undo step. An existing file of the same name is overwritten, as Revit does.

    internal static class ExportSupport
    {
        public const string Category = "Export";

        public static string Folder(CommandContext context)
        {
            var path = context.Params.RequireString("exportPath");
            try
            {
                path = Path.GetFullPath(path);
                Directory.CreateDirectory(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                throw McpException.InvalidParams($"'exportPath' cannot be used as a folder: {ex.Message}");
            }
            return path;
        }

        /// <summary>The sheets and views asked for, sheets first. With neither argument: every sheet when allowed.</summary>
        public static List<View> Views(CommandContext context, bool allSheetsWhenEmpty)
        {
            var doc = context.Document;
            var ids = (context.Params.GetElementIds("sheetIds") ?? new List<ElementId>())
                .Concat(context.Params.GetElementIds("viewIds") ?? new List<ElementId>()).ToList();

            if (ids.Count == 0)
            {
                if (!allSheetsWhenEmpty) throw McpException.InvalidParams("Give 'sheetIds' or 'viewIds'.");
                var sheets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
                    .Where(s => !s.IsPlaceholder && s.CanBePrinted).OrderBy(s => s.SheetNumber, StringComparer.OrdinalIgnoreCase).Cast<View>().ToList();
                if (sheets.Count == 0) throw McpException.NotFound("The model has no sheets to export.");
                return sheets;
            }

            var views = new List<View>();
            foreach (var id in ids)
            {
                var view = doc.GetElement(id) as View ?? throw McpException.NotFound($"There is no sheet or view with id {id.GetIdValue()}.");
                if (view.IsTemplate) throw McpException.InvalidParams($"'{view.Name}' is a view template and cannot be exported.");
                views.Add(view);
            }
            return views;
        }

        public static string DefaultName(View view) =>
            view is ViewSheet sheet ? sheet.SheetNumber + " - " + sheet.Name : view.Name;

        /// <summary>One file name per view: the names given, in order, else the default name of each.</summary>
        public static List<string> Names(CommandContext context, IList<View> views, bool required)
        {
            var given = context.Params.GetStringList("fileNames") ?? new List<string>();
            if (required && given.Count == 0) throw McpException.InvalidParams("'fileNames' is required: one name per sheet or view, in order.");
            if (given.Count > 0 && given.Count != views.Count)
                throw McpException.InvalidParams($"'fileNames' has {given.Count} name(s) for {views.Count} sheet(s) or view(s). Give one each, sheets first.");

            var names = new List<string>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < views.Count; i++)
            {
                var name = Clean(given.Count > 0 ? given[i] : DefaultName(views[i]));
                var unique = name;
                for (var n = 2; !used.Add(unique); n++) unique = $"{name} ({n})";
                names.Add(unique);
            }
            return names;
        }

        public static string Clean(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var clean = new string((name ?? "").Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
            return clean.Length == 0 ? "export" : clean;
        }

        public static string WithoutExtension(string name, string extension) =>
            name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - extension.Length) : name;

        public static Exception Failed(string what, string name) =>
            new McpException(McpErrorCodes.RevitApiError, $"Revit did not export {what} '{name}'.");
    }

    public abstract class ExportCommandBase : QueryCommandBase
    {
        public override string Category => ExportSupport.Category;
        public override bool ReadOnly => false;
    }

    public sealed class ExportPdfCommand : ExportCommandBase
    {
        public override string Name => "export_pdf";

        public override string Description =>
            "Exports sheets or views to PDF. sheetIds / viewIds: what to export; with neither, every sheet of the model. " +
            "File names, one way or the other: namingParameters, a list of parameter names whose values on each sheet are " +
            "joined with 'separator' (default '-'), e.g. ['Sheet Number'] gives A101.pdf and ['Sheet Number','Sheet Name'] " +
            "gives A101-Floor Plan.pdf; or fileNames, one name per sheet in order, without .pdf. With neither, a sheet is " +
            "named '<number> - <name>' and a view by its name. pdfOptions (all optional): combine (true = one PDF, named " +
            "by the single name in fileNames), quality 'low' (300 dpi), 'medium' (600), 'high' (1200) or 'ultra' (2400), " +
            "paperSize 'A0'-'A4', 'LETTER', 'TABLOID', 'ANSI_C', 'ANSI_D', 'ANSI_E', orientation 'portrait' or 'landscape' " +
            "(default: each sheet's own), zoom 10-400, center, hideCrop, hideRefs, maskLines. Returns success, count and " +
            "exportedFiles with the full paths.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("exportPath", "Folder to write to. Created when missing.", required: true)
            .Array("fileNames", "File names without .pdf, one per sheet or view in order. One name when combine is true.", "string")
            .Array("sheetIds", "Sheet ids to export.", "integer")
            .Array("viewIds", "View ids to export.", "integer")
            .Object("pdfOptions", "combine, quality, paperSize, orientation, zoom, center, hideCrop, hideRefs, maskLines.")
            .Array("namingParameters", "Parameter names whose values name each file, e.g. ['Sheet Number'].", "string")
            .String("separator", "Text between the naming parameter values. Default '-'.")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var folder = ExportSupport.Folder(context);
            var views = ExportSupport.Views(context, allSheetsWhenEmpty: true);
            var settings = context.Params.GetObject("pdfOptions");
            var combine = settings != null && settings.GetBool("combine", false);
            var given = context.Params.GetStringList("fileNames") ?? new List<string>();
            var exported = new List<string>();

            if (combine)
            {
                if (given.Count != 1) throw McpException.InvalidParams("With combine, 'fileNames' must hold the one name of the combined PDF.");
                var name = ExportSupport.Clean(ExportSupport.WithoutExtension(given[0], ".pdf"));
                var options = Options(settings, name);
                if (!doc.Export(folder, views.Select(v => v.Id).ToList(), options)) throw ExportSupport.Failed("the PDF", name);
                exported.Add(Path.Combine(folder, name + ".pdf"));
            }
            else
            {
                // One export per sheet with its own name: the name is then exactly what was asked for.
                var names = NamesFromParameters(context, views) ?? ExportSupport.Names(context, views, required: false);
                for (var i = 0; i < views.Count; i++)
                {
                    var name = ExportSupport.WithoutExtension(names[i], ".pdf");
                    if (!doc.Export(folder, new List<ElementId> { views[i].Id }, Options(settings, name)))
                        throw ExportSupport.Failed("the PDF", name);
                    exported.Add(Path.Combine(folder, name + ".pdf"));
                }
            }

            return new Dictionary<string, object> { ["success"] = true, ["count"] = exported.Count, ["exportedFiles"] = exported };
        }

        private static List<string> NamesFromParameters(CommandContext context, IList<View> views)
        {
            var parameters = context.Params.GetStringList("namingParameters");
            if (parameters == null || parameters.Count == 0) return null;
            var separator = context.Params.GetString("separator") ?? "-";

            var names = new List<string>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var view in views)
            {
                var parts = new List<string>();
                foreach (var parameterName in parameters)
                {
                    var parameter = ParameterHelper.Find(view, parameterName)
                                    ?? throw McpException.NotFound($"'{view.Name}' has no parameter '{parameterName}' to name its PDF with.");
                    var value = parameter.StorageType == StorageType.String ? parameter.AsString() : parameter.AsValueString();
                    if (!string.IsNullOrWhiteSpace(value)) parts.Add(value.Trim());
                }
                var name = ExportSupport.Clean(string.Join(separator, parts));
                var unique = name;
                for (var n = 2; !used.Add(unique); n++) unique = $"{name} ({n})";
                names.Add(unique);
            }
            return names;
        }

        private static PDFExportOptions Options(ParamReader settings, string fileName)
        {
            var options = new PDFExportOptions { Combine = true, FileName = fileName };
            if (settings == null) return options;

            switch ((settings.GetString("quality") ?? "").Trim().ToLowerInvariant())
            {
                case "": break;
                case "low": options.ExportQuality = PDFExportQualityType.DPI300; break;
                case "medium": options.ExportQuality = PDFExportQualityType.DPI600; break;
                case "high": options.ExportQuality = PDFExportQualityType.DPI1200; break;
                case "ultra": options.ExportQuality = PDFExportQualityType.DPI2400; break;
                default: throw McpException.InvalidParams("pdfOptions.quality must be 'low', 'medium', 'high' or 'ultra'.");
            }

            switch ((settings.GetString("paperSize") ?? "").Trim().ToUpperInvariant())
            {
                case "": break;
                case "A0": options.PaperFormat = ExportPaperFormat.ISO_A0; break;
                case "A1": options.PaperFormat = ExportPaperFormat.ISO_A1; break;
                case "A2": options.PaperFormat = ExportPaperFormat.ISO_A2; break;
                case "A3": options.PaperFormat = ExportPaperFormat.ISO_A3; break;
                case "A4": options.PaperFormat = ExportPaperFormat.ISO_A4; break;
                case "LETTER": options.PaperFormat = ExportPaperFormat.ANSI_A; break;
                case "TABLOID": options.PaperFormat = ExportPaperFormat.ANSI_B; break;
                case "ANSI_C": options.PaperFormat = ExportPaperFormat.ANSI_C; break;
                case "ANSI_D": options.PaperFormat = ExportPaperFormat.ANSI_D; break;
                case "ANSI_E": options.PaperFormat = ExportPaperFormat.ANSI_E; break;
                default: throw McpException.InvalidParams("pdfOptions.paperSize must be A0-A4, LETTER, TABLOID, ANSI_C, ANSI_D or ANSI_E.");
            }

            switch ((settings.GetString("orientation") ?? "").Trim().ToLowerInvariant())
            {
                case "": break;
                case "portrait": options.PaperOrientation = PageOrientationType.Portrait; break;
                case "landscape": options.PaperOrientation = PageOrientationType.Landscape; break;
                default: throw McpException.InvalidParams("pdfOptions.orientation must be 'portrait' or 'landscape'.");
            }

            if (settings.Has("zoom"))
            {
                var zoom = settings.GetInt("zoom", 100);
                if (zoom < 10 || zoom > 400) throw McpException.InvalidParams("pdfOptions.zoom must be 10 to 400.");
                options.ZoomType = ZoomType.Zoom;
                options.ZoomPercentage = zoom;
            }
            if (settings.Has("center"))
                options.PaperPlacement = settings.GetBool("center", true) ? PaperPlacementType.Center : PaperPlacementType.LowerLeft;
            if (settings.Has("hideCrop")) options.HideCropBoundaries = settings.GetBool("hideCrop", false);
            if (settings.Has("hideRefs"))
            {
                var hide = settings.GetBool("hideRefs", false);
                options.HideReferencePlane = hide;
                options.HideScopeBoxes = hide;
                options.HideUnreferencedViewTags = hide;
            }
            if (settings.Has("maskLines")) options.MaskCoincidentLines = settings.GetBool("maskLines", false);
            return options;
        }
    }

    public sealed class ExportDwgCommand : ExportCommandBase
    {
        public override string Name => "export_dwg";

        public override string Description =>
            "Exports sheets and views to DWG, one file each, with the model's current DWG export setup. Files are named by " +
            "'fileNames' (in the order sheetIds, then viewIds) or else '<sheet number> - <sheet name>' for a sheet and the " +
            "view name for a view. mergedViews true (default) writes one self-contained DWG per sheet; false writes the " +
            "sheet and one xref DWG per view placed on it. With no ids, every sheet is exported. Returns exportedFiles.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("exportPath", "Folder to write to. Created when missing.", required: true)
            .Array("fileNames", "File names without .dwg, one per sheet or view in order.", "string")
            .Array("sheetIds", "Sheet ids to export.", "integer")
            .Array("viewIds", "View ids to export.", "integer")
            .Boolean("mergedViews", "One self-contained DWG per sheet (true, default) or sheet plus xrefs (false).", false, true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var folder = ExportSupport.Folder(context);
            var views = ExportSupport.Views(context, allSheetsWhenEmpty: true);
            var names = ExportSupport.Names(context, views, required: false);

            var options = DWGExportOptions.GetPredefinedOptions(doc, ActiveSetup(doc)) ?? new DWGExportOptions();
            options.MergedViews = context.Params.GetBool("mergedViews", true);

            var exported = new List<string>();
            for (var i = 0; i < views.Count; i++)
            {
                var name = ExportSupport.WithoutExtension(names[i], ".dwg");
                if (!doc.Export(folder, name, new List<ElementId> { views[i].Id }, options)) throw ExportSupport.Failed("the DWG", name);
                exported.Add(Path.Combine(folder, name + ".dwg"));
            }

            return new Dictionary<string, object>
            {
                ["success"] = true, ["count"] = exported.Count, ["filesExported"] = exported.Count, ["exportedFiles"] = exported
            };
        }

        private static string ActiveSetup(Document doc)
        {
            var active = ExportDWGSettings.GetActivePredefinedSettings(doc);
            return active?.Name ?? string.Empty;
        }
    }

    public sealed class ExportDwfxCommand : ExportCommandBase
    {
        public override string Name => "export_dwf_x";

        public override string Description =>
            "Exports sheets or views to DWFx, one file each, named by 'fileNames' in the order sheetIds, then viewIds.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("exportPath", "Folder to write to. Created when missing.", required: true)
            .Array("fileNames", "File names without .dwfx, one per sheet or view in order.", "string", required: true)
            .Array("sheetIds", "Sheet ids to export.", "integer")
            .Array("viewIds", "View ids to export.", "integer")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var folder = ExportSupport.Folder(context);
            var views = ExportSupport.Views(context, allSheetsWhenEmpty: false);
            var names = ExportSupport.Names(context, views, required: true);

            var exported = new List<string>();
            for (var i = 0; i < views.Count; i++)
            {
                var name = ExportSupport.WithoutExtension(names[i], ".dwfx");
                var set = new ViewSet();
                set.Insert(views[i]);
                if (!doc.Export(folder, name, set, new DWFXExportOptions())) throw ExportSupport.Failed("the DWFx", name);
                exported.Add(Path.Combine(folder, name + ".dwfx"));
            }

            return new Dictionary<string, object>
            {
                ["success"] = true, ["count"] = exported.Count, ["filesExported"] = exported.Count, ["exportedFiles"] = exported
            };
        }
    }

    public sealed class ExportIfcCommand : ExportCommandBase
    {
        public override string Name => "export_ifc";

        public override string Description =>
            "Exports to IFC what each of the given views shows, one file per view, with Revit's default IFC settings. " +
            "Files are named by 'fileNames' in order, or else by the view name.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("exportPath", "Folder to write to. Created when missing.", required: true)
            .Array("viewIds", "View ids to export.", "integer", required: true)
            .Array("fileNames", "File names without .ifc, one per view in order.", "string")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var folder = ExportSupport.Folder(context);
            var views = ExportSupport.Views(context, allSheetsWhenEmpty: false);
            var names = ExportSupport.Names(context, views, required: false);
            var exported = new List<string>();

            // Revit only exports IFC inside a transaction. Nothing in the model is meant to change, so it is rolled back.
            using (var transaction = new Transaction(doc, "MCP: export_ifc"))
            {
                transaction.Start();
                try
                {
                    for (var i = 0; i < views.Count; i++)
                    {
                        var name = ExportSupport.WithoutExtension(names[i], ".ifc");
                        var options = new IFCExportOptions { FilterViewId = views[i].Id };
                        if (!doc.Export(folder, name, options)) throw ExportSupport.Failed("the IFC", name);
                        exported.Add(Path.Combine(folder, name + ".ifc"));
                    }
                }
                finally
                {
                    if (transaction.HasStarted() && !transaction.HasEnded()) transaction.RollBack();
                }
            }

            return new Dictionary<string, object>
            {
                ["success"] = true, ["viewsExported"] = views.Count, ["filesExported"] = exported.Count, ["exportedFiles"] = exported
            };
        }
    }

    public sealed class ExportNwcCommand : ExportCommandBase
    {
        public override string Name => "export_nwc";

        public override string Description =>
            "Exports views to Navisworks NWC, one file per view, named by 'fileNames' in order. Use 3D views. Needs the " +
            "Navisworks NWC Export Utility installed for this Revit version.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("exportPath", "Folder to write to. Created when missing.", required: true)
            .Array("fileNames", "File names without .nwc, one per view in order.", "string", required: true)
            .Array("viewIds", "View ids to export.", "integer", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            if (!OptionalFunctionalityUtils.IsNavisworksExporterAvailable())
                throw McpException.InvalidParams($"The Navisworks NWC exporter is not installed for this Revit version. Install 'Navisworks NWC Export Utility' for Revit {doc.Application.VersionNumber} and try again.");

            var folder = ExportSupport.Folder(context);
            var views = ExportSupport.Views(context, allSheetsWhenEmpty: false);
            var names = ExportSupport.Names(context, views, required: true);

            var exported = new List<string>();
            for (var i = 0; i < views.Count; i++)
            {
                var name = ExportSupport.WithoutExtension(names[i], ".nwc");
                var options = new NavisworksExportOptions { ExportScope = NavisworksExportScope.View, ViewId = views[i].Id };
                doc.Export(folder, name, options);
                exported.Add(Path.Combine(folder, name + ".nwc"));
            }

            return new Dictionary<string, object>
            {
                ["success"] = true, ["count"] = exported.Count, ["filesExported"] = exported.Count, ["exportedFiles"] = exported
            };
        }
    }

    public sealed class PostRevitCommandCommand : QueryCommandBase
    {
        private const string Hint =
            "Run one with action 'post' and command = the name. Buttons of add-ins are not in this list.";

        public override string Name => "post_revit_command";
        public override string Category => "Revit UI";
        public override bool ReadOnly => false;

        public override string Description =>
            "Starts one of Revit's own commands as if the user had clicked it on the ribbon: the way to reach tools the API " +
            "cannot drive, e.g. Wall, AlignedDimension, TagAllNotTagged, PurgeUnused, VisibilityOrGraphics, ThinLines. " +
            "action 'list' with 'search' finds the exact name; action 'post' (default) with 'command' starts it, by its " +
            "name or by a command id such as 'ID_OBJECTS_WALL'. The command starts after this call returns, and may open a " +
            "dialog or wait for the user to pick. It is NOT covered by 'Preview AI changes': ask the user before posting " +
            "a command that changes or saves the model (purge, synchronize, save, delete). Prefer the other tools when " +
            "they can do the job.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("action", "'post' (default) or 'list'.", false, "post")
            .String("command", "post: the command name, e.g. 'Wall', 'TagAllNotTagged', or a command id like 'ID_OBJECTS_WALL'.")
            .String("search", "list: words that must all appear in the name, e.g. 'tag', 'dimension'.")
            .Integer("limit", "list: most names to return. Default 40.", false, 40)
            .Build();

        public override object Execute(CommandContext context)
        {
            var args = context.Params;
            var action = (args.GetString("action", "post") ?? "post").Trim().ToLowerInvariant();

            if (action == "list")
            {
                var words = (args.GetString("search") ?? "").Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
                var names = Enum.GetNames(typeof(PostableCommand))
                    .Where(n => words.All(w => n.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0))
                    .OrderBy(n => n.Length).ThenBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                var limit = Math.Max(1, args.GetInt("limit", 40));
                return new Dictionary<string, object>
                {
                    ["status"] = "success", ["total"] = names.Count, ["commands"] = names.Take(limit).ToList(), ["hint"] = Hint
                };
            }

            if (action != "post") throw McpException.InvalidParams("'action' must be 'post' or 'list'.");

            var name = args.GetString("command");
            if (string.IsNullOrWhiteSpace(name)) throw McpException.InvalidParams("'command' is required for action 'post'. Find the name with action 'list'.");
            name = name.Trim();

            RevitCommandId id = null;
            if (Enum.TryParse(name, true, out PostableCommand postable) && Enum.IsDefined(typeof(PostableCommand), postable))
                id = RevitCommandId.LookupPostableCommandId(postable);
            if (id == null) id = RevitCommandId.LookupCommandId(name);
            if (id == null) throw McpException.NotFound($"Revit has no command '{name}'. Find the name with action 'list' and a search word.");

            var app = context.UIApplication;
            if (!app.CanPostCommand(id))
                throw McpException.InvalidParams($"Revit cannot start '{name}' now: it is not available in this view or state, or another command is waiting to start.");

            app.PostCommand(id);
            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["command"] = name,
                ["commandId"] = id.Name,
                ["message"] = "The command starts when this call has returned. It may open a dialog or wait for the user to pick."
            };
        }
    }
}
