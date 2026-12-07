using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Editing
{
    // Tools that change what is already in the model or how the active view shows it.

    internal static class EditingSupport
    {
        public const string Category = "Edit";

        public static Color Colour(ParamReader args, bool required)
        {
            if (required && (!args.Has("r") || !args.Has("g") || !args.Has("b")))
                throw McpException.InvalidParams("'r', 'g' and 'b' (0-255) are required.");
            return new Color(Channel(args, "r", 255), Channel(args, "g", 0), Channel(args, "b", 0));
        }

        private static byte Channel(ParamReader args, string name, int fallback)
        {
            var value = args.GetInt(name, fallback);
            if (value < 0 || value > 255) throw McpException.InvalidParams($"'{name}' must be 0 to 255.");
            return (byte)value;
        }

        public static int Transparency(ParamReader args)
        {
            var value = args.GetInt("transparency", 0);
            if (value < 0 || value > 100) throw McpException.InvalidParams("'transparency' must be 0 (opaque) to 100 (fully transparent).");
            return value;
        }

        public static ElementId SolidFill(Document doc)
        {
            var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                .FirstOrDefault(f => f.GetFillPattern().IsSolidFill);
            return solid?.Id ?? ElementId.InvalidElementId;
        }

        /// <summary>Line colour, solid surface colour and transparency; the cut as well when asked.</summary>
        public static OverrideGraphicSettings Overrides(Document doc, Color colour, int transparency, bool cut)
        {
            var solid = SolidFill(doc);
            var settings = new OverrideGraphicSettings();
            settings.SetProjectionLineColor(colour);
            settings.SetSurfaceForegroundPatternColor(colour);
            if (solid != ElementId.InvalidElementId) settings.SetSurfaceForegroundPatternId(solid);
            settings.SetSurfaceTransparency(transparency);
            if (cut)
            {
                settings.SetCutLineColor(colour);
                settings.SetCutForegroundPatternColor(colour);
                if (solid != ElementId.InvalidElementId) settings.SetCutForegroundPatternId(solid);
            }
            return settings;
        }

        /// <summary>
        /// A number given for a measured parameter, in Revit's internal units. unit 'mm': lengths mm, areas m2,
        /// volumes m3, angles degrees, anything else in the project's display units. 'display': everything in
        /// the project's display units. 'feet': already internal.
        /// </summary>
        public static double ToInternal(Parameter p, double number, string unit)
        {
            if (unit == "feet") return number;

            ForgeTypeId spec = null;
            try
            {
                spec = p.Definition?.GetDataType();
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // no data type: the number is taken as it is
            }
            if (spec == null) return number;

            if (unit == "mm")
            {
                if (spec == SpecTypeId.Length) return Metric.FromMm(number);
                if (spec == SpecTypeId.Area) return UnitUtils.ConvertToInternalUnits(number, UnitTypeId.SquareMeters);
                if (spec == SpecTypeId.Volume) return UnitUtils.ConvertToInternalUnits(number, UnitTypeId.CubicMeters);
                if (spec == SpecTypeId.Angle) return number * Math.PI / 180.0;
            }

            try
            {
                if (UnitUtils.IsMeasurableSpec(spec)) return UnitUtils.ConvertToInternalUnits(number, p.GetUnitTypeId());
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // not convertible: the number is taken as it is
            }
            return number;
        }

        public static bool TryNumber(JsonElement value, out double number)
        {
            number = 0;
            if (value.ValueKind == JsonValueKind.Number) return value.TryGetDouble(out number);
            return value.ValueKind == JsonValueKind.String &&
                   double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
        }
    }

    public sealed class SelectElementsCommand : QueryCommandBase
    {
        public override string Name => "select_elements";
        public override string Category => EditingSupport.Category;
        public override bool ReadOnly => false; // it changes the user's selection and can switch the view

        public override string Description =>
            "Selects elements in Revit by id, replacing the current selection: to show the user what was found, or before a " +
            "command that works on the selection. viewId optionally opens that view first. Ids that are not in the model are " +
            "left out; count is the number selected.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("elementIds", "Element ids to select.", "integer", required: true)
            .Integer("viewId", "Optional id of a view to open before selecting.")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var uidoc = context.UIDocument;
            var ids = (context.Params.GetElementIds("elementIds") ?? new List<ElementId>())
                .Where(id => doc.GetElement(id) != null).Distinct().ToList();

            var viewId = context.Params.GetElementId("viewId");
            if (viewId != null && viewId != ElementId.InvalidElementId)
            {
                var view = ToolSupport.RequireView(doc, viewId.GetIdValue());
                if (view.IsTemplate) throw McpException.InvalidParams($"'{view.Name}' is a view template and cannot be opened.");
                uidoc.ActiveView = view;
            }

            uidoc.Selection.SetElementIds(ids);
            return new Dictionary<string, object> { ["success"] = true, ["count"] = ids.Count };
        }
    }

    public sealed class ColorSplashCommand : ModelCommandBase
    {
        public override string Name => "color_splash";
        public override string Category => EditingSupport.Category;

        public override string Description =>
            "Colours elements in the active view with a graphic override: line colour and a solid surface fill in the RGB " +
            "colour given (0-255 each), with optional transparency 0 (opaque) to 100. Only the active view changes; the " +
            "elements themselves do not. count is the number of elements coloured.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("elementIds", "Element ids to colour.", "integer", required: true)
            .Integer("r", "Red, 0-255.", required: true)
            .Integer("g", "Green, 0-255.", required: true)
            .Integer("b", "Blue, 0-255.", required: true)
            .Integer("transparency", "Surface transparency, 0 (opaque) to 100. Default 0.", false, 0)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var view = doc.ActiveView ?? throw McpException.InvalidParams("There is no active view.");
            if (!view.AreGraphicsOverridesAllowed())
                throw McpException.InvalidParams($"View '{view.Name}' does not allow graphic overrides.");

            var settings = EditingSupport.Overrides(doc, EditingSupport.Colour(context.Params, true), EditingSupport.Transparency(context.Params), true);
            var count = 0;
            foreach (var id in ToolSupport.RequireIds(context.Params))
            {
                if (doc.GetElement(id) == null) continue;
                view.SetElementOverrides(id, settings);
                count++;
            }
            return new Dictionary<string, object> { ["success"] = true, ["count"] = count };
        }
    }

    public sealed class SetParametersByElementIdsCommand : ModelCommandBase
    {
        private const string UnitsNote =
            "lengths mm, areas m², volumes m³, angles degrees, other measured values in the project's display units";

        public override string Name => "set_parameters_by_element_ids";
        public override string Category => EditingSupport.Category;

        public override string Description =>
            "Sets the same parameters on several elements. 'parameters' is an object of parameter name -> value; names are " +
            "matched without regard to case. Numbers for measured parameters are read as: lengths mm, areas m2, volumes m3, " +
            "angles degrees, anything else in the project's display units (doubleInputUnit 'display' reads everything in " +
            "display units, 'feet' in Revit's internal units). A text value for a measured parameter is read as Revit " +
            "would read it when typed, e.g. '2.5 m'. Yes/No parameters take true/false; parameters that hold an element " +
            "take its id. setTypeParams: when a name is not an instance parameter, set it on the element's TYPE, which " +
            "changes every instance of that type. Each element reports what was updated and what failed with the reason; " +
            "one failure does not stop the others.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("elementIds", "Element ids to change.", "integer", required: true)
            .Object("parameters", "Object of parameter name -> value.", null, required: true)
            .Boolean("setTypeParams", "Set a name that is not an instance parameter on the element's type. Default false.", false, false)
            .String("doubleInputUnit", "'mm' (default), 'display' or 'feet'.", false, "mm")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var values = context.Params.GetObject("parameters");
            if (values == null || values.Root.ValueKind != JsonValueKind.Object || !values.Root.EnumerateObject().Any())
                throw McpException.InvalidParams("'parameters' must be an object with at least one parameter name and value.");

            var unit = (context.Params.GetString("doubleInputUnit", "mm") ?? "mm").Trim().ToLowerInvariant();
            if (unit != "mm" && unit != "display" && unit != "feet")
                throw McpException.InvalidParams("'doubleInputUnit' must be 'mm', 'display' or 'feet'.");
            var onType = context.Params.GetBool("setTypeParams", false);

            var updatedElements = new List<Dictionary<string, object>>();
            var failedElements = new List<Dictionary<string, object>>();
            var missing = new List<long>();

            foreach (var id in ToolSupport.RequireIds(context.Params))
            {
                var element = doc.GetElement(id);
                if (element == null)
                {
                    missing.Add(id.GetIdValue());
                    continue;
                }

                var updated = new List<string>();
                var failed = new List<Dictionary<string, object>>();
                foreach (var pair in values.Root.EnumerateObject())
                {
                    try
                    {
                        var parameter = ParameterHelper.Find(element, pair.Name);
                        if (parameter == null && onType) parameter = ParameterHelper.Find(element, pair.Name, true);
                        if (parameter == null) throw new InvalidOperationException("Parameter not found");
                        if (parameter.IsReadOnly) throw new InvalidOperationException("Parameter is read-only");

                        if (parameter.StorageType == StorageType.Double && EditingSupport.TryNumber(pair.Value, out var number))
                        {
                            if (!parameter.Set(EditingSupport.ToInternal(parameter, number, unit)))
                                throw new InvalidOperationException("Revit refused the value");
                        }
                        else
                        {
                            ParameterHelper.SetValue(parameter, pair.Value, Metric.Millimetres);
                        }
                        updated.Add(pair.Name);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException || ex is McpException || ex is Autodesk.Revit.Exceptions.ApplicationException)
                    {
                        failed.Add(new Dictionary<string, object> { ["parameter"] = pair.Name, ["reason"] = ex.Message });
                    }
                }

                var row = new Dictionary<string, object> { ["id"] = id.GetIdValue(), ["updated"] = updated, ["failed"] = failed };
                (updated.Count > 0 ? updatedElements : failedElements).Add(row);
            }

            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["updatedCount"] = updatedElements.Count,
                ["updatedElements"] = updatedElements,
                ["failedElements"] = failedElements,
                ["missingElements"] = missing,
                ["units"] = UnitsNote
            };
        }
    }

    public sealed class CreateViewFilterCommand : ModelCommandBase
    {
        public override string Name => "create_view_filter";
        public override string Category => EditingSupport.Category;

        public override string Description =>
            "Creates a view filter for one category and applies it to the active view with a colour override; a filter of the " +
            "same name is replaced. The filter tests one parameter with a rule: 'equals', 'contains', 'beginswith' or " +
            "'greaterthan' (default 'contains'). Number parameters are compared as numbers, lengths in mm, and take only " +
            "'equals' or 'greaterthan'; text parameters are compared as text without regard to case. The override sets the " +
            "line colour and a solid surface fill in the RGB colour (default red), transparency 0-100, and the cut as well " +
            "when applyInCut is true.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("filterName", "Name of the filter.", required: true)
            .String("category", "Category name, e.g. 'Walls'.", required: true)
            .String("parameter", "Parameter name to test.", required: true)
            .String("rule", "'equals', 'contains', 'beginswith' or 'greaterthan'.", required: true)
            .String("value", "Value to compare with.", required: true)
            .Integer("r", "Red, 0-255. Default 255.", false, 255)
            .Integer("g", "Green, 0-255. Default 0.", false, 0)
            .Integer("b", "Blue, 0-255. Default 0.", false, 0)
            .Integer("transparency", "Surface transparency 0-100. Default 0.", false, 0)
            .Boolean("applyInCut", "Colour the cut lines and cut pattern too. Default false.", false, false)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var args = context.Params;
            var view = doc.ActiveView ?? throw McpException.InvalidParams("There is no active view.");
            if (!view.AreGraphicsOverridesAllowed())
                throw McpException.InvalidParams($"View '{view.Name}' does not take filters.");

            var filterName = args.RequireString("filterName");
            var category = ToolSupport.FindCategory(doc, args.RequireString("category"));
            var parameterName = args.RequireString("parameter");
            var ruleName = (args.GetString("rule", "contains") ?? "contains").Trim().ToLowerInvariant().Replace(" ", "").Replace("_", "");
            var value = args.GetString("value", "") ?? "";

            var categories = new List<ElementId> { category.Id };
            if (!ParameterFilterUtilities.GetAllFilterableCategories().Contains(category.Id))
                throw McpException.InvalidParams($"Category '{category.Name}' cannot be used in a view filter.");

            var sample = ToolSupport.ElementsOf(doc, category).FirstOrDefault();
            var parameterId = FindFilterParameter(doc, categories, parameterName, sample, out var storage)
                              ?? throw McpException.NotFound($"'{parameterName}' is not a parameter that can filter '{category.Name}'. List them with get_category_parameters.");

            var rule = Rule(parameterId, storage, ruleName, value, sample == null ? null : ParameterHelper.Find(sample, parameterName));

            var existing = new FilteredElementCollector(doc).OfClass(typeof(ParameterFilterElement)).Cast<ParameterFilterElement>()
                .FirstOrDefault(f => ToolSupport.Same(f.Name, filterName));
            if (existing != null) doc.Delete(existing.Id);

            var filter = ParameterFilterElement.Create(doc, filterName, categories, new ElementParameterFilter(rule));
            view.AddFilter(filter.Id);
            view.SetFilterOverrides(filter.Id, EditingSupport.Overrides(doc, EditingSupport.Colour(args, false),
                EditingSupport.Transparency(args), args.GetBool("applyInCut", false)));

            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["filterName"] = filter.Name,
                ["view"] = view.Name,
                ["category"] = category.Name,
                ["parameter"] = parameterName
            };
        }

        /// <summary>The filterable parameter of the categories whose name matches, and how it stores its value.</summary>
        private static ElementId FindFilterParameter(Document doc, ICollection<ElementId> categories, string name, Element sample, out StorageType storage)
        {
            storage = StorageType.String;
            foreach (var id in ParameterFilterUtilities.GetFilterableParametersInCommon(doc, categories))
            {
                string label = null;
                var known = StorageType.None;
                var value = id.GetIdValue();

                if (value < 0)
                {
                    var builtIn = (BuiltInParameter)(int)value;
                    try
                    {
                        label = LabelUtils.GetLabelFor(builtIn);
                        known = doc.get_TypeOfStorage(builtIn);
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException)
                    {
                        continue; // a built-in parameter without a label cannot be asked for by name
                    }
                    if (!ToolSupport.Same(label, name) && !ToolSupport.Same(builtIn.ToString(), name)) continue;
                }
                else
                {
                    label = (doc.GetElement(id) as ParameterElement)?.Name;
                    if (!ToolSupport.Same(label, name)) continue;
                }

                if (known == StorageType.None)
                {
                    var onSample = sample == null ? null : ParameterHelper.Find(sample, name, true);
                    known = onSample?.StorageType ?? StorageType.String;
                }
                storage = known;
                return id;
            }
            return null;
        }

        private static FilterRule Rule(ElementId parameter, StorageType storage, string rule, string value, Parameter sample)
        {
            const double tolerance = 1e-6;
            switch (storage)
            {
                case StorageType.Double:
                {
                    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                        throw McpException.InvalidParams($"'value' must be a number for this parameter, got '{value}'.");
                    if (sample != null) number = EditingSupport.ToInternal(sample, number, "mm");
                    if (rule == "greaterthan") return ParameterFilterRuleFactory.CreateGreaterRule(parameter, number, tolerance);
                    if (rule == "equals") return ParameterFilterRuleFactory.CreateEqualsRule(parameter, number, tolerance);
                    throw McpException.InvalidParams("A number parameter takes the rule 'equals' or 'greaterthan'.");
                }
                case StorageType.Integer:
                {
                    int number;
                    if (ToolSupport.Same(value, "true") || ToolSupport.Same(value, "yes")) number = 1;
                    else if (ToolSupport.Same(value, "false") || ToolSupport.Same(value, "no")) number = 0;
                    else if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
                        throw McpException.InvalidParams($"'value' must be a whole number for this parameter, got '{value}'.");
                    if (rule == "greaterthan") return ParameterFilterRuleFactory.CreateGreaterRule(parameter, number);
                    if (rule == "equals") return ParameterFilterRuleFactory.CreateEqualsRule(parameter, number);
                    throw McpException.InvalidParams("A number parameter takes the rule 'equals' or 'greaterthan'.");
                }
                case StorageType.ElementId:
                    throw McpException.InvalidParams("A parameter that holds an element (a level, a type, a material) cannot be filtered by this tool.");
                default:
                    switch (rule)
                    {
#if REVIT2023_OR_GREATER
                        case "equals": return ParameterFilterRuleFactory.CreateEqualsRule(parameter, value);
                        case "contains": return ParameterFilterRuleFactory.CreateContainsRule(parameter, value);
                        case "beginswith": return ParameterFilterRuleFactory.CreateBeginsWithRule(parameter, value);
                        case "greaterthan": return ParameterFilterRuleFactory.CreateGreaterRule(parameter, value);
#else
                        case "equals": return ParameterFilterRuleFactory.CreateEqualsRule(parameter, value, false);
                        case "contains": return ParameterFilterRuleFactory.CreateContainsRule(parameter, value, false);
                        case "beginswith": return ParameterFilterRuleFactory.CreateBeginsWithRule(parameter, value, false);
                        case "greaterthan": return ParameterFilterRuleFactory.CreateGreaterRule(parameter, value, false);
#endif
                        default: throw McpException.InvalidParams("'rule' must be 'equals', 'contains', 'beginswith' or 'greaterthan'.");
                    }
            }
        }
    }
}
