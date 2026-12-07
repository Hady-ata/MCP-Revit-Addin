using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Export
{
    /// <summary>
    /// export_data – element data to JSON or CSV (read-only, no transaction).
    ///
    /// Element selection uses the same filters as get_elements. Columns: base fields (id, category,
    /// family, type, level) + the listed "parameters" (or every instance parameter when omitted).
    ///
    /// Examples:
    ///   {"category":"OST_Doors","format":"csv","parameters":["Mark","Width","Height","Fire Rating"]}
    ///   {"category":"OST_Rooms","format":"json","returnContent":true}
    ///   {"scheduleName":"Door Schedule","format":"csv"}     (exports a schedule view as-is)
    /// Result: {"path":"C:\\Users\\..\\MCP\\Exports\\Project_20250101_120000.csv","count":42,...}
    /// </summary>
    public sealed class ExportDataCommand : QueryCommandBase
    {
        private const int MaxInlineBytes = 1024 * 1024;

        public override string Name => "export_data";
        public override string Category => "Export";

        public override string Description =>
            "Export element data to a file. format: json | csv. Selection: same filters as get_elements, or scheduleId|scheduleName to export a schedule. " +
            "parameters: list of parameter names (default: all instance parameters), includeTypeParameters (bool), valueMode: display|raw. " +
            "Output: path | folder + fileName (default Documents\\MCP\\Exports). returnContent=true also returns the text (<= 1 MB).";

        public override string ExampleParams =>
            "{\"category\":\"OST_Doors\",\"format\":\"csv\",\"parameters\":[\"Mark\",\"Width\",\"Height\",\"Fire Rating\"]}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;

            if (p.Has("scheduleId") || p.Has("scheduleName"))
                return ExportSchedule(ctx);

            var format = (p.GetString("format", "json") ?? "json").ToLowerInvariant();
            if (format != "json" && format != "csv") throw McpException.InvalidParams("format must be json or csv.");

            var elements = ElementQuery.Collect(ctx, p).ToList();
            var display = (p.GetString("valueMode", "display") ?? "display").ToLowerInvariant() != "raw";
            var includeType = p.GetBool("includeTypeParameters", false);
            var requested = p.GetStringList("parameters");

            var columns = requested.Count > 0
                ? requested.ToList()
                : elements.SelectMany(e => e.Parameters.Cast<Parameter>()).Where(x => x.Definition != null)
                    .Select(x => x.Definition.Name).Distinct().OrderBy(n => n).ToList();

            var rows = elements.Select(e => BuildRow(e, columns, includeType, display, ctx.Units)).ToList();

            var path = ExportPaths.Resolve(p, doc.Title, "." + format);
            string content = format == "csv" ? ToCsv(rows, columns) : JsonCompat.Serialize(new
            {
                document = doc.Title,
                exportedAt = DateTime.Now.ToString("o", CultureInfo.InvariantCulture),
                units = ctx.Units.Symbol,
                count = rows.Count,
                elements = rows
            }, indented: true);

            // UTF-8 with BOM so Excel opens non-ASCII (e.g. Arabic) names correctly.
            File.WriteAllText(path, content, new UTF8Encoding(format == "csv"));

            return new Dictionary<string, object>
            {
                ["path"] = path,
                ["format"] = format,
                ["count"] = rows.Count,
                ["columns"] = columns.Count,
                ["content"] = p.GetBool("returnContent", false) && Encoding.UTF8.GetByteCount(content) <= MaxInlineBytes ? content : null
            };
        }

        private static Dictionary<string, object> BuildRow(Element e, IList<string> columns, bool includeType, bool display, UnitConverter units)
        {
            var doc = e.Document;
            var type = doc.GetElement(e.GetTypeId()) as ElementType;
            var row = new Dictionary<string, object>
            {
                ["Id"] = e.Id.GetIdValue(),
                ["UniqueId"] = e.UniqueId,
                ["Category"] = e.Category?.Name,
                ["Family"] = type?.FamilyName,
                ["Type"] = type?.Name,
                ["Level"] = e.LevelId != null && e.LevelId != ElementId.InvalidElementId ? doc.GetElement(e.LevelId)?.Name : null
            };

            foreach (var column in columns)
            {
                var parameter = ParameterHelper.Find(e, column, includeType);
                if (parameter == null) { row[column] = null; continue; }
                row[column] = display
                    ? (parameter.StorageType == StorageType.String ? parameter.AsString() : SafeValueString(parameter))
                    : ParameterHelper.GetValue(parameter, units);
            }
            return row;
        }

        private static string ToCsv(IList<Dictionary<string, object>> rows, IList<string> columns)
        {
            var headers = new List<string> { "Id", "UniqueId", "Category", "Family", "Type", "Level" };
            headers.AddRange(columns.Where(c => !headers.Contains(c)));

            var sb = new StringBuilder();
            sb.AppendLine(string.Join(",", headers.Select(Escape)));
            foreach (var row in rows)
                sb.AppendLine(string.Join(",", headers.Select(h => Escape(row.TryGetValue(h, out var v) ? Format(v) : string.Empty))));
            return sb.ToString();
        }

        private static string Format(object v) =>
            v is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : v?.ToString() ?? string.Empty;

        private static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }

        private static string SafeValueString(Parameter p)
        {
            try { return p.AsValueString(); }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
        }

        private static object ExportSchedule(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var schedule = ElementResolver.ResolveView(ctx, "scheduleId", "scheduleName") as ViewSchedule
                           ?? throw McpException.InvalidParams("The given view is not a schedule.");

            var path = ExportPaths.Resolve(p, schedule.Name, ".csv");
            var options = new ViewScheduleExportOptions
            {
                FieldDelimiter = ",",
                TextQualifier = ExportTextQualifier.DoubleQuote,
                ColumnHeaders = ExportColumnHeaders.OneRow,
                HeadersFootersBlanks = false,
                Title = false
            };
            schedule.Export(Path.GetDirectoryName(path), Path.GetFileName(path), options);

            return new Dictionary<string, object>
            {
                ["path"] = path,
                ["format"] = "csv",
                ["schedule"] = schedule.Name,
                ["content"] = p.GetBool("returnContent", false) && new FileInfo(path).Length <= MaxInlineBytes ? File.ReadAllText(path) : null
            };
        }
    }
}
