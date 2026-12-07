using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Export
{
    /// <summary>
    /// export_view_image – captures views/sheets to PNG/JPG/BMP/TIFF via Document.ExportImage.
    /// Read-only (no transaction – ExportImage must not run inside one).
    ///
    /// Examples:
    ///   {}                                                   (active view, PNG, 1920 px)
    ///   {"viewNames":["Level 1","{3D}"],"format":"jpg","pixelSize":3000,"resolution":300}
    ///   {"viewId":12345,"returnBase64":true}                 (also returns the image inline)
    /// Result: {"files":[{"path":"...\\Project - Floor Plan - Level 1.png","bytes":123456,"base64":"..."}]}
    /// </summary>
    public sealed class ExportViewImageCommand : QueryCommandBase
    {
        private const long MaxInlineBytes = 8L * 1024 * 1024;

        public override string Name => "export_view_image";
        public override string Category => "Export";

        public override string Description =>
            "Export view/sheet images. Views: viewIds | viewNames | viewId | viewName (default active view). format: png|jpg|bmp|tiff, " +
            "pixelSize (default 1920), resolution (72|150|300|600 dpi), folder, fileName (prefix), returnBase64 (bool, <= 8 MB each).";

        public override string ExampleParams => "{\"format\":\"png\",\"pixelSize\":1920,\"returnBase64\":false}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var views = ResolveViews(ctx);

            var format = (p.GetString("format", "png") ?? "png").ToLowerInvariant();
            ImageFileType fileType;
            string extension;
            switch (format)
            {
                case "png": fileType = ImageFileType.PNG; extension = ".png"; break;
                case "jpg":
                case "jpeg": fileType = ImageFileType.JPEGLossless; extension = ".jpg"; break;
                case "bmp": fileType = ImageFileType.BMP; extension = ".bmp"; break;
                case "tif":
                case "tiff": fileType = ImageFileType.TIFF; extension = ".tif"; break;
                default: throw McpException.InvalidParams("format must be png, jpg, bmp or tiff.");
            }

            ImageResolution resolution;
            switch (p.GetInt("resolution", 150))
            {
                case 72: resolution = ImageResolution.DPI_72; break;
                case 300: resolution = ImageResolution.DPI_300; break;
                case 600: resolution = ImageResolution.DPI_600; break;
                default: resolution = ImageResolution.DPI_150; break;
            }

            // ExportImage appends " - <view type> - <view name>" to FilePath, so FilePath is a prefix.
            var basePath = ExportPaths.Resolve(p, doc.Title, extension);
            var prefix = Path.Combine(Path.GetDirectoryName(basePath), Path.GetFileNameWithoutExtension(basePath));
            var startedUtc = DateTime.UtcNow.AddSeconds(-2);

            var options = new ImageExportOptions
            {
                ExportRange = ExportRange.SetOfViews,
                FilePath = prefix,
                ZoomType = ZoomFitType.FitToPage,
                FitDirection = FitDirectionType.Horizontal,
                PixelSize = Math.Max(64, Math.Min(p.GetInt("pixelSize", 1920), 15000)),
                HLRandWFViewsFileType = fileType,
                ShadowViewsFileType = fileType,
                ImageResolution = resolution
            };
            options.SetViewsAndSheets(views.Select(v => v.Id).ToList());

            doc.ExportImage(options);

            var directory = Path.GetDirectoryName(prefix);
            var namePrefix = Path.GetFileName(prefix);
            var files = new DirectoryInfo(directory).GetFiles(namePrefix + "*")
                .Where(f => f.LastWriteTimeUtc >= startedUtc)
                .OrderBy(f => f.Name)
                .ToList();

            if (files.Count == 0)
                throw new McpException(McpErrorCodes.RevitApiError, "Revit reported success but no image file was found.", new { folder = directory });

            var includeBase64 = p.GetBool("returnBase64", false);
            return new
            {
                views = views.Select(v => new { id = v.Id.GetIdValue(), name = v.Name }).ToList(),
                files = files.Select(f => new Dictionary<string, object>
                {
                    ["path"] = f.FullName,
                    ["bytes"] = f.Length,
                    ["mimeType"] = MimeType(extension),
                    ["base64"] = includeBase64 && f.Length <= MaxInlineBytes ? Convert.ToBase64String(File.ReadAllBytes(f.FullName)) : null
                }).ToList()
            };
        }

        private static List<View> ResolveViews(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var views = new List<View>();

            views.AddRange(p.GetElementIds("viewIds").Select(id => ElementResolver.RequireElement<View>(doc, id)));

            var names = p.GetStringList("viewNames");
            if (names.Count > 0)
            {
                var all = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
                foreach (var name in names)
                    views.Add(all.FirstOrDefault(v => ElementResolver.NameEquals(v.Name, name))
                              ?? throw McpException.NotFound($"View '{name}' not found."));
            }

            if (views.Count == 0) views.Add(ElementResolver.ResolveView(ctx));

            foreach (var v in views)
                if (v.IsTemplate || !v.CanBePrinted)
                    throw McpException.InvalidParams($"View '{v.Name}' cannot be exported as an image.");
            return views;
        }

        private static string MimeType(string ext)
        {
            switch (ext)
            {
                case ".png": return "image/png";
                case ".jpg": return "image/jpeg";
                case ".bmp": return "image/bmp";
                default: return "image/tiff";
            }
        }
    }
}
