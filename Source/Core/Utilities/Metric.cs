using Autodesk.Revit.DB;

namespace MCP.Core.Utilities
{
    /// <summary>
    /// The fixed units of the tool surface: lengths in mm, areas in m2, volumes in m3, angles in
    /// degrees. There is no per-call unit argument; a tool that answers in metres says so itself.
    /// </summary>
    public static class Metric
    {
        private const double FeetToMm = 304.8;
        private const double SqFeetToM2 = 0.09290304;
        private const double CuFeetToM3 = 0.028316846592;

        /// <summary>Converter for helpers that take one (<see cref="ElementSerializer"/>, <see cref="ParameterHelper"/>).</summary>
        public static readonly UnitConverter Millimetres = new UnitConverter("mm");

        public static double Mm(double feet) => System.Math.Round(feet * FeetToMm, 3);

        public static double Metres(double feet) => System.Math.Round(feet * FeetToMm / 1000.0, 6);

        public static double M2(double squareFeet) => System.Math.Round(squareFeet * SqFeetToM2, 4);

        public static double M3(double cubicFeet) => System.Math.Round(cubicFeet * CuFeetToM3, 4);

        public static double FromMm(double mm) => mm / FeetToMm;

        public static XYZ FromMm(double x, double y, double z) => new XYZ(x / FeetToMm, y / FeetToMm, z / FeetToMm);
    }
}
