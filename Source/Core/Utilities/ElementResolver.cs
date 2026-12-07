using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using MCP.Core.Compat;
using MCP.Core;

namespace MCP.Core.Utilities
{
    /// <summary>
    /// Resolves the "things" commands need (levels, types, family symbols, views, categories) from
    /// either an id ("levelId") or a name ("levelName"), with sensible fallbacks and clear errors.
    /// Name matching is case-insensitive and also accepts "Family Name: Type Name".
    /// </summary>
    public static class ElementResolver
    {
        // ───────────────────────────── elements ─────────────────────────────

        public static Element RequireElement(Document doc, ElementId id)
        {
            var e = id == null ? null : doc.GetElement(id);
            if (e == null) throw McpException.NotFound($"Element {id.GetIdValue()} was not found.");
            return e;
        }

        public static T RequireElement<T>(Document doc, ElementId id) where T : Element
        {
            var e = RequireElement(doc, id);
            if (e is T t) return t;
            throw McpException.InvalidParams($"Element {id.GetIdValue()} is a {e.GetType().Name}, expected {typeof(T).Name}.");
        }

        public static List<Element> RequireElements(Document doc, IEnumerable<ElementId> ids) =>
            ids.Select(id => RequireElement(doc, id)).ToList();

        // ───────────────────────────── levels ─────────────────────────────

        /// <summary>
        /// Resolves "{prefix}Id"/"{prefix}Name" (default "levelId"/"levelName"). Fallback when
        /// optional: the active view's level, otherwise the lowest level in the model.
        /// </summary>
        public static Level ResolveLevel(CommandContext ctx, string prefix = "level", bool required = true)
        {
            var doc = ctx.Document;
            var id = ctx.Params.GetElementId(prefix + "Id");
            if (id != null) return RequireElement<Level>(doc, id);

            var name = ctx.Params.GetString(prefix + "Name") ?? ctx.Params.GetString(prefix);
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();

            if (!string.IsNullOrWhiteSpace(name))
            {
                var match = levels.FirstOrDefault(l => NameEquals(l.Name, name));
                if (match == null)
                    throw McpException.NotFound($"Level '{name}' not found.", new { available = levels.Select(l => l.Name).ToList() });
                return match;
            }

            if (!required) return null;

            var viewLevel = ctx.UIDocument?.ActiveView?.GenLevel;
            if (viewLevel != null && prefix == "level") return viewLevel;
            if (levels.Count == 0) throw McpException.NotFound("The model contains no levels.");
            if (prefix != "level")
                throw McpException.InvalidParams($"'{prefix}Id' or '{prefix}Name' is required.");
            return levels[0];
        }

        // ───────────────────────────── types ─────────────────────────────

        /// <summary>
        /// Resolves an element type of class <typeparamref name="T"/> from "typeId"/"typeName".
        /// When neither is given the document default for <paramref name="defaultGroup"/> is used,
        /// otherwise the first type found.
        /// </summary>
        public static T ResolveType<T>(CommandContext ctx, ElementTypeGroup? defaultGroup = null,
                                       string idKey = "typeId", string nameKey = "typeName",
                                       Func<T, bool> filter = null) where T : ElementType
        {
            var doc = ctx.Document;
            var id = ctx.Params.GetElementId(idKey);
            if (id != null) return RequireElement<T>(doc, id);

            var candidates = new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>()
                .Where(t => filter == null || filter(t)).ToList();

            var name = ctx.Params.GetString(nameKey);
            if (!string.IsNullOrWhiteSpace(name))
            {
                var match = candidates.FirstOrDefault(t => TypeNameMatches(t, name));
                if (match == null)
                    throw McpException.NotFound($"{typeof(T).Name} '{name}' not found.",
                        new { available = candidates.Select(FullTypeName).Take(100).ToList() });
                return match;
            }

            if (defaultGroup.HasValue)
            {
                var defId = doc.GetDefaultElementTypeId(defaultGroup.Value);
                if (defId != null && defId != ElementId.InvalidElementId && doc.GetElement(defId) is T def &&
                    (filter == null || filter(def)))
                    return def;
            }

            return candidates.FirstOrDefault()
                   ?? throw McpException.NotFound($"No {typeof(T).Name} available in the model.");
        }

        /// <summary>
        /// Resolves a loadable-family type from "typeId" or "familyName"/"typeName" limited to
        /// <paramref name="categories"/> (empty = any). The symbol is activated if necessary
        /// (requires an open transaction, which Auto-mode commands always have).
        /// </summary>
        public static FamilySymbol ResolveFamilySymbol(CommandContext ctx, params BuiltInCategory[] categories)
        {
            var doc = ctx.Document;
            FamilySymbol symbol;
            var id = ctx.Params.GetElementId("typeId") ?? ctx.Params.GetElementId("symbolId");

            if (id != null)
            {
                symbol = RequireElement<FamilySymbol>(doc, id);
            }
            else
            {
                var collector = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol));
                if (categories.Length == 1) collector.OfCategory(categories[0]);
                else if (categories.Length > 1)
                    collector.WherePasses(new ElementMulticategoryFilter(categories.ToList()));

                var symbols = collector.Cast<FamilySymbol>().ToList();
                var family = ctx.Params.GetString("familyName");
                var type = ctx.Params.GetString("typeName");

                symbol = symbols.FirstOrDefault(s =>
                    (string.IsNullOrWhiteSpace(family) || NameEquals(s.FamilyName, family)) &&
                    (string.IsNullOrWhiteSpace(type) || TypeNameMatches(s, type)));

                if (symbol == null)
                {
                    throw McpException.NotFound(
                        $"No family type matches familyName='{family}' typeName='{type}'" +
                        (categories.Length > 0 ? $" in {string.Join(", ", categories)}." : "."),
                        new { available = symbols.Select(FullTypeName).Take(100).ToList() });
                }
            }

            if (!symbol.IsActive)
            {
                symbol.Activate();
                doc.Regenerate();
            }
            return symbol;
        }

        // ───────────────────────────── views ─────────────────────────────

        public static View ResolveView(CommandContext ctx, string idKey = "viewId", string nameKey = "viewName", bool required = true)
        {
            var doc = ctx.Document;
            var id = ctx.Params.GetElementId(idKey);
            if (id != null) return RequireElement<View>(doc, id);

            var name = ctx.Params.GetString(nameKey);
            if (!string.IsNullOrWhiteSpace(name))
            {
                var view = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                    .FirstOrDefault(v => !v.IsTemplate && NameEquals(v.Name, name));
                return view ?? throw McpException.NotFound($"View '{name}' not found.");
            }

            if (!required) return null;
            return ctx.UIDocument?.ActiveView ?? throw McpException.InvalidParams("No active view; pass 'viewId' or 'viewName'.");
        }

        public static ViewFamilyType ResolveViewFamilyType(Document doc, ViewFamily family, string name = null)
        {
            var types = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .Where(t => t.ViewFamily == family).ToList();
            var match = string.IsNullOrWhiteSpace(name) ? types.FirstOrDefault() : types.FirstOrDefault(t => NameEquals(t.Name, name));
            return match ?? throw McpException.NotFound($"No view family type for {family}{(name == null ? "" : $" named '{name}'")}.");
        }

        // ───────────────────────────── categories ─────────────────────────────

        /// <summary>Accepts "OST_Walls", "Walls", or a localized category name.</summary>
        public static BuiltInCategory ParseCategory(Document doc, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw McpException.InvalidParams("Category name is empty.");
            var v = value.Trim();

            if (Enum.TryParse(v, true, out BuiltInCategory bic) && bic != BuiltInCategory.INVALID) return bic;
            if (Enum.TryParse("OST_" + v.Replace(" ", string.Empty), true, out bic) && bic != BuiltInCategory.INVALID) return bic;

            foreach (Category c in doc.Settings.Categories)
            {
                if (NameEquals(c.Name, v))
                {
                    var b = c.GetBuiltInCategory();
                    if (b != BuiltInCategory.INVALID) return b;
                }
            }
            throw McpException.InvalidParams($"Unknown category '{value}'. Use a BuiltInCategory such as 'OST_Walls'.");
        }

        // ───────────────────────────── naming helpers ─────────────────────────────

        public static bool NameEquals(string a, string b) =>
            string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

        public static string FullTypeName(ElementType t) =>
            string.IsNullOrEmpty(t.FamilyName) ? t.Name : $"{t.FamilyName}: {t.Name}";

        private static bool TypeNameMatches(ElementType t, string name) =>
            NameEquals(t.Name, name) || NameEquals(FullTypeName(t), name);

        /// <summary>Returns the UIDocument or throws (for UI-level operations such as selection).</summary>
        public static UIDocument RequireUIDocument(CommandContext ctx) =>
            ctx.UIDocument ?? throw McpException.NoDocument();
    }
}
