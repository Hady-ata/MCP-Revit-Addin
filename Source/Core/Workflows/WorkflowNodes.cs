using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using MCP.Core.Compat;
using MCP.Core.Scripting;

namespace MCP.Core.Workflows
{
    public sealed class NodeInput
    {
        public string Name, Label, Kind;
        public object Default;
        public bool Required;
        public string[] Options;

        public Dictionary<string, object> Describe() => new Dictionary<string, object>
        {
            ["name"] = Name, ["label"] = Label, ["kind"] = Kind, ["default"] = Default, ["required"] = Required, ["options"] = Options
        };

        /// <summary>The short form used by the guide: name:Kind=default, '?' when optional.</summary>
        public string Short() =>
            Name + ":" + Kind + (Default == null ? "" : "=" + Convert.ToString(Default, CultureInfo.InvariantCulture)) + (Required ? "" : "?");
    }

    /// <summary>The values a node was given, read as what the node needs.</summary>
    public sealed class NodeIO
    {
        private readonly IDictionary<string, object> _values;

        public NodeIO(UIApplication app, IDictionary<string, object> values)
        {
            App = app;
            _values = values;
        }

        public UIApplication App { get; }
        public UIDocument UiDoc => App.ActiveUIDocument;
        public Document Doc => UiDoc.Document;

        public object Raw(string name) => _values.TryGetValue(name, out var value) ? value : null;

        public string Text(string name) => AsText(Raw(name));

        public double Number(string name)
        {
            var value = Raw(name);
            if (value == null) return 0;
            if (value is string text)
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed
                    : throw new InvalidOperationException($"Input '{name}' must be a number, got '{text}'.");
            return Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }

        public bool Bool(string name) => Truthy(Raw(name));

        public ElementId Id(string name)
        {
            var value = Raw(name);
            if (value is IEnumerable many && !(value is string)) value = many.Cast<object>().FirstOrDefault();
            if (value == null) throw new InvalidOperationException($"Input '{name}' needs an element id.");
            return ScriptGlobals.AsId(value);
        }

        public List<ElementId> Ids(string name) => AsIds(Raw(name));

        public List<Element> Elements(string name) => Ids(name).Select(id => Doc.GetElement(id)).Where(e => e != null).ToList();

        public BuiltInCategory Category(string name)
        {
            var text = Text(name);
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException($"Input '{name}' needs a category, e.g. 'OST_Walls'.");
            var wanted = text.Trim();
            if (Enum.TryParse(wanted, true, out BuiltInCategory direct) && Enum.IsDefined(typeof(BuiltInCategory), direct)) return direct;
            foreach (Category category in Doc.Settings.Categories)
                if (string.Equals(category.Name, wanted, StringComparison.OrdinalIgnoreCase)) return category.GetBuiltInCategory();
            throw new InvalidOperationException($"Category '{text}' not found. Use a built-in name such as 'OST_Walls'.");
        }

        public static string AsText(object value)
        {
            if (value == null) return "";
            if (value is string text) return text;
            if (value is ElementId id) return id.GetIdValue().ToString(CultureInfo.InvariantCulture);
            if (value is bool flag) return flag ? "true" : "false";
            if (value is IEnumerable many) return string.Join(", ", many.Cast<object>().Select(AsText));
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        public static List<ElementId> AsIds(object value)
        {
            if (value == null) return new List<ElementId>();
            if (value is string text)
                return text.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(t => ScriptGlobals.AsId(t)).ToList();
            if (value is IEnumerable many) return many.Cast<object>().Where(v => v != null).Select(ScriptGlobals.AsId).ToList();
            return new List<ElementId> { ScriptGlobals.AsId(value) };
        }

        /// <summary>False is: false, 0, "", "false", "no", an empty list, nothing.</summary>
        public static bool Truthy(object value)
        {
            if (value == null) return false;
            if (value is bool flag) return flag;
            if (value is string text)
            {
                var t = text.Trim();
                return t.Length > 0 && !t.Equals("false", StringComparison.OrdinalIgnoreCase) && !t.Equals("no", StringComparison.OrdinalIgnoreCase) && t != "0";
            }
            if (value is ElementId) return true;
            if (value is IEnumerable many) return many.Cast<object>().Any();
            try
            {
                return Convert.ToDouble(value, CultureInfo.InvariantCulture) != 0;
            }
            catch (Exception ex) when (ex is InvalidCastException || ex is FormatException)
            {
                return true;
            }
        }

        public static int Count(object value) =>
            value == null ? 0 : value is string || !(value is IEnumerable many) ? 1 : many.Cast<object>().Count();
    }

    public sealed class NodeDef
    {
        public string Key, Title, Category, Description;
        public NodeInput[] Inputs = new NodeInput[0];
        public string[] Outputs = new string[0];

        /// <summary>True when the node changes the model, so it runs inside a transaction.</summary>
        public bool Writes;

        /// <summary>Null for the flow nodes, which the runner handles itself.</summary>
        public Func<NodeIO, Dictionary<string, object>> Run;

        public Dictionary<string, object> Describe() => new Dictionary<string, object>
        {
            ["key"] = Key, ["title"] = Title, ["category"] = Category, ["description"] = Description,
            ["inputs"] = Inputs.Select(i => i.Describe()).ToList(), ["outputs"] = Outputs
        };

        public Dictionary<string, object> Short() => new Dictionary<string, object>
        {
            ["key"] = Key, ["title"] = Title, ["inputs"] = string.Join(", ", Inputs.Select(i => i.Short())), ["outputs"] = string.Join(", ", Outputs)
        };
    }

    /// <summary>The built-in nodes of a workflow. Keys, input names and output names follow docs/reference.</summary>
    public static class WorkflowNodes
    {
        public static readonly IReadOnlyList<NodeDef> All = Build();

        public static NodeDef Find(string key) => All.FirstOrDefault(n => string.Equals(n.Key, key, StringComparison.OrdinalIgnoreCase));

        private static NodeInput In(string name, string label, string kind, object @default = null, bool required = true, string[] options = null) =>
            new NodeInput { Name = name, Label = label, Kind = kind, Default = @default, Required = required, Options = options };

        private static NodeInput Elements(string name = "elements", string label = "Elements", bool required = true) => In(name, label, "PickElements", null, required);

        private static Dictionary<string, object> Out(string name, object value) => new Dictionary<string, object> { [name] = value };

        private static List<NodeDef> Build()
        {
            var nodes = new List<NodeDef>();
            void Add(string key, string title, string category, string description, NodeInput[] inputs, string[] outputs,
                Func<NodeIO, Dictionary<string, object>> run, bool writes = false) =>
                nodes.Add(new NodeDef { Key = key, Title = title, Category = category, Description = description, Inputs = inputs, Outputs = outputs, Run = run, Writes = writes });

            // ── Input ──
            Add("input.number", "Number", "Input", "A number for other nodes.", new[] { In("value", "Value", "Number", 0.0) }, new[] { "number" },
                io => Out("number", io.Number("value")));
            Add("input.text", "Text", "Input", "A text value: a parameter name, a prefix, a mark.", new[] { In("value", "Text", "Text", "") }, new[] { "text" },
                io => Out("text", io.Text("value")));
            Add("input.bool", "Boolean", "Input", "A true or false switch.", new[] { In("value", "Value", "Bool", false) }, new[] { "value" },
                io => Out("value", io.Bool("value")));
            Add("input.category", "Category", "Input", "A Revit category, as a built-in name such as OST_Walls.", new[] { In("category", "Category", "SelectCategory") }, new[] { "category" },
                io => Out("category", io.Category("category").ToString()));
            Add("input.level", "Level", "Input", "A level, by element id.", new[] { In("level", "Level", "SelectLevel") }, new[] { "level" },
                io => Out("level", io.Id("level")));
            Add("input.familyType", "Family Type", "Input", "A loaded family type, by element id.", new[] { In("type", "Family type", "SelectFamilyType") }, new[] { "type" },
                io => Out("type", io.Id("type")));
            Add("input.view", "View", "Input", "A view, by element id.", new[] { In("view", "View", "SelectView") }, new[] { "view" },
                io => Out("view", io.Id("view")));

            // ── Collect ──
            Add("select.pick", "Select Model Elements", "Collect", "Elements given when the workflow runs, as a list of element ids.", new[] { Elements() }, new[] { "elements" },
                io => Out("elements", io.Ids("elements")));
            Add("select.current", "Current Selection", "Collect", "Whatever is selected in Revit when the workflow runs.", new NodeInput[0], new[] { "elements" },
                io => Out("elements", io.UiDoc.Selection.GetElementIds().ToList()));
            Add("collect.category", "All Elements of Category", "Collect", "Every element of a category, in the whole model or only in the active view.",
                new[] { In("category", "Category", "SelectCategory"), In("activeViewOnly", "Active view only", "Bool", false, false) }, new[] { "elements" },
                io =>
                {
                    var collector = io.Bool("activeViewOnly") ? new FilteredElementCollector(io.Doc, io.Doc.ActiveView.Id) : new FilteredElementCollector(io.Doc);
                    return Out("elements", collector.OfCategory(io.Category("category")).WhereElementIsNotElementType().ToElementIds().ToList());
                });
            Add("collect.familyType", "All Elements of Family Type", "Collect", "Every placed instance of a family type.", new[] { In("type", "Family type", "SelectFamilyType") }, new[] { "elements" },
                io =>
                {
                    var type = io.Id("type");
                    return Out("elements", new FilteredElementCollector(io.Doc).WhereElementIsNotElementType().Where(e => e.GetTypeId() == type).Select(e => e.Id).ToList());
                });
            Add("collect.level", "Elements on Level", "Collect", "Elements that belong to a level, optionally of one category.",
                new[] { In("level", "Level", "SelectLevel"), In("category", "Category", "SelectCategory", null, false) }, new[] { "elements" },
                io =>
                {
                    var level = io.Id("level");
                    var collector = new FilteredElementCollector(io.Doc).WhereElementIsNotElementType();
                    if (!string.IsNullOrWhiteSpace(io.Text("category"))) collector = collector.OfCategory(io.Category("category"));
                    return Out("elements", collector.Where(e => e.Category != null && OnLevel(e, level)).Select(e => e.Id).ToList());
                });
            Add("collect.activeView", "Elements in Active View", "Collect", "Every model element the active view shows.", new NodeInput[0], new[] { "elements" },
                io => Out("elements", new FilteredElementCollector(io.Doc, io.Doc.ActiveView.Id).WhereElementIsNotElementType()
                    .Where(e => e.Category != null && e.Category.CategoryType == CategoryType.Model).Select(e => e.Id).ToList()));
            Add("collect.levels", "All Levels", "Collect", "All levels from the lowest up, with their names.", new NodeInput[0], new[] { "levels", "names" },
                io =>
                {
                    var levels = new FilteredElementCollector(io.Doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
                    return new Dictionary<string, object> { ["levels"] = levels.Select(l => l.Id).ToList(), ["names"] = levels.Select(l => l.Name).ToList() };
                });
            Add("collect.sheets", "All Sheets", "Collect", "All sheets by number, with 'number - name' labels.", new NodeInput[0], new[] { "sheets", "names" },
                io =>
                {
                    var sheets = new FilteredElementCollector(io.Doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !s.IsPlaceholder)
                        .OrderBy(s => s.SheetNumber, StringComparer.OrdinalIgnoreCase).ToList();
                    return new Dictionary<string, object> { ["sheets"] = sheets.Select(s => s.Id).ToList(), ["names"] = sheets.Select(s => s.SheetNumber + " - " + s.Name).ToList() };
                });

            // ── Parameters ──
            Add("param.get", "Get Parameter Value", "Parameters", "Reads a parameter of each element (its own, else its type's) as text.",
                new[] { Elements(), In("parameter", "Parameter", "Text", "Mark") }, new[] { "values" },
                io => Out("values", io.Elements("elements").Select(e => ScriptGlobals.GetText(e, io.Text("parameter"))).ToList()));
            Add("param.set", "Set Parameter Value", "Parameters",
                "Writes a value to a parameter of each element. A number for a length is in mm. A list of values is given out one per element, in order.",
                new[] { Elements(), In("parameter", "Parameter", "Text", "Comments"), In("value", "Value", "Text", "") }, new[] { "elements", "failed" },
                io =>
                {
                    var value = io.Raw("value");
                    var list = value is IEnumerable many && !(value is string) ? many.Cast<object>().ToList() : null;
                    var done = new List<ElementId>();
                    var failed = new List<ElementId>();
                    var index = 0;
                    foreach (var element in io.Elements("elements"))
                    {
                        var one = list == null ? value : index < list.Count ? list[index] : null;
                        index++;
                        (one != null && ScriptGlobals.SetValue(element, io.Text("parameter"), one) ? done : failed).Add(element.Id);
                    }
                    return new Dictionary<string, object> { ["elements"] = done, ["failed"] = failed };
                }, writes: true);
            Add("filter.byParam", "Filter by Parameter", "Parameters", "Splits elements into those that match a parameter rule (in) and the others (out).",
                new[]
                {
                    Elements(), In("parameter", "Parameter", "Text", "Mark"),
                    In("operator", "Rule", "Dropdown", "equals", true, new[] { "equals", "not equals", "contains", "starts with", "greater than", "less than", "has value", "is empty" }),
                    In("value", "Value", "Text", "", false)
                }, new[] { "in", "out" },
                io =>
                {
                    var matched = new List<ElementId>();
                    var others = new List<ElementId>();
                    foreach (var element in io.Elements("elements"))
                        (Matches(element, io.Text("parameter"), io.Text("operator"), io.Text("value")) ? matched : others).Add(element.Id);
                    return new Dictionary<string, object> { ["in"] = matched, ["out"] = others };
                });
            Add("element.info", "Element Info", "Parameters", "Id, name, category, type and level of each element.", new[] { Elements() }, new[] { "info" },
                io => Out("info", io.Elements("elements").Select(e => (object)new Dictionary<string, object>
                {
                    ["id"] = e.Id.GetIdValue(), ["name"] = e.Name, ["category"] = e.Category?.Name,
                    ["type"] = io.Doc.GetElement(e.GetTypeId())?.Name, ["level"] = io.Doc.GetElement(e.LevelId)?.Name
                }).ToList()));

            // ── Modify ──
            Add("modify.move", "Move Elements", "Modify", "Moves elements by an offset in mm.",
                new[] { Elements(), In("dx", "X (mm)", "Number", 0.0), In("dy", "Y (mm)", "Number", 0.0), In("dz", "Z (mm)", "Number", 0.0) }, new[] { "elements" },
                io =>
                {
                    var ids = io.Ids("elements");
                    if (ids.Count > 0) ElementTransformUtils.MoveElements(io.Doc, ids, Offset(io));
                    return Out("elements", ids);
                }, writes: true);
            Add("modify.copy", "Copy Elements", "Modify", "Copies elements by an offset in mm and gives the copies.",
                new[] { Elements(), In("dx", "X (mm)", "Number", 1000.0), In("dy", "Y (mm)", "Number", 0.0), In("dz", "Z (mm)", "Number", 0.0) }, new[] { "copies" },
                io =>
                {
                    var ids = io.Ids("elements");
                    return Out("copies", ids.Count == 0 ? new List<ElementId>() : ElementTransformUtils.CopyElements(io.Doc, ids, Offset(io)).ToList());
                }, writes: true);
            Add("modify.delete", "Delete Elements", "Modify", "Deletes the elements and gives how many were asked for.", new[] { Elements() }, new[] { "count" },
                io =>
                {
                    var ids = io.Ids("elements").Where(id => io.Doc.GetElement(id) != null).ToList();
                    if (ids.Count > 0) io.Doc.Delete(ids);
                    return Out("count", ids.Count);
                }, writes: true);
            Add("modify.pin", "Pin / Unpin", "Modify", "Pins or unpins the elements.", new[] { Elements(), In("pin", "Pin", "Bool", true) }, new[] { "elements" },
                io =>
                {
                    var elements = io.Elements("elements");
                    foreach (var element in elements) element.Pinned = io.Bool("pin");
                    return Out("elements", elements.Select(e => e.Id).ToList());
                }, writes: true);

            // ── View ──
            Add("view.select", "Select in Revit", "View", "Makes the elements the selection in Revit.", new[] { Elements() }, new[] { "elements" },
                io =>
                {
                    var ids = io.Ids("elements").Where(id => io.Doc.GetElement(id) != null).ToList();
                    io.UiDoc.Selection.SetElementIds(ids);
                    return Out("elements", ids);
                });
            Add("view.color", "Color in View", "View", "Colours the elements in the active view: lines and a solid surface, colour as #RRGGBB.",
                new[] { Elements(), In("color", "Colour", "Text", "#E11D48") }, new[] { "elements" },
                io =>
                {
                    var colour = Colour(io.Text("color"));
                    var settings = new OverrideGraphicSettings();
                    settings.SetProjectionLineColor(colour);
                    settings.SetSurfaceForegroundPatternColor(colour);
                    var solid = new FilteredElementCollector(io.Doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>().FirstOrDefault(f => f.GetFillPattern().IsSolidFill);
                    if (solid != null) settings.SetSurfaceForegroundPatternId(solid.Id);
                    var ids = io.Ids("elements").Where(id => io.Doc.GetElement(id) != null).ToList();
                    foreach (var id in ids) io.Doc.ActiveView.SetElementOverrides(id, settings);
                    return Out("elements", ids);
                }, writes: true);
            Add("view.isolate", "Isolate in View", "View", "Temporarily isolates the elements in the active view.", new[] { Elements() }, new[] { "elements" },
                io =>
                {
                    var ids = io.Ids("elements");
                    if (ids.Count > 0) io.Doc.ActiveView.IsolateElementsTemporary(ids);
                    return Out("elements", ids);
                }, writes: true);
            Add("view.hide", "Hide in View", "View", "Hides the elements in the active view, until they are shown again.", new[] { Elements() }, new[] { "elements" },
                io =>
                {
                    var view = io.Doc.ActiveView;
                    var ids = io.Elements("elements").Where(e => e.CanBeHidden(view)).Select(e => e.Id).ToList();
                    if (ids.Count > 0) view.HideElements(ids);
                    return Out("elements", ids);
                }, writes: true);

            // ── Lists & Logic ──
            Add("list.count", "Count", "Lists & Logic", "How many items a list has.", new[] { Elements("items", "Items") }, new[] { "count" },
                io => Out("count", NodeIO.Count(io.Raw("items"))));
            Add("list.combine", "Combine Elements", "Lists & Logic", "Joins two element lists and drops repeats.", new[] { Elements("a", "A"), Elements("b", "B", false) }, new[] { "elements" },
                io => Out("elements", io.Ids("a").Concat(io.Ids("b")).GroupBy(id => id.GetIdValue()).Select(g => g.First()).ToList()));
            Add("math.op", "Math", "Lists & Logic", "a + b, a - b, a * b or a / b.",
                new[] { In("a", "A", "Number", 0.0), In("op", "Operation", "Dropdown", "+", true, new[] { "+", "-", "*", "/" }), In("b", "B", "Number", 0.0) }, new[] { "number" },
                io =>
                {
                    double a = io.Number("a"), b = io.Number("b");
                    switch (io.Text("op").Trim())
                    {
                        case "+": return Out("number", a + b);
                        case "-": return Out("number", a - b);
                        case "*": return Out("number", a * b);
                        case "/": return b == 0 ? throw new InvalidOperationException("Division by zero.") : Out("number", a / b);
                        default: throw new InvalidOperationException("'op' must be +, -, * or /.");
                    }
                });
            Add("text.format", "Format Text", "Lists & Logic", "Builds text from a pattern, e.g. \"L{0}-{1}\" with a and b.",
                new[] { In("pattern", "Pattern", "Text", "{0}-{1}"), In("a", "A", "Text", "", false), In("b", "B", "Text", "", false) }, new[] { "text" },
                io => Out("text", string.Format(CultureInfo.InvariantCulture, io.Text("pattern"), io.Text("a"), io.Text("b"))));
            Add("code.block", "C# Code Block", "Lists & Logic",
                "Your own C#, under the rules of a saved command. Read inputs with Param<T>(\"a\") or Ids(\"a\") and return a value. Inputs are a, b, c unless the node sets inputNames.",
                new[] { In("code", "Code", "Text", "var ids = Ids(\"a\");\nreturn ids.Count;"), In("a", "a", "Text", null, false), In("b", "b", "Text", null, false), In("c", "c", "Text", null, false) },
                new[] { "result" }, null, writes: true);
            Add("logic.compare", "Compare", "Lists & Logic", "Compares a with b and gives true or false. Numbers are compared as numbers, anything else as text.",
                new[] { In("a", "A", "Text", null, false), In("op", "Rule", "Dropdown", ">", true, new[] { "=", "!=", ">", "<", ">=", "<=", "contains", "is empty", "is not empty" }), In("b", "B", "Text", "0", false) },
                new[] { "result" }, io => Out("result", Compare(io.Raw("a"), io.Text("op"), io.Raw("b"))));

            // ── Flow (run by the workflow runner) ──
            Add("flow.if", "If", "Flow", "Branches on a condition: when true only 'then' is produced, when false only 'else'. Steps wired from the output that was not produced are skipped.",
                new[] { In("condition", "Condition", "Text"), In("value", "Value", "Text", null, false) }, new[] { "then", "else" }, null);
            Add("flow.merge", "Merge Branches", "Flow", "Joins the two branches of an If: passes on 'a' when it was produced, else 'b'. It still runs when one of its inputs comes from the branch not taken.",
                new[] { In("a", "A", "Text", null, false), In("b", "B", "Text", null, false) }, new[] { "value" }, null);
            Add("flow.foreach", "For Each", "Flow", "Runs one built-in node or library command once for each item of a list and collects the results. 'step' is the node key or command id; 'itemInput' the input that receives the item; 'args' its other inputs as a JSON object.",
                new[] { Elements("items", "Items"), In("step", "Step", "Dropdown"), In("itemInput", "Item input", "Text", null, false), In("args", "Other inputs", "Text", null, false) },
                new[] { "results", "errors" }, null);
            Add("flow.workflow", "Run Workflow", "Flow", "Runs another saved workflow as one step, inside the same Undo. 'workflow' is its id or exact name; 'inputs' the values for its ask-at-run inputs.",
                new[] { In("workflow", "Workflow", "Dropdown"), In("inputs", "Inputs", "Text", null, false) }, new[] { "result", "outputs" }, null);

            // ── Output ──
            Add("out.watch", "Watch", "Output", "Reports whatever flows into it in the run result, and passes it on.", new[] { In("value", "Value", "Text", null, false) }, new[] { "value" },
                io => Out("value", io.Raw("value")));
            Add("out.message", "Message Box", "Output", "Shows a message in Revit, with a value added when one is wired.",
                new[] { In("message", "Message", "Text", "Workflow finished."), In("value", "Value", "Text", null, false) }, new[] { "value" },
                io =>
                {
                    var value = io.Raw("value");
                    TaskDialog.Show("MCP workflow", io.Text("message") + (value == null ? "" : "\n\n" + NodeIO.AsText(value)));
                    return Out("value", value);
                });

            return nodes;
        }

        private static XYZ Offset(NodeIO io) => new XYZ(io.Number("dx") / 304.8, io.Number("dy") / 304.8, io.Number("dz") / 304.8);

        private static bool OnLevel(Element element, ElementId level)
        {
            if (element.LevelId == level) return true;
            foreach (var builtIn in new[]
                     {
                         BuiltInParameter.FAMILY_LEVEL_PARAM, BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM, BuiltInParameter.SCHEDULE_LEVEL_PARAM,
                         BuiltInParameter.WALL_BASE_CONSTRAINT, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, BuiltInParameter.ROOM_LEVEL_ID
                     })
            {
                var p = element.get_Parameter(builtIn);
                if (p != null && p.StorageType == StorageType.ElementId && p.AsElementId() == level) return true;
            }
            return false;
        }

        private static Color Colour(string text)
        {
            var hex = (text ?? "").Trim().TrimStart('#');
            if (hex.Length == 6 && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
                return new Color((byte)(rgb >> 16), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
            throw new InvalidOperationException($"Colour '{text}' must be #RRGGBB, e.g. #E11D48.");
        }

        private static bool Matches(Element element, string parameterName, string rule, string value)
        {
            var parameter = ScriptGlobals.FindParameter(element, parameterName);
            var text = parameter == null || !parameter.HasValue ? "" : (parameter.StorageType == StorageType.String ? parameter.AsString() : parameter.AsValueString()) ?? "";
            var wanted = value ?? "";

            switch ((rule ?? "").Trim().ToLowerInvariant())
            {
                case "equals": return string.Equals(text.Trim(), wanted.Trim(), StringComparison.OrdinalIgnoreCase);
                case "not equals": return !string.Equals(text.Trim(), wanted.Trim(), StringComparison.OrdinalIgnoreCase);
                case "contains": return text.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0;
                case "starts with": return text.StartsWith(wanted, StringComparison.OrdinalIgnoreCase);
                case "has value": return text.Trim().Length > 0;
                case "is empty": return text.Trim().Length == 0;
                case "greater than":
                case "less than":
                    if (!double.TryParse(wanted, NumberStyles.Float, CultureInfo.InvariantCulture, out var limit))
                        throw new InvalidOperationException($"'{rule}' needs a number as value, got '{value}'.");
                    var number = Number(parameter);
                    if (number == null) return false;
                    return rule.Trim().ToLowerInvariant() == "greater than" ? number.Value > limit : number.Value < limit;
                default: throw new InvalidOperationException($"Unknown rule '{rule}'.");
            }
        }

        /// <summary>A parameter's number the way the user would give it: lengths in mm, other measures in display units.</summary>
        private static double? Number(Parameter parameter)
        {
            if (parameter == null || !parameter.HasValue) return null;
            if (parameter.StorageType == StorageType.Integer) return parameter.AsInteger();
            if (parameter.StorageType == StorageType.Double)
            {
                var raw = parameter.AsDouble();
                var spec = parameter.Definition.GetDataType();
                if (spec == SpecTypeId.Length) return raw * 304.8;
                return UnitUtils.IsMeasurableSpec(spec) ? UnitUtils.ConvertFromInternalUnits(raw, parameter.GetUnitTypeId()) : raw;
            }
            return double.TryParse(parameter.AsString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : (double?)null;
        }

        private static bool Compare(object a, string rule, object b)
        {
            var left = NodeIO.AsText(a);
            var right = NodeIO.AsText(b);
            var op = (rule ?? "").Trim().ToLowerInvariant();
            if (op == "is empty") return !NodeIO.Truthy(a) && left.Trim().Length == 0 || NodeIO.Count(a) == 0;
            if (op == "is not empty") return left.Trim().Length > 0 && NodeIO.Count(a) > 0;
            if (op == "contains") return left.IndexOf(right, StringComparison.OrdinalIgnoreCase) >= 0;

            int order;
            if (double.TryParse(left, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && double.TryParse(right, NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                order = x.CompareTo(y);
            else order = string.Compare(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

            switch (op)
            {
                case "=": return order == 0;
                case "!=": return order != 0;
                case ">": return order > 0;
                case "<": return order < 0;
                case ">=": return order >= 0;
                case "<=": return order <= 0;
                default: throw new InvalidOperationException($"Unknown comparison '{rule}'.");
            }
        }
    }
}
