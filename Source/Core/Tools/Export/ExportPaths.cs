using System;
using System.IO;
using System.Linq;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Export
{
    /// <summary>Output location rules shared by export commands.</summary>
    internal static class ExportPaths
    {
        public static string DefaultFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MCP", "Exports");

        /// <summary>
        /// "path" (full file path) wins; otherwise "folder" (default Documents\MCP\Exports) + "fileName"
        /// (default "&lt;document&gt;_&lt;timestamp&gt;"). The extension is enforced.
        /// </summary>
        public static string Resolve(ParamReader p, string documentTitle, string extension)
        {
            string path;
            var explicitPath = p.GetString("path");
            if (!string.IsNullOrWhiteSpace(explicitPath))
            {
                path = Path.GetFullPath(explicitPath);
            }
            else
            {
                var folder = p.GetString("folder", DefaultFolder);
                var fileName = p.GetString("fileName", $"{Sanitize(documentTitle)}_{DateTime.Now:yyyyMMdd_HHmmss}");
                path = Path.Combine(Path.GetFullPath(folder), Sanitize(fileName));
            }

            if (!string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
                path += extension;

            var dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir)) throw McpException.InvalidParams("Invalid export path.");
            Directory.CreateDirectory(dir);
            return path;
        }

        public static string Sanitize(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            return new string((name ?? "export").Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        }
    }
}
