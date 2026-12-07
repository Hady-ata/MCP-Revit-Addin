using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using MCP.Core;

namespace MCP.Core.Utilities
{
    /// <summary>
    /// Builds element collections from a common filter vocabulary shared by get_elements,
    /// export_data and any command accepting a "filter" object:
    ///
    ///   ids              [1,2,3]                    explicit ids (other filters still apply)
    ///   category(ies)    "OST_Walls" | ["Doors","Windows"]
    ///   class            "Wall" | "FamilyInstance" | "Room" ...
    ///   viewId           only elements visible in that view
    ///   levelId/levelName
    ///   familyName / typeName
    ///   includeTypes     false (default) → instances only; true → types only
    ///   parameterFilters [{"name":"Mark","op":"equals|notEquals|contains|startsWith|greater|less|exists","value":"A1"}]
    ///
    /// Quick filters (category, class, level) run natively in Revit; name and parameter filters run
    /// in memory afterwards.
    /// </summary>
    public static class ElementQuery
    {
        private static readonly string[] ClassNamespaces =
        {
            "Autodesk.Revit.DB.", "Autodesk.Revit.DB.Architecture.", "Autodesk.Revit.DB.Structure.",
            "Autodesk.Revit.DB.Mechanical.", "Autodesk.Revit.DB.Plumbing.", "Autodesk.Revit.DB.Electrical."
        };

        public static IEnumerable<Element> Collect(CommandContext ctx, ParamReader filter)
        {
            var doc = ctx.Document;
            filter = filter ?? ctx.Params;

            var view = filter.GetElementId("viewId");
            var ids = filter.GetElementIds("ids");
            FilteredElementCollector collector;

            if (ids.Count > 0)
                collector = new FilteredElementCollector(doc, ids);
            else if (view != null)
                collector = new FilteredElementCollector(doc, view);
            else
                collector = new FilteredElementCollector(doc);

            if (filter.GetBool("includeTypes", false)) collector.WhereElementIsElementType();
            else collector.WhereElementIsNotElementType();

            // Categories
            var categories = filter.GetStringList("categories");
            if (categories.Count == 0) categories = filter.GetStringList("category");
            if (categories.Count == 1)
                collector.OfCategory(ElementResolver.ParseCategory(doc, categories[0]));
            else if (categories.Count > 1)
                collector.WherePasses(new ElementMulticategoryFilter(categories.Select(c => ElementResolver.ParseCategory(doc, c)).ToList()));

            // Class – OfClass is not supported for some API classes (e.g. Room); fall back to post-filtering.
            Type classType = null;
            var className = filter.GetString("class");
            if (!string.IsNullOrWhiteSpace(className))
            {
                classType = ResolveClass(className);
                try
                {
                    collector.OfClass(classType);
                    classType = null; // handled natively
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException)
                {
                    // keep classType for in-memory filtering below
                }
            }

            // Level
            var levelId = filter.GetElementId("levelId");
            var levelName = filter.GetString("levelName");
            if (levelId == null && !string.IsNullOrWhiteSpace(levelName))
            {
                levelId = new FilteredElementCollector(doc).OfClass(typeof(Level))
                    .FirstOrDefault(l => ElementResolver.NameEquals(l.Name, levelName))?.Id
                    ?? throw McpException.NotFound($"Level '{levelName}' not found.");
            }
            if (levelId != null) collector.WherePasses(new ElementLevelFilter(levelId));

            IEnumerable<Element> result = collector;
            if (classType != null) result = result.Where(classType.IsInstanceOfType);

            var familyName = filter.GetString("familyName");
            var typeName = filter.GetString("typeName");
            if (!string.IsNullOrWhiteSpace(familyName) || !string.IsNullOrWhiteSpace(typeName))
            {
                result = result.Where(e =>
                {
                    var t = doc.GetElement(e.GetTypeId()) as ElementType ?? e as ElementType;
                    if (t == null) return false;
                    return (string.IsNullOrWhiteSpace(familyName) || ElementResolver.NameEquals(t.FamilyName, familyName)) &&
                           (string.IsNullOrWhiteSpace(typeName) || ElementResolver.NameEquals(t.Name, typeName));
                });
            }

            foreach (var rule in filter.GetArray("parameterFilters").Select(filter.For).ToList())
            {
                var name = rule.RequireString("name");
                var op = (rule.GetString("op", "equals") ?? "equals").ToLowerInvariant();
                var value = rule.GetString("value");
                result = result.Where(e => Matches(e, name, op, value, ctx.Units));
            }

            return result;
        }

        public static Type ResolveClass(string name)
        {
            var asm = typeof(Element).Assembly;
            foreach (var ns in ClassNamespaces)
            {
                var t = asm.GetType(ns + name.Trim(), false, true);
                if (t != null && typeof(Element).IsAssignableFrom(t)) return t;
            }
            throw McpException.InvalidParams($"Unknown element class '{name}'.");
        }

        private static bool Matches(Element e, string paramName, string op, string expected, UnitConverter units)
        {
            var p = ParameterHelper.Find(e, paramName, includeType: true);
            if (op == "exists") return p != null;
            if (p == null) return op == "notequals";

            var raw = ParameterHelper.GetValue(p, units);
            var text = raw is double d ? d.ToString(CultureInfo.InvariantCulture) : raw?.ToString();
            var display = p.StorageType == StorageType.String ? p.AsString() : SafeValueString(p);

            switch (op)
            {
                case "equals":
                    return Eq(text, expected) || Eq(display, expected) || NumEq(raw, expected);
                case "notequals":
                    return !(Eq(text, expected) || Eq(display, expected) || NumEq(raw, expected));
                case "contains":
                    return Contains(text, expected) || Contains(display, expected);
                case "startswith":
                    return (text ?? string.Empty).StartsWith(expected ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
                           (display ?? string.Empty).StartsWith(expected ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                case "greater":
                    return Compare(raw, expected) > 0;
                case "less":
                    return Compare(raw, expected) < 0;
                default:
                    throw McpException.InvalidParams($"Unknown parameter filter op '{op}'.");
            }
        }

        private static bool Eq(string a, string b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

        private static bool Contains(string haystack, string needle) =>
            haystack != null && needle != null && haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

        private static bool NumEq(object raw, string expected) =>
            TryNum(raw, out var a) && double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var b) &&
            Math.Abs(a - b) < 1e-6;

        private static int Compare(object raw, string expected)
        {
            if (!TryNum(raw, out var a) ||
                !double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var b))
                return 0;
            return a.CompareTo(b);
        }

        private static bool TryNum(object raw, out double value)
        {
            switch (raw)
            {
                case double d: value = d; return true;
                case int i: value = i; return true;
                case long l: value = l; return true;
                default: value = 0; return false;
            }
        }

        private static string SafeValueString(Parameter p)
        {
            try { return p.AsValueString(); }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
        }
    }
}
