using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core.Utilities;

namespace MCP.Core.Tools
{
    /// <summary>
    /// What the tools share: finding things by the name the model shows (case does not matter),
    /// reading points given in mm, and writing points back in mm or metres.
    /// A name that matches nothing fails with the names that do exist, so the caller can correct it
    /// without another round trip.
    /// </summary>
    internal static class ToolSupport
    {
        public static bool Same(string a, string b) =>
            string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

        public static long Id(Element e) => e.Id.GetIdValue();

        public static long Id(ElementId id) => id.GetIdValue();

        // ───────────────────────────── finding by name ─────────────────────────────

        public static Level FindLevel(Document doc, string name)
        {
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            var level = levels.FirstOrDefault(l => Same(l.Name, name));
            if (level != null) return level;
            throw McpException.NotFound($"Level '{name}' not found. Levels: {Names(levels.OrderBy(l => l.Elevation).Select(l => l.Name))}.");
        }

        public static T FindType<T>(Document doc, string name, string label) where T : ElementType
        {
            var types = new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>().ToList();
            var type = types.FirstOrDefault(t => Same(t.Name, name));
            if (type != null) return type;
            throw McpException.NotFound($"{label} '{name}' not found. {label}s: {Names(types.Select(t => t.Name))}.");
        }

        public static View FindView(Document doc, string name)
        {
            var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
            var matches = views.Where(v => Same(v.Name, name)).ToList();
            if (matches.Count == 0) throw McpException.NotFound($"View '{name}' not found. List the views with get_all_views.");
            // Several views can share a name across types: prefer one that can hold model or detail elements.
            return matches.FirstOrDefault(v => v.ViewType != ViewType.Schedule && v.ViewType != ViewType.DrawingSheet) ?? matches[0];
        }

        public static View RequireView(Document doc, long id)
        {
            return doc.GetElement(RevitCompat.ToElementId(id)) as View
                   ?? throw McpException.NotFound($"There is no view with id {id}.");
        }

        /// <summary>A category by the name Revit shows ("Walls") or its built-in name ("OST_Walls").</summary>
        public static Category FindCategory(Document doc, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw McpException.InvalidParams("A category name is required.");
            var wanted = name.Trim();

            foreach (Category category in doc.Settings.Categories)
                if (Same(category.Name, wanted)) return category;

            if (wanted.StartsWith("OST_", StringComparison.OrdinalIgnoreCase) &&
                Enum.TryParse(wanted, true, out BuiltInCategory builtIn))
            {
                try
                {
                    var category = Category.GetCategory(doc, builtIn);
                    if (category != null) return category;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // not a category of this document: reported below
                }
            }

            throw McpException.NotFound($"Category '{name}' not found. Use the name Revit shows, e.g. 'Walls', 'Doors', 'Structural Columns'.");
        }

        public static List<Element> ElementsOf(Document doc, Category category, ElementId viewId = null)
        {
            var collector = viewId == null ? new FilteredElementCollector(doc) : new FilteredElementCollector(doc, viewId);
            return collector.OfCategoryId(category.Id).WhereElementIsNotElementType().ToList();
        }

        private static string Names(IEnumerable<string> names)
        {
            var list = names.Distinct().ToList();
            return list.Count <= 40 ? string.Join(", ", list) : string.Join(", ", list.Take(40)) + $", and {list.Count - 40} more";
        }

        // ───────────────────────────── arguments ─────────────────────────────

        public static List<ElementId> RequireIds(ParamReader args, string name = "elementIds")
        {
            var ids = args.GetElementIds(name);
            if (ids == null || ids.Count == 0) throw McpException.InvalidParams($"'{name}' must list at least one element id.");
            return ids.ToList();
        }

        /// <summary>A point given as {x, y, z?} in mm, in Revit's internal feet.</summary>
        public static XYZ Point(JsonElement value, string what)
        {
            if (value.ValueKind != JsonValueKind.Object) throw McpException.InvalidParams($"{what} must be an object {{x, y, z}} in mm.");
            return Metric.FromMm(Number(value, "x", what), Number(value, "y", what), Number(value, "z", what, 0));
        }

        public static XYZ Point(JsonElement owner, string property, string what)
        {
            if (owner.ValueKind != JsonValueKind.Object || !owner.TryGetProperty(property, out var value))
                throw McpException.InvalidParams($"{what} needs '{property}': {{x, y, z}} in mm.");
            return Point(value, $"{what} '{property}'");
        }

        public static double Number(JsonElement owner, string property, string what, double? fallback = null)
        {
            if (owner.TryGetProperty(property, out var v))
            {
                if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
                if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return parsed;
            }
            if (fallback.HasValue) return fallback.Value;
            throw McpException.InvalidParams($"{what} needs a number '{property}'.");
        }

        public static string Text(JsonElement owner, string property)
        {
            return owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;
        }

        public static long? Long(JsonElement owner, string property)
        {
            if (owner.ValueKind != JsonValueKind.Object || !owner.TryGetProperty(property, out var v)) return null;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l)) return l;
            if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var parsed)) return parsed;
            return null;
        }

        // ───────────────────────────── results ─────────────────────────────

        public static Dictionary<string, object> PointMm(XYZ p) => new Dictionary<string, object>
        {
            ["x"] = Metric.Mm(p.X), ["y"] = Metric.Mm(p.Y), ["z"] = Metric.Mm(p.Z)
        };

        public static Dictionary<string, object> PointM(XYZ p) => new Dictionary<string, object>
        {
            ["x"] = Metric.Metres(p.X), ["y"] = Metric.Metres(p.Y), ["z"] = Metric.Metres(p.Z)
        };

        /// <summary>The row a list tool returns for an element it could not handle; the other rows are still returned.</summary>
        public static Dictionary<string, object> ElementError(long id, string code, string message) => new Dictionary<string, object>
        {
            ["elementId"] = id, ["status"] = "error", ["errorCode"] = code, ["message"] = message
        };
    }
}
