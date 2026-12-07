using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using MCP.Core.Compat;

namespace MCP.Core.Scripting
{
    /// <summary>
    /// What C# passed to execute_code, and the code of a library command, can use. The code becomes
    /// the body of <see cref="Run"/> in a class derived from this one, so everything public or
    /// protected here is in scope by its bare name: UiApp, UiDoc, Doc and the helpers.
    /// Only .NET and Revit types appear in these signatures, so compiled code needs no other reference.
    /// </summary>
    public abstract class ScriptGlobals
    {
        private IDictionary<string, object> _inputs = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        public UIApplication UiApp { get; private set; }
        public UIDocument UiDoc { get; private set; }
        public Document Doc { get; private set; }

        public abstract object Run();

        internal void Attach(UIApplication app, IDictionary<string, object> inputs)
        {
            UiApp = app;
            UiDoc = app?.ActiveUIDocument;
            Doc = UiDoc?.Document;
            if (inputs != null) _inputs = new Dictionary<string, object>(inputs, StringComparer.OrdinalIgnoreCase);
        }

        // ───────────────────────────── inputs ─────────────────────────────

        /// <summary>The value of an input of a library command, as the type asked for.</summary>
        protected T Param<T>(string name)
        {
            if (!_inputs.TryGetValue(name, out var value) || value == null)
            {
                if (typeof(T) == typeof(List<ElementId>)) return (T)(object)new List<ElementId>();
                if (typeof(T) == typeof(List<Dictionary<string, object>>)) return (T)(object)new List<Dictionary<string, object>>();
                return default(T);
            }
            return (T)Convert(value, typeof(T), name);
        }

        /// <summary>Element ids of an input that holds one id or a list of them.</summary>
        protected List<ElementId> Ids(string input) => Param<List<ElementId>>(input);

        /// <summary>Rows of a table input: one dictionary per row, keyed by column header.</summary>
        protected List<Dictionary<string, object>> Table(string input) => Param<List<Dictionary<string, object>>>(input);

        private object Convert(object value, Type type, string name)
        {
            try
            {
                if (type.IsInstanceOfType(value)) return value;
                if (type == typeof(string)) return System.Convert.ToString(value, CultureInfo.InvariantCulture);
                if (type == typeof(ElementId)) return AsId(value);
                if (type == typeof(List<ElementId>))
                    return value is IEnumerable many && !(value is string)
                        ? many.Cast<object>().Where(v => v != null).Select(AsId).ToList()
                        : new List<ElementId> { AsId(value) };
                if (type == typeof(List<Dictionary<string, object>>))
                    return ((IEnumerable)value).Cast<object>().OfType<IDictionary<string, object>>()
                        .Select(row => new Dictionary<string, object>(row)).ToList();
                if (type == typeof(bool))
                    return value is string text ? text.Equals("true", StringComparison.OrdinalIgnoreCase) || text == "1" || text.Equals("yes", StringComparison.OrdinalIgnoreCase)
                        : System.Convert.ToDouble(value, CultureInfo.InvariantCulture) != 0;
                if (type == typeof(List<string>))
                    return value is IEnumerable list && !(value is string)
                        ? list.Cast<object>().Select(v => System.Convert.ToString(v, CultureInfo.InvariantCulture)).ToList()
                        : new List<string> { System.Convert.ToString(value, CultureInfo.InvariantCulture) };
                if (type.IsEnum) return Enum.Parse(type, System.Convert.ToString(value, CultureInfo.InvariantCulture), true);

                var target = Nullable.GetUnderlyingType(type) ?? type;
                if (target == typeof(int) || target == typeof(long) || target == typeof(short))
                    return System.Convert.ChangeType(Math.Round(System.Convert.ToDouble(value, CultureInfo.InvariantCulture)), target, CultureInfo.InvariantCulture);
                return System.Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException || ex is ArgumentException)
            {
                throw new InvalidOperationException($"Input '{name}' cannot be read as {type.Name}: {ex.Message}");
            }
        }

        internal static ElementId AsId(object value) => value as ElementId ?? RevitCompat.ToElementId(ToLong(value));

        private static long ToLong(object value) =>
            value is string text ? long.Parse(text.Trim(), CultureInfo.InvariantCulture) : System.Convert.ToInt64(value, CultureInfo.InvariantCulture);

        // ───────────────────────────── helpers ─────────────────────────────

        /// <summary>An element id from its number, on every Revit version.</summary>
        protected ElementId MakeId(long value) => RevitCompat.ToElementId(value);

        /// <summary>Millimetres to Revit's internal feet.</summary>
        protected double Mm(double millimetres) => millimetres / 304.8;

        /// <summary>Revit's internal feet to millimetres.</summary>
        protected double ToMm(double feet) => feet * 304.8;

        /// <summary>A built-in category from the name Revit shows ('Walls') or its built-in name ('OST_Walls').</summary>
        protected BuiltInCategory Bic(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("A category name is required.");
            var wanted = name.Trim();
            if (Enum.TryParse(wanted, true, out BuiltInCategory direct) && Enum.IsDefined(typeof(BuiltInCategory), direct)) return direct;
            if (Enum.TryParse("OST_" + wanted.Replace(" ", ""), true, out BuiltInCategory guessed) && Enum.IsDefined(typeof(BuiltInCategory), guessed)) return guessed;

            foreach (Category category in Doc.Settings.Categories)
                if (string.Equals(category.Name, wanted, StringComparison.OrdinalIgnoreCase)) return category.GetBuiltInCategory();
            throw new InvalidOperationException($"Category '{name}' not found.");
        }

        /// <summary>
        /// Elements of a category, types left out. scope: 'Entire Project' (default), 'Active View' or 'Selection'.
        /// </summary>
        protected List<Element> Collect(string category, string scope = "Entire Project")
        {
            var builtIn = Bic(category);
            var where = (scope ?? "").Trim().ToLowerInvariant().Replace(" ", "");

            if (where == "selection")
                return UiDoc.Selection.GetElementIds().Select(id => Doc.GetElement(id))
                    .Where(e => e?.Category != null && e.Category.GetBuiltInCategory() == builtIn).ToList();

            var collector = where == "activeview" ? new FilteredElementCollector(Doc, Doc.ActiveView.Id) : new FilteredElementCollector(Doc);
            return collector.OfCategory(builtIn).WhereElementIsNotElementType().ToList();
        }

        /// <summary>A parameter by name: on the element, else on its type. Null when neither has it.</summary>
        protected Parameter P(Element element, string name) => FindParameter(element, name);

        internal static Parameter FindParameter(Element element, string name)
        {
            if (element == null || string.IsNullOrWhiteSpace(name)) return null;
            var own = Find(element, name);
            if (own != null) return own;
            var type = element.Document.GetElement(element.GetTypeId());
            return type == null ? null : Find(type, name);
        }

        private static Parameter Find(Element element, string name)
        {
            var direct = element.LookupParameter(name);
            if (direct != null) return direct;
            foreach (Parameter p in element.Parameters)
                if (string.Equals(p.Definition?.Name, name, StringComparison.OrdinalIgnoreCase)) return p;
            return null;
        }

        /// <summary>A parameter's value as text, the way Revit shows it. Empty when there is none.</summary>
        protected string Get(Element element, string name) => GetText(element, name);

        internal static string GetText(Element element, string name)
        {
            var p = FindParameter(element, name);
            if (p == null || !p.HasValue) return "";
            return (p.StorageType == StorageType.String ? p.AsString() : p.AsValueString()) ?? "";
        }

        /// <summary>
        /// Sets a parameter (on the element, else on its type). A number for a length is taken as mm; text is
        /// read as Revit would read it when typed. False when the parameter is missing, read-only or refuses.
        /// </summary>
        protected bool Set(Element element, string name, object value) => SetValue(element, name, value);

        internal static bool SetValue(Element element, string name, object value)
        {
            var p = FindParameter(element, name);
            if (p == null || p.IsReadOnly) return false;
            try
            {
                switch (p.StorageType)
                {
                    case StorageType.String:
                        return p.Set(System.Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
                    case StorageType.ElementId:
                        return p.Set(AsId(value));
                    case StorageType.Integer:
                        if (value is bool flag) return p.Set(flag ? 1 : 0);
                        if (value is string word && !double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                            return word.Equals("yes", StringComparison.OrdinalIgnoreCase) || word.Equals("true", StringComparison.OrdinalIgnoreCase) ? p.Set(1)
                                : word.Equals("no", StringComparison.OrdinalIgnoreCase) || word.Equals("false", StringComparison.OrdinalIgnoreCase) ? p.Set(0)
                                : p.SetValueString(word);
                        return p.Set((int)Math.Round(System.Convert.ToDouble(value, CultureInfo.InvariantCulture)));
                    case StorageType.Double:
                        if (value is string text && !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                            return p.SetValueString(text);
                        var number = System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
                        var spec = p.Definition.GetDataType();
                        if (spec == SpecTypeId.Length) return p.Set(number / 304.8);
                        if (UnitUtils.IsMeasurableSpec(spec)) return p.Set(UnitUtils.ConvertToInternalUnits(number, p.GetUnitTypeId()));
                        return p.Set(number);
                    default:
                        return false;
                }
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is FormatException || ex is InvalidCastException)
            {
                return false;
            }
        }

        /// <summary>Where an element is: its point, the middle of its line, else the middle of its box.</summary>
        protected XYZ PointOf(Element element)
        {
            if (element?.Location is LocationPoint point) return point.Point;
            if (element?.Location is LocationCurve curve) return curve.Curve.Evaluate(0.5, true);
            var box = element?.get_BoundingBox(null);
            return box == null ? null : (box.Min + box.Max) / 2.0;
        }
    }
}
