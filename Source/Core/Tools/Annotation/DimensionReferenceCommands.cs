using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Annotation
{
    // Dimensions from explicit references: one tool lists the references a view offers, the other
    // places dimensions on the ones chosen. Points here are in METRES, as in the reference.

    /// <summary>A reference that can be dimensioned to, with the direction it measures along and a point on it.</summary>
    internal sealed class ReferenceInfo
    {
        public Reference Reference;
        public XYZ Normal;
        public XYZ Point;
        public string Name;
    }

    internal static class ReferenceSupport
    {
        public static readonly FamilyInstanceReferenceType[] InstanceTypes =
        {
            FamilyInstanceReferenceType.CenterFrontBack, FamilyInstanceReferenceType.CenterLeftRight,
            FamilyInstanceReferenceType.CenterElevation, FamilyInstanceReferenceType.Left, FamilyInstanceReferenceType.Right,
            FamilyInstanceReferenceType.Front, FamilyInstanceReferenceType.Back, FamilyInstanceReferenceType.Top,
            FamilyInstanceReferenceType.Bottom, FamilyInstanceReferenceType.StrongReference, FamilyInstanceReferenceType.WeakReference
        };

        /// <summary>The axis of the instance that a named reference plane is square to. Null when the name does not tell.</summary>
        public static XYZ NormalOf(FamilyInstance instance, FamilyInstanceReferenceType type)
        {
            var transform = instance.GetTransform();
            switch (type)
            {
                case FamilyInstanceReferenceType.Left:
                case FamilyInstanceReferenceType.Right:
                case FamilyInstanceReferenceType.CenterLeftRight:
                    return transform.BasisX;
                case FamilyInstanceReferenceType.Front:
                case FamilyInstanceReferenceType.Back:
                case FamilyInstanceReferenceType.CenterFrontBack:
                    return transform.BasisY;
                case FamilyInstanceReferenceType.Top:
                case FamilyInstanceReferenceType.Bottom:
                case FamilyInstanceReferenceType.CenterElevation:
                    return transform.BasisZ;
                default:
                    return null;
            }
        }

        public static XYZ LocationOf(Element element)
        {
            if (element.Location is LocationPoint point) return point.Point;
            if (element.Location is LocationCurve curve) return curve.Curve.Evaluate(0.5, true);
            var box = element.get_BoundingBox(null);
            return box == null ? XYZ.Zero : (box.Min + box.Max) / 2.0;
        }

        public static ReferenceInfo Grid(Grid grid)
        {
            var curve = grid.Curve;
            var along = (curve.GetEndPoint(1) - curve.GetEndPoint(0)).Normalize();
            return new ReferenceInfo
            {
                Reference = new Reference(grid),
                Normal = along.CrossProduct(XYZ.BasisZ),
                Point = curve.Evaluate(0.5, true),
                Name = "GridCurve"
            };
        }

        /// <summary>Planar faces of an element with references that a dimension accepts.</summary>
        public static IEnumerable<ReferenceInfo> Faces(Element element, View view)
        {
            var geometry = element.get_Geometry(new Options { ComputeReferences = true, View = view });
            if (geometry == null) yield break;

            foreach (var item in geometry)
            {
                if (item is Solid solid)
                {
                    foreach (var info in Faces(solid, Transform.Identity)) yield return info;
                }
                else if (item is GeometryInstance instance)
                {
                    // Only the faces of the family's own geometry carry references that a dimension accepts.
                    foreach (var inner in instance.GetSymbolGeometry())
                        if (inner is Solid innerSolid)
                            foreach (var info in Faces(innerSolid, instance.Transform)) yield return info;
                }
            }
        }

        private static IEnumerable<ReferenceInfo> Faces(Solid solid, Transform transform)
        {
            if (solid.Faces.Size == 0) yield break;
            foreach (Face face in solid.Faces)
            {
                if (!(face is PlanarFace planar) || planar.Reference == null) continue;
                var box = planar.GetBoundingBox();
                var centre = planar.Evaluate((box.Min + box.Max) / 2.0);
                yield return new ReferenceInfo
                {
                    Reference = planar.Reference,
                    Normal = transform.OfVector(planar.FaceNormal),
                    Point = transform.OfPoint(centre)
                };
            }
        }

        public static IEnumerable<ReferenceInfo> Named(FamilyInstance instance)
        {
            var location = LocationOf(instance);
            foreach (var type in InstanceTypes)
                foreach (var reference in instance.GetReferences(type))
                    yield return new ReferenceInfo
                    {
                        Reference = reference, Normal = NormalOf(instance, type) ?? XYZ.Zero, Point = location, Name = type.ToString()
                    };
        }

        /// <summary>Reads a reference string back, with the direction it measures along and a point on it.</summary>
        public static ReferenceInfo Parse(Document doc, View view, string text)
        {
            Reference reference;
            try
            {
                reference = Reference.ParseFromStableRepresentation(doc, text);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                throw McpException.InvalidParams($"'{text}' is not a reference of this model. Take the strings from get_element_references_in_view.");
            }

            var element = doc.GetElement(reference.ElementId)
                          ?? throw McpException.NotFound($"The element of reference '{text}' is not in the model.");

            if (element is Grid grid)
            {
                var info = Grid(grid);
                info.Reference = reference;
                return info;
            }
            if (element is Level level)
                return new ReferenceInfo { Reference = reference, Normal = XYZ.BasisZ, Point = new XYZ(0, 0, level.Elevation) };
            if (element is ReferencePlane plane)
                return new ReferenceInfo { Reference = reference, Normal = plane.Normal, Point = plane.BubbleEnd };

            var instance = element as FamilyInstance;
            if (instance != null)
                foreach (var type in InstanceTypes)
                {
                    var normal = NormalOf(instance, type);
                    if (normal == null) continue;
                    if (instance.GetReferences(type).Any(r => r.ConvertToStableRepresentation(doc) == text))
                        return new ReferenceInfo { Reference = reference, Normal = normal, Point = LocationOf(instance), Name = type.ToString() };
                }

            var match = Faces(element, view).FirstOrDefault(f => f.Reference.ConvertToStableRepresentation(doc) == text);
            if (match != null)
            {
                match.Reference = reference;
                return match;
            }

            if (element.GetGeometryObjectFromReference(reference) is PlanarFace face)
            {
                var transform = instance?.GetTransform() ?? Transform.Identity;
                var box = face.GetBoundingBox();
                return new ReferenceInfo
                {
                    Reference = reference,
                    Normal = transform.OfVector(face.FaceNormal),
                    Point = transform.OfPoint(face.Evaluate((box.Min + box.Max) / 2.0))
                };
            }

            throw McpException.InvalidParams($"Reference '{text}' is not a flat face, a grid, a level or a named reference plane, so its direction is unknown.");
        }
    }

    public sealed class GetElementReferencesInViewCommand : QueryCommandBase
    {
        public override string Name => "get_element_references_in_view";
        public override string Category => "Annotate";

        public override string Description =>
            "Lists the references that dimensions can attach to, for the elements of one category shown in a view. refMode " +
            "'faces' (default) gives the flat faces of each element: use it for walls, floors and generic elements. " +
            "'instances' gives the named reference planes of family instances (CenterFrontBack, CenterLeftRight, " +
            "CenterElevation, Left, Right, Front, Back, Top, Bottom, StrongReference, WeakReference): best for columns, " +
            "beams, doors and windows. Grids always give their line. The answer is FLAT, with no nested arrays: for each " +
            "reference i, {i}_elementId, {i}_parentId (the host of a hosted element, else the element), {i}_name (the plane " +
            "name, 'GridCurve' for a grid, null for a face), {i}_ref (the string to pass to place_dimensions_generic), " +
            "{i}_type, {i}_vx/vy/vz (the direction the reference measures along: the face or plane normal, or across a " +
            "grid) and {i}_ox/oy/oz (a point on it, in METRES). {i}_error is present only when that element failed.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Integer("viewId", "Element id of the view.", required: true)
            .String("categoryName", "Category name, e.g. 'Walls', 'Grids', 'Structural Columns', 'Doors', 'Floors'.", required: true)
            .String("refMode", "'faces' (default) or 'instances'.", false, "faces")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var view = ToolSupport.RequireView(doc, context.Params.RequireElementId("viewId").GetIdValue());
            var category = ToolSupport.FindCategory(doc, context.Params.RequireString("categoryName"));
            var mode = (context.Params.GetString("refMode", "faces") ?? "faces").Trim().ToLowerInvariant();
            if (mode != "faces" && mode != "instances") throw McpException.InvalidParams("'refMode' must be 'faces' or 'instances'.");

            var result = new Dictionary<string, object> { ["status"] = "success", ["count"] = 0 };
            var index = 0;

            foreach (var element in ToolSupport.ElementsOf(doc, category, view.Id))
            {
                var id = element.Id.GetIdValue();
                var parent = (element as FamilyInstance)?.Host?.Id.GetIdValue() ?? id;
                try
                {
                    IEnumerable<ReferenceInfo> found;
                    if (element is Grid grid) found = new[] { ReferenceSupport.Grid(grid) };
                    else if (mode == "instances" && element is FamilyInstance instance) found = ReferenceSupport.Named(instance);
                    else found = ReferenceSupport.Faces(element, view);

                    foreach (var info in found.ToList())
                    {
                        var prefix = index++ + "_";
                        result[prefix + "elementId"] = id;
                        result[prefix + "parentId"] = parent;
                        result[prefix + "name"] = info.Name;
                        result[prefix + "ref"] = info.Reference.ConvertToStableRepresentation(doc);
                        result[prefix + "type"] = info.Reference.ElementReferenceType.ToString();
                        result[prefix + "vx"] = Math.Round(info.Normal.X, 6);
                        result[prefix + "vy"] = Math.Round(info.Normal.Y, 6);
                        result[prefix + "vz"] = Math.Round(info.Normal.Z, 6);
                        result[prefix + "ox"] = Metric.Metres(info.Point.X);
                        result[prefix + "oy"] = Metric.Metres(info.Point.Y);
                        result[prefix + "oz"] = Metric.Metres(info.Point.Z);
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    var prefix = index++ + "_";
                    result[prefix + "elementId"] = id;
                    result[prefix + "parentId"] = parent;
                    result[prefix + "error"] = ex.Message;
                }
            }

            result["count"] = index;
            return result;
        }
    }

    public sealed class PlaceDimensionsGenericCommand : ModelCommandBase
    {
        public override string Name => "place_dimensions_generic";
        public override string Category => "Annotate";

        public override string Description =>
            "Places dimensions from explicit reference strings: the low-level tool, for when particular faces are wanted. " +
            "Take the strings from get_element_references_in_view ({i}_ref). Each item of 'dimensions' is { references: " +
            "[...], offsetRef, offset } and becomes one dimension through all its references. All references of one item " +
            "must measure along the same line: their vx/vy/vz the same or opposite. To measure the spacing of elements, " +
            "give one reference per element, all facing the same way; to measure one element, give two opposite faces. " +
            "References facing other ways go in a separate item. offsetRef (optional) is ONE more reference, not listed in " +
            "'references', of a face square to the dimension: the dimension line is put 'offset' mm (default 1500) beyond " +
            "that face, outside the element. Without it the line runs through the middle of the references. The answer is " +
            "flat: total, created, failed, and per item {i}_status with {i}_id or {i}_error.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Integer("viewId", "Element id of the view to place the dimensions in.", required: true)
            .ArrayOf("dimensions", "Array of { references: [...], offsetRef: '<reference>', offset: <mm> }.", null, required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var view = ToolSupport.RequireView(doc, context.Params.RequireElementId("viewId").GetIdValue());
            var items = context.Params.GetArray("dimensions")?.ToList();
            if (items == null || items.Count == 0) throw McpException.InvalidParams("'dimensions' must be an array with at least one item.");

            var result = new Dictionary<string, object> { ["status"] = "success", ["total"] = items.Count, ["created"] = 0, ["failed"] = 0 };
            int created = 0, failed = 0;

            for (var i = 0; i < items.Count; i++)
            {
                using (var step = new SubTransaction(doc))
                {
                    step.Start();
                    try
                    {
                        var dimension = Place(doc, view, items[i]);
                        step.Commit();
                        result[i + "_status"] = "success";
                        result[i + "_id"] = dimension.Id.GetIdValue();
                        created++;
                    }
                    catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is McpException)
                    {
                        if (step.HasStarted() && !step.HasEnded()) step.RollBack();
                        result[i + "_status"] = "error";
                        result[i + "_error"] = ex.Message;
                        failed++;
                    }
                }
            }

            result["created"] = created;
            result["failed"] = failed;
            return result;
        }

        private static Dimension Place(Document doc, View view, JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("references", out var list) || list.ValueKind != JsonValueKind.Array)
                throw McpException.InvalidParams("A dimension needs 'references': an array of reference strings.");

            var infos = list.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String)
                .Select(r => ReferenceSupport.Parse(doc, view, r.GetString())).ToList();
            if (infos.Count < 2) throw McpException.InvalidParams("A dimension needs at least two references.");

            // The dimension runs along the normal of the references, flattened into the view.
            var viewNormal = view.ViewDirection;
            var along = InView(infos[0].Normal, viewNormal);
            if (along.GetLength() < 1e-6) throw McpException.InvalidParams("The first reference faces the viewer, so it cannot be dimensioned in this view.");
            along = along.Normalize();

            foreach (var info in infos)
            {
                var direction = InView(info.Normal, viewNormal);
                if (direction.GetLength() < 1e-6 || direction.Normalize().CrossProduct(along).GetLength() > 1e-3)
                    throw McpException.InvalidParams("The references of one dimension must all face the same or the opposite way. Put the others in a separate item.");
            }

            XYZ through;
            var offsetText = ToolSupport.Text(item, "offsetRef");
            if (!string.IsNullOrWhiteSpace(offsetText))
            {
                var anchor = ReferenceSupport.Parse(doc, view, offsetText);
                var outward = InView(anchor.Normal, viewNormal);
                if (outward.GetLength() < 1e-6 || Math.Abs(outward.Normalize().DotProduct(along)) > 1e-3)
                    throw McpException.InvalidParams("'offsetRef' must be a face square to the dimension direction.");
                through = anchor.Point + outward.Normalize() * Metric.FromMm(ToolSupport.Number(item, "offset", "dimension", 1500));
            }
            else
            {
                through = infos.Aggregate(XYZ.Zero, (sum, info) => sum + info.Point) / infos.Count;
            }

            // Onto the plane the view draws in, long enough to pass every reference.
            through -= viewNormal.DotProduct(through - view.Origin) * viewNormal;
            var positions = infos.Select(info => along.DotProduct(info.Point - through)).ToList();
            var start = through + along * (positions.Min() - 1.0);
            var end = through + along * (positions.Max() + 1.0);

            var references = new ReferenceArray();
            foreach (var info in infos) references.Append(info.Reference);

            return doc.Create.NewDimension(view, Line.CreateBound(start, end), references)
                   ?? throw McpException.InvalidParams("Revit did not create the dimension from these references.");
        }

        private static XYZ InView(XYZ vector, XYZ viewNormal) => vector - viewNormal.DotProduct(vector) * viewNormal;
    }
}
