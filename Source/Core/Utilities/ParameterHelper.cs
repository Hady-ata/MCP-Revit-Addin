using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core;

namespace MCP.Core.Utilities
{
    /// <summary>
    /// Reading and writing Revit parameters in a client-friendly way.
    ///
    /// Lookup order for a parameter identifier:
    ///   1. BuiltInParameter name ("ALL_MODEL_INSTANCE_COMMENTS")
    ///   2. Shared parameter GUID
    ///   3. Display name ("Comments") – instance first, then (optionally) the element's type
    ///
    /// Value conversion when setting (by StorageType):
    ///   String    → any JSON value as text
    ///   Integer   → number / boolean (Yes/No) / numeric string
    ///   ElementId → integer id
    ///   Double    → number: Length specs use the request "units", Angle specs use degrees,
    ///               every other spec uses the parameter's display unit;
    ///               string: parsed by Revit using project units (SetValueString), e.g. "3' 6\"" or "1200 mm"
    /// </summary>
    public static class ParameterHelper
    {
        public static Parameter Find(Element element, string identifier, bool includeType = false)
        {
            if (element == null || string.IsNullOrWhiteSpace(identifier)) return null;
            var id = identifier.Trim();

            if (Enum.TryParse(id, true, out BuiltInParameter bip) && Enum.IsDefined(typeof(BuiltInParameter), bip))
            {
                var p = element.get_Parameter(bip);
                if (p != null) return p;
            }

            if (Guid.TryParse(id, out var guid))
            {
                var p = element.get_Parameter(guid);
                if (p != null) return p;
            }

            var byName = element.LookupParameter(id);
            if (byName != null) return byName;

            // Case-insensitive fallback.
            foreach (Parameter p in element.Parameters)
                if (ElementResolver.NameEquals(p.Definition?.Name, id)) return p;

            if (includeType)
            {
                var type = element.Document.GetElement(element.GetTypeId());
                if (type != null) return Find(type, id, false);
            }
            return null;
        }

        /// <summary>Serialisable description of a parameter value.</summary>
        public static Dictionary<string, object> Describe(Parameter p, UnitConverter units)
        {
            var d = new Dictionary<string, object>
            {
                ["name"] = p.Definition?.Name,
                ["storageType"] = p.StorageType.ToString(),
                ["readOnly"] = p.IsReadOnly,
                ["value"] = GetValue(p, units),
                ["displayValue"] = SafeValueString(p)
            };
            if (p.IsShared) d["guid"] = p.GUID.ToString();
            if (p.Definition is InternalDefinition internalDef && internalDef.BuiltInParameter != BuiltInParameter.INVALID)
                d["builtIn"] = internalDef.BuiltInParameter.ToString();
            return d;
        }

        /// <summary>Raw value; lengths converted to request units, angles to degrees.</summary>
        public static object GetValue(Parameter p, UnitConverter units)
        {
            if (p == null || !p.HasValue) return null;
            switch (p.StorageType)
            {
                case StorageType.String: return p.AsString();
                case StorageType.Integer: return p.AsInteger();
                case StorageType.ElementId: return p.AsElementId().GetIdValue();
                case StorageType.Double:
                    var spec = SafeSpec(p);
                    if (spec == SpecTypeId.Length) return units.FromInternal(p.AsDouble());
                    if (spec == SpecTypeId.Area) return units.AreaFromInternal(p.AsDouble());
                    if (spec == SpecTypeId.Volume) return units.VolumeFromInternal(p.AsDouble());
                    if (spec == SpecTypeId.Angle) return UnitConverter.RadiansToDegrees(p.AsDouble());
                    return UnitConverter.Round(p.AsDouble());
                default: return null;
            }
        }

        public static void SetValue(Parameter p, JsonElement value, UnitConverter units)
        {
            if (p == null) throw McpException.NotFound("Parameter not found.");
            if (p.IsReadOnly) throw McpException.InvalidParams($"Parameter '{p.Definition?.Name}' is read-only.");

            bool ok;
            switch (p.StorageType)
            {
                case StorageType.String:
                    ok = p.Set(value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind == JsonValueKind.Null ? string.Empty : value.GetRawText());
                    break;

                case StorageType.Integer:
                    if (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False)
                        ok = p.Set(value.ValueKind == JsonValueKind.True ? 1 : 0);
                    else if (value.ValueKind == JsonValueKind.String && !IsNumber(value.GetString()))
                        ok = p.SetValueString(value.GetString());
                    else
                        ok = p.Set((int)Math.Round(ParamReader.ToDouble(value, p.Definition?.Name)));
                    break;

                case StorageType.ElementId:
                    ok = p.Set(ParamReader.ToElementId(value, p.Definition?.Name));
                    break;

                case StorageType.Double:
                    if (value.ValueKind == JsonValueKind.String && !IsNumber(value.GetString()))
                    {
                        ok = p.SetValueString(value.GetString());
                    }
                    else
                    {
                        var number = ParamReader.ToDouble(value, p.Definition?.Name);
                        ok = p.Set(ToInternal(p, number, units));
                    }
                    break;

                default:
                    throw McpException.InvalidParams($"Parameter '{p.Definition?.Name}' has no settable storage type.");
            }

            if (!ok) throw McpException.InvalidParams($"Revit refused value {value.GetRawText()} for '{p.Definition?.Name}'.");
        }

        /// <summary>Sets a list of {"name": value} pairs on an element (used by create/duplicate commands).</summary>
        public static List<string> ApplyParameterMap(Element element, ParamReader map, UnitConverter units)
        {
            var applied = new List<string>();
            if (map == null) return applied;
            foreach (var prop in map.Root.EnumerateObject())
            {
                var p = Find(element, prop.Name);
                if (p == null) throw McpException.NotFound($"Parameter '{prop.Name}' not found on element {element.Id.GetIdValue()}.");
                SetValue(p, prop.Value, units);
                applied.Add(prop.Name);
            }
            return applied;
        }

        private static double ToInternal(Parameter p, double number, UnitConverter units)
        {
            var spec = SafeSpec(p);
            if (spec == SpecTypeId.Length) return units.ToInternal(number);
            if (spec == SpecTypeId.Angle) return UnitConverter.DegreesToRadians(number);
            if (spec != null && UnitUtils.IsMeasurableSpec(spec))
            {
                try
                {
                    return UnitUtils.ConvertToInternalUnits(number, p.GetUnitTypeId());
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // fall through – treat as internal
                }
            }
            return number;
        }

        private static ForgeTypeId SafeSpec(Parameter p)
        {
            try
            {
                return p.Definition?.GetDataType();
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        private static string SafeValueString(Parameter p)
        {
            try
            {
                return p.StorageType == StorageType.String ? p.AsString() : p.AsValueString();
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        private static bool IsNumber(string s) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }
}
