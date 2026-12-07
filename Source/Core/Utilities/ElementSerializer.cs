using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using MCP.Core.Compat;

namespace MCP.Core.Utilities
{
    /// <summary>
    /// Turns Revit elements into plain dictionaries (JSON-ready, no Revit types, request units).
    /// Shared by queries, exports and the results of create/modify commands so every command
    /// describes elements the same way.
    /// </summary>
    public static class ElementSerializer
    {
        public static Dictionary<string, object> Summary(Element e, UnitConverter units)
        {
            var doc = e.Document;
            var typeId = e.GetTypeId();
            var type = typeId != null && typeId != ElementId.InvalidElementId ? doc.GetElement(typeId) as ElementType : null;

            var d = new Dictionary<string, object>
            {
                ["id"] = e.Id.GetIdValue(),
                ["uniqueId"] = e.UniqueId,
                ["name"] = SafeName(e),
                ["category"] = e.Category?.Name,
                ["builtInCategory"] = e.Category != null ? e.Category.GetBuiltInCategory().ToString() : null,
                ["class"] = e.GetType().Name
            };

            if (type != null)
            {
                d["typeId"] = type.Id.GetIdValue();
                d["typeName"] = type.Name;
                d["familyName"] = type.FamilyName;
            }

            if (e.LevelId != null && e.LevelId != ElementId.InvalidElementId)
            {
                d["levelId"] = e.LevelId.GetIdValue();
                d["levelName"] = doc.GetElement(e.LevelId)?.Name;
            }

            var location = Location(e, units);
            if (location != null) d["location"] = location;
            return d;
        }

        public static Dictionary<string, object> Detail(Element e, UnitConverter units, bool includeTypeParameters = true)
        {
            var d = Summary(e, units);

            var bb = e.get_BoundingBox(null);
            if (bb != null)
                d["boundingBox"] = new Dictionary<string, object> { ["min"] = units.FromInternal(bb.Min), ["max"] = units.FromInternal(bb.Max) };

            d["parameters"] = Parameters(e, units);

            if (includeTypeParameters && e.Document.GetElement(e.GetTypeId()) is ElementType type)
                d["typeParameters"] = Parameters(type, units);

            if (e is FamilyInstance fi)
            {
                if (fi.Host != null) d["hostId"] = fi.Host.Id.GetIdValue();
                d["facingOrientation"] = Vector(fi.FacingOrientation);
                d["handOrientation"] = Vector(fi.HandOrientation);
                d["mirrored"] = fi.Mirrored;
            }

            if (e is Wall wall)
            {
                d["width"] = units.FromInternal(wall.Width);
                d["flipped"] = wall.Flipped;
            }

            d["pinned"] = e.Pinned;
            if (e.GroupId != null && e.GroupId != ElementId.InvalidElementId) d["groupId"] = e.GroupId.GetIdValue();
            return d;
        }

        public static List<Dictionary<string, object>> Parameters(Element e, UnitConverter units) =>
            e.Parameters.Cast<Parameter>()
                .Where(p => p.Definition != null)
                .OrderBy(p => p.Definition.Name)
                .Select(p => ParameterHelper.Describe(p, units))
                .ToList();

        public static object Location(Element e, UnitConverter units)
        {
            switch (e.Location)
            {
                case LocationPoint lp:
                    var dict = new Dictionary<string, object> { ["type"] = "point", ["point"] = units.FromInternal(lp.Point) };
                    try { dict["rotation"] = UnitConverter.RadiansToDegrees(lp.Rotation); }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { /* some elements have no rotation */ }
                    return dict;

                case LocationCurve lc when lc.Curve != null:
                    return Curve(lc.Curve, units);

                default:
                    return null;
            }
        }

        public static Dictionary<string, object> Curve(Curve c, UnitConverter units)
        {
            var d = new Dictionary<string, object>
            {
                ["type"] = c is Arc ? "arc" : c is Line ? "line" : c.GetType().Name.ToLowerInvariant(),
                ["length"] = c.IsBound ? units.FromInternal(c.Length) : (double?)null
            };
            if (c.IsBound)
            {
                d["start"] = units.FromInternal(c.GetEndPoint(0));
                d["end"] = units.FromInternal(c.GetEndPoint(1));
            }
            if (c is Arc arc)
            {
                d["center"] = units.FromInternal(arc.Center);
                d["radius"] = units.FromInternal(arc.Radius);
            }
            return d;
        }

        /// <summary>Standard result for create commands: {"elementId": 123, "elementIds":[...], "elements":[...]}</summary>
        public static Dictionary<string, object> Created(Document doc, IEnumerable<ElementId> ids, UnitConverter units,
                                                         Dictionary<string, object> extra = null)
        {
            var list = ids.Where(i => i != null && i != ElementId.InvalidElementId).ToList();
            var result = new Dictionary<string, object>
            {
                ["elementId"] = list.Count > 0 ? list[0].GetIdValue() : (long?)null,
                ["elementIds"] = list.Select(i => i.GetIdValue()).ToList(),
                ["elements"] = list.Select(doc.GetElement).Where(e => e != null).Select(e => Summary(e, units)).ToList()
            };
            if (extra != null)
                foreach (var kv in extra) result[kv.Key] = kv.Value;
            return result;
        }

        public static Dictionary<string, object> Created(Element element, UnitConverter units, Dictionary<string, object> extra = null) =>
            Created(element.Document, new[] { element.Id }, units, extra);

        private static double[] Vector(XYZ v) =>
            v == null ? null : new[] { UnitConverter.Round(v.X), UnitConverter.Round(v.Y), UnitConverter.Round(v.Z) };

        private static string SafeName(Element e)
        {
            try { return e.Name; }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
        }
    }
}
