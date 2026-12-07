using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core;

namespace MCP.Core.Utilities
{
    /// <summary>
    /// Typed, validating accessor over a request's JSON "params" object.
    ///
    /// Handlers never touch <see cref="JsonElement"/> directly; they ask for a length, a point, an
    /// element id... and get a clear <see cref="McpException"/> (InvalidParams) when the client sent
    /// something unusable. Lengths and points are converted to Revit internal units here, using the
    /// request's <see cref="UnitConverter"/>.
    /// </summary>
    public sealed class ParamReader
    {
        private readonly JsonElement _root;

        public ParamReader(JsonElement root, UnitConverter units)
        {
            _root = root.ValueKind == JsonValueKind.Object ? root : default;
            Units = units;
        }

        public UnitConverter Units { get; }

        public JsonElement Root => _root;

        public bool Has(string name) => TryGet(name, out _);

        public bool TryGet(string name, out JsonElement value)
        {
            value = default;
            if (_root.ValueKind != JsonValueKind.Object) return false;

            // Case-insensitive lookup – LLM clients are not always consistent with casing.
            foreach (var prop in _root.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind == JsonValueKind.Null || prop.Value.ValueKind == JsonValueKind.Undefined)
                        return false;
                    value = prop.Value;
                    return true;
                }
            }
            return false;
        }

        // ───────────────────────────── scalars ─────────────────────────────

        public string GetString(string name, string defaultValue = null)
        {
            if (!TryGet(name, out var v)) return defaultValue;
            return v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
        }

        public string RequireString(string name)
        {
            var s = GetString(name);
            if (string.IsNullOrWhiteSpace(s)) throw McpException.InvalidParams($"Parameter '{name}' is required.");
            return s;
        }

        public double? GetDouble(string name)
        {
            if (!TryGet(name, out var v)) return null;
            return ToDouble(v, name);
        }

        public double GetDouble(string name, double defaultValue) => GetDouble(name) ?? defaultValue;

        public double RequireDouble(string name) =>
            GetDouble(name) ?? throw McpException.InvalidParams($"Numeric parameter '{name}' is required.");

        public int GetInt(string name, int defaultValue) => (int)Math.Round(GetDouble(name) ?? defaultValue);

        public bool GetBool(string name, bool defaultValue)
        {
            if (!TryGet(name, out var v)) return defaultValue;
            switch (v.ValueKind)
            {
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                case JsonValueKind.Number: return v.GetDouble() != 0;
                case JsonValueKind.String:
                    var s = v.GetString()?.Trim().ToLowerInvariant();
                    if (s == "true" || s == "yes" || s == "1") return true;
                    if (s == "false" || s == "no" || s == "0") return false;
                    break;
            }
            throw McpException.InvalidParams($"Parameter '{name}' must be a boolean.");
        }

        public TEnum GetEnum<TEnum>(string name, TEnum defaultValue) where TEnum : struct
        {
            var s = GetString(name);
            if (string.IsNullOrWhiteSpace(s)) return defaultValue;
            if (Enum.TryParse(s.Replace("-", "_").Replace(" ", "_"), true, out TEnum parsed)) return parsed;
            throw McpException.InvalidParams(
                $"Parameter '{name}' has invalid value '{s}'. Allowed: {string.Join(", ", Enum.GetNames(typeof(TEnum)))}.");
        }

        // ───────────────────────── units-aware values ─────────────────────────

        /// <summary>Reads a length in request units and returns it in internal feet.</summary>
        public double? GetLength(string name)
        {
            var d = GetDouble(name);
            return d.HasValue ? Units.ToInternal(d.Value) : (double?)null;
        }

        public double GetLength(string name, double defaultInternal) => GetLength(name) ?? defaultInternal;

        public double RequireLength(string name) =>
            GetLength(name) ?? throw McpException.InvalidParams($"Length parameter '{name}' is required (in {Units.Symbol}).");

        /// <summary>Reads an angle in degrees and returns radians.</summary>
        public double? GetAngle(string name)
        {
            var d = GetDouble(name);
            return d.HasValue ? UnitConverter.DegreesToRadians(d.Value) : (double?)null;
        }

        public XYZ GetXyz(string name) => TryGet(name, out var v) ? ParseXyz(v, name) : null;

        public XYZ RequireXyz(string name) =>
            GetXyz(name) ?? throw McpException.InvalidParams($"Point parameter '{name}' is required ([x,y,z] in {Units.Symbol}).");

        /// <summary>Direction vectors are unit-less (not converted) and normalised.</summary>
        public XYZ GetDirection(string name, XYZ defaultValue)
        {
            if (!TryGet(name, out var v)) return defaultValue;
            var raw = ParseRawTriple(v, name);
            var dir = new XYZ(raw[0], raw[1], raw[2]);
            if (dir.IsZeroLength()) throw McpException.InvalidParams($"Direction '{name}' must not be zero.");
            return dir.Normalize();
        }

        /// <summary>Accepts [x,y,z], [x,y] or {"x":..,"y":..,"z":..} in request units.</summary>
        public XYZ ParseXyz(JsonElement v, string name = "point")
        {
            var raw = ParseRawTriple(v, name);
            return Units.ToInternal(raw[0], raw[1], raw[2]);
        }

        private static double[] ParseRawTriple(JsonElement v, string name)
        {
            if (v.ValueKind == JsonValueKind.Array)
            {
                var values = v.EnumerateArray().Select(e => ToDouble(e, name)).ToArray();
                if (values.Length == 2) return new[] { values[0], values[1], 0.0 };
                if (values.Length == 3) return values;
            }
            else if (v.ValueKind == JsonValueKind.Object)
            {
                double Read(string key)
                {
                    foreach (var p in v.EnumerateObject())
                        if (string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase))
                            return ToDouble(p.Value, name);
                    return 0.0;
                }
                return new[] { Read("x"), Read("y"), Read("z") };
            }
            throw McpException.InvalidParams($"'{name}' must be [x,y,z], [x,y] or {{\"x\":..,\"y\":..,\"z\":..}}.");
        }

        // ───────────────────────────── element ids ─────────────────────────────

        public ElementId GetElementId(string name)
        {
            if (!TryGet(name, out var v)) return null;
            return ToElementId(v, name);
        }

        public ElementId RequireElementId(string name) =>
            GetElementId(name) ?? throw McpException.InvalidParams($"Element id parameter '{name}' is required.");

        /// <summary>Accepts a single id or an array of ids.</summary>
        public IList<ElementId> GetElementIds(string name)
        {
            if (!TryGet(name, out var v)) return new List<ElementId>();
            if (v.ValueKind == JsonValueKind.Array) return v.EnumerateArray().Select(e => ToElementId(e, name)).ToList();
            return new List<ElementId> { ToElementId(v, name) };
        }

        /// <summary>Reads "elementIds" or the singular "elementId" – the common pattern for modify commands.</summary>
        public IList<ElementId> RequireTargetIds(string plural = "elementIds", string singular = "elementId")
        {
            var ids = GetElementIds(plural);
            if (ids.Count == 0) ids = GetElementIds(singular);
            if (ids.Count == 0) throw McpException.InvalidParams($"'{plural}' (array) or '{singular}' is required.");
            return ids;
        }

        public IList<string> GetStringList(string name)
        {
            if (!TryGet(name, out var v)) return new List<string>();
            if (v.ValueKind == JsonValueKind.Array)
                return v.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText()).ToList();
            return new List<string> { v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText() };
        }

        public IEnumerable<JsonElement> GetArray(string name)
        {
            if (!TryGet(name, out var v)) return Enumerable.Empty<JsonElement>();
            if (v.ValueKind != JsonValueKind.Array) throw McpException.InvalidParams($"Parameter '{name}' must be an array.");
            return v.EnumerateArray().ToList();
        }

        public ParamReader GetObject(string name) =>
            TryGet(name, out var v) && v.ValueKind == JsonValueKind.Object ? new ParamReader(v, Units) : null;

        public ParamReader For(JsonElement element) => new ParamReader(element, Units);

        // ───────────────────────────── helpers ─────────────────────────────

        public static double ToDouble(JsonElement v, string name)
        {
            if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
            if (v.ValueKind == JsonValueKind.String &&
                double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                return d;
            throw McpException.InvalidParams($"Parameter '{name}' must be a number.");
        }

        public static ElementId ToElementId(JsonElement v, string name)
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l)) return RevitCompat.ToElementId(l);
            if (v.ValueKind == JsonValueKind.String &&
                long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
                return RevitCompat.ToElementId(s);
            throw McpException.InvalidParams($"Parameter '{name}' must contain integer element id(s).");
        }
    }
}
