using System;
using Autodesk.Revit.DB;
using MCP.Core;

namespace MCP.Core.Utilities
{
    /// <summary>
    /// Converts between the client's length unit and Revit internal units (decimal feet).
    ///
    /// Every request may carry a top-level "units" parameter ("mm", "cm", "m", "ft", "in").
    /// All lengths / coordinates read through <see cref="ParamReader"/> and all lengths written by
    /// <see cref="ElementSerializer"/> use that unit, so a client never has to know about feet.
    /// Angles are always degrees on the wire and radians internally.
    /// </summary>
    public sealed class UnitConverter
    {
        private readonly ForgeTypeId _length;
        private readonly ForgeTypeId _area;
        private readonly ForgeTypeId _volume;

        public string Symbol { get; }

        public UnitConverter(string unit)
        {
            switch ((unit ?? "mm").Trim().ToLowerInvariant())
            {
                case "mm":
                case "millimeter":
                case "millimeters":
                    Symbol = "mm"; _length = UnitTypeId.Millimeters; _area = UnitTypeId.SquareMillimeters; _volume = UnitTypeId.CubicMillimeters; break;
                case "cm":
                case "centimeter":
                case "centimeters":
                    Symbol = "cm"; _length = UnitTypeId.Centimeters; _area = UnitTypeId.SquareCentimeters; _volume = UnitTypeId.CubicCentimeters; break;
                case "m":
                case "meter":
                case "meters":
                    Symbol = "m"; _length = UnitTypeId.Meters; _area = UnitTypeId.SquareMeters; _volume = UnitTypeId.CubicMeters; break;
                case "ft":
                case "feet":
                case "foot":
                    Symbol = "ft"; _length = UnitTypeId.Feet; _area = UnitTypeId.SquareFeet; _volume = UnitTypeId.CubicFeet; break;
                case "in":
                case "inch":
                case "inches":
                    Symbol = "in"; _length = UnitTypeId.Inches; _area = UnitTypeId.SquareInches; _volume = UnitTypeId.CubicInches; break;
                default:
                    throw McpException.InvalidParams($"Unsupported units '{unit}'. Use mm, cm, m, ft or in.");
            }
        }

        public double ToInternal(double length) => UnitUtils.ConvertToInternalUnits(length, _length);

        public double FromInternal(double feet) => Round(UnitUtils.ConvertFromInternalUnits(feet, _length));

        public double AreaFromInternal(double sqFeet) => Round(UnitUtils.ConvertFromInternalUnits(sqFeet, _area));

        public double VolumeFromInternal(double cuFeet) => Round(UnitUtils.ConvertFromInternalUnits(cuFeet, _volume));

        public XYZ ToInternal(double x, double y, double z) => new XYZ(ToInternal(x), ToInternal(y), ToInternal(z));

        public double[] FromInternal(XYZ p) =>
            p == null ? null : new[] { FromInternal(p.X), FromInternal(p.Y), FromInternal(p.Z) };

        public static double DegreesToRadians(double deg) => deg * Math.PI / 180.0;

        public static double RadiansToDegrees(double rad) => Round(rad * 180.0 / Math.PI);

        public static double Round(double v) => Math.Round(v, 6);
    }
}
