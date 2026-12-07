using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Annotation
{
    /// <summary>
    /// dimension_elements: dimensions given elements in a view, finding the references itself.
    /// Each element offers references (a line, centre planes, faces); the ones that measure along the
    /// asked direction are kept, put in order along it, and joined into dimensions.
    /// </summary>
    public sealed class DimensionElementsCommand : ModelCommandBase
    {
        private const double Parallel = 1e-3;

        public override string Name => "dimension_elements";
        public override string Category => "Annotate";

        public override string Description =>
            "Dimensions elements in a view: the general tool for dimensions. Give the element ids and what to measure; the " +
            "references are found for you: grids and reference planes (their line), levels (in sections and elevations), " +
            "walls (centre line or both faces), columns, doors, windows and other family instances (centre planes or outer " +
            "faces), other elements (outer faces). direction: 'x' or 'y' is the view's right or up axis (in a plan east or " +
            "north; in a section along the cut or vertical), 'auto' (default) measures across the first linear element " +
            "(grid, wall, reference plane, level), or a vector {\"x\":1,\"y\":1} in the view's axes. reference: 'center' " +
            "(default), 'faces' or 'both'. chain true (default) makes one chained dimension, false one dimension per gap; " +
            "overall true adds a first-to-last dimension. The dimension line goes 'offset' mm (default 1000) beyond the " +
            "elements on side 'below' (default) or 'above', or through the point 'at' {x, y} in mm. Examples: the " +
            "north-south grids of a plan with direction 'x'; levels in a section with direction 'y'; columns along a grid " +
            "line with direction 'x'. Returns the dimensions created with their values in mm, and the elements skipped " +
            "with the reason.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("elementIds", "Element ids to dimension (at least two references in total).", "integer", required: true)
            .Any("direction", "'x', 'y', 'auto' (default), or a vector object {x, y} in the view's axes.")
            .String("reference", "'center' (default), 'faces' or 'both'.", false, "center")
            .Boolean("chain", "One chained dimension (true, default) or one per gap (false).", false, true)
            .Boolean("overall", "Also add a first-to-last dimension. Default false.", false, false)
            .Number("offset", "Distance of the dimension line beyond the elements in mm (default 1000).", false, 1000)
            .String("side", "'below' (default) or 'above': the side of the elements the line goes.", false, "below")
            .Object("at", "Optional point {x, y} in mm the dimension line passes through; replaces offset and side.")
            .Integer("viewId", "View id. Omit for the active view.")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var args = context.Params;
            var viewId = args.GetElementId("viewId");
            var view = viewId != null && viewId != ElementId.InvalidElementId
                ? ToolSupport.RequireView(doc, viewId.GetIdValue())
                : doc.ActiveView ?? throw McpException.InvalidParams("There is no active view.");

            var mode = (args.GetString("reference", "center") ?? "center").Trim().ToLowerInvariant();
            if (mode == "centre") mode = "center";
            if (mode != "center" && mode != "faces" && mode != "both") throw McpException.InvalidParams("'reference' must be 'center', 'faces' or 'both'.");
            var side = (args.GetString("side", "below") ?? "below").Trim().ToLowerInvariant();
            if (side != "below" && side != "above") throw McpException.InvalidParams("'side' must be 'below' or 'above'.");

            var elements = ToolSupport.RequireIds(args).Select(id => new { Id = id, Element = doc.GetElement(id) }).ToList();
            var skipped = new List<Dictionary<string, object>>();
            foreach (var missing in elements.Where(e => e.Element == null))
                skipped.Add(Skip(missing.Id.GetIdValue(), "Element not found."));
            var present = elements.Where(e => e.Element != null).Select(e => e.Element).ToList();

            var normal = view.ViewDirection;
            var along = Direction(args, view, present, out var directionLabel);
            var across = normal.CrossProduct(along).Normalize();
            if (across.DotProduct(view.UpDirection) < -1e-9 ||
                (Math.Abs(across.DotProduct(view.UpDirection)) <= 1e-9 && across.DotProduct(view.RightDirection) < 0)) across = -across;

            // References of every element that measure along the direction, with their position on it.
            var found = new List<ReferenceInfo>();
            foreach (var element in present)
            {
                List<ReferenceInfo> own;
                try
                {
                    own = Candidates(doc, view, element, mode)
                        .Where(c => IsAlong(c.Normal, along, normal)).ToList();
                    if (mode != "center" && !(element is Grid) && !(element is Level) && !(element is ReferencePlane))
                        own = Outermost(own, along, mode == "both");
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    skipped.Add(Skip(element.Id.GetIdValue(), ex.Message));
                    continue;
                }

                if (own.Count == 0) skipped.Add(Skip(element.Id.GetIdValue(), "It has no reference that measures along this direction."));
                found.AddRange(own);
            }

            // In order along the direction; two references at the same place would give a zero segment.
            var ordered = new List<ReferenceInfo>();
            foreach (var info in found.OrderBy(f => along.DotProduct(f.Point)))
                if (ordered.Count == 0 || Math.Abs(along.DotProduct(info.Point) - along.DotProduct(ordered[ordered.Count - 1].Point)) > 1e-6)
                    ordered.Add(info);

            if (ordered.Count < 2)
                throw McpException.InvalidParams($"Only {ordered.Count} reference(s) measure along direction '{directionLabel}'. Two are needed: try another direction or reference mode.");

            // Where the dimension line runs.
            var offset = Metric.FromMm(args.GetDouble("offset", 1000));
            XYZ through;
            var at = args.GetObject("at");
            if (at != null && at.Root.ValueKind == JsonValueKind.Object)
            {
                through = ToolSupport.Point(at.Root, "'at'");
            }
            else
            {
                var extents = present.Select(e => e.get_BoundingBox(view) ?? e.get_BoundingBox(null)).Where(b => b != null)
                    .SelectMany(b => new[] { b.Min, b.Max }).Select(p => across.DotProduct(p)).ToList();
                if (extents.Count == 0) extents = ordered.Select(o => across.DotProduct(o.Point)).ToList();
                var middle = ordered.Aggregate(XYZ.Zero, (sum, o) => sum + o.Point) / ordered.Count;
                var target = side == "below" ? extents.Min() - offset : extents.Max() + offset;
                through = middle + across * (target - across.DotProduct(middle));
            }
            through -= normal.DotProduct(through - view.Origin) * normal;
            var outward = side == "below" ? -across : across;

            var created = new List<Dictionary<string, object>>();
            if (args.GetBool("chain", true))
                created.Add(Create(doc, view, ordered, along, through, "chain"));
            else
                for (var i = 0; i + 1 < ordered.Count; i++)
                    created.Add(Create(doc, view, new List<ReferenceInfo> { ordered[i], ordered[i + 1] }, along, through, "segment"));

            if (args.GetBool("overall", false) && ordered.Count > 2)
                created.Add(Create(doc, view, new List<ReferenceInfo> { ordered[0], ordered[ordered.Count - 1] }, along,
                    through + outward * Math.Max(Math.Abs(offset) * 0.5, Metric.FromMm(300)), "overall"));

            var result = new Dictionary<string, object>
            {
                ["status"] = "success",
                ["view"] = view.Name,
                ["direction"] = directionLabel,
                ["reference"] = mode,
                ["referencesUsed"] = ordered.Count,
                ["created"] = created
            };
            if (skipped.Count > 0) result["skipped"] = skipped;
            return result;
        }

        private static Dictionary<string, object> Skip(long id, string reason) =>
            new Dictionary<string, object> { ["elementId"] = id, ["reason"] = reason };

        private static Dictionary<string, object> Create(Document doc, View view, IList<ReferenceInfo> infos, XYZ along, XYZ through, string kind)
        {
            var positions = infos.Select(i => along.DotProduct(i.Point - through)).ToList();
            var line = Line.CreateBound(through + along * (positions.Min() - 1.0), through + along * (positions.Max() + 1.0));
            var references = new ReferenceArray();
            foreach (var info in infos) references.Append(info.Reference);

            var dimension = doc.Create.NewDimension(view, line, references)
                            ?? throw McpException.InvalidParams("Revit did not create the dimension from these references.");
            doc.Regenerate();

            List<double> segments = null;
            double? value = dimension.Value.HasValue ? Metric.Mm(dimension.Value.Value) : (double?)null;
            if (dimension.NumberOfSegments > 1)
            {
                segments = new List<double>();
                foreach (DimensionSegment segment in dimension.Segments)
                    segments.Add(segment.Value.HasValue ? Metric.Mm(segment.Value.Value) : 0);
                value = Math.Round(segments.Sum(), 3);
            }

            return new Dictionary<string, object>
            {
                ["id"] = dimension.Id.GetIdValue(), ["dimension"] = kind, ["valueMm"] = value, ["segmentsMm"] = segments
            };
        }

        private static bool IsAlong(XYZ referenceNormal, XYZ along, XYZ viewNormal)
        {
            var flat = referenceNormal - viewNormal.DotProduct(referenceNormal) * viewNormal;
            return flat.GetLength() > 1e-6 && flat.Normalize().CrossProduct(along).GetLength() < Parallel;
        }

        /// <summary>The two references furthest apart along the direction; with keepMiddle, the others stay too.</summary>
        private static List<ReferenceInfo> Outermost(List<ReferenceInfo> infos, XYZ along, bool keepMiddle)
        {
            if (infos.Count <= 2 || keepMiddle) return infos;
            var ordered = infos.OrderBy(i => along.DotProduct(i.Point)).ToList();
            return new List<ReferenceInfo> { ordered[0], ordered[ordered.Count - 1] };
        }

        private static XYZ Direction(ParamReader args, View view, IList<Element> elements, out string label)
        {
            label = "auto";
            if (args.TryGet("direction", out var given) && given.ValueKind != JsonValueKind.Null)
            {
                if (given.ValueKind == JsonValueKind.Object)
                {
                    var x = ToolSupport.Number(given, "x", "'direction'", 0);
                    var y = ToolSupport.Number(given, "y", "'direction'", 0);
                    var vector = view.RightDirection * x + view.UpDirection * y;
                    if (vector.GetLength() < 1e-9) throw McpException.InvalidParams("'direction' as a vector needs x or y other than zero.");
                    label = "vector";
                    return vector.Normalize();
                }

                var word = (given.ValueKind == JsonValueKind.String ? given.GetString() : "").Trim().ToLowerInvariant();
                if (word == "x") { label = "x"; return view.RightDirection; }
                if (word == "y") { label = "y"; return view.UpDirection; }
                if (word != "auto" && word != "") throw McpException.InvalidParams("'direction' must be 'x', 'y', 'auto' or a vector {x, y}.");
            }

            // auto: across the first element that is a line in this view
            var normal = view.ViewDirection;
            foreach (var element in elements)
            {
                XYZ across = null;
                if (element is Grid grid && grid.Curve is Line gridLine) across = gridLine.Direction.CrossProduct(normal);
                else if (element is ReferencePlane plane) across = plane.Normal;
                else if (element is Level) across = XYZ.BasisZ;
                else if (element is Wall wall && (wall.Location as LocationCurve)?.Curve is Line) across = wall.Orientation;
                if (across == null) continue;

                var flat = across - normal.DotProduct(across) * normal;
                if (flat.GetLength() > 1e-6) return flat.Normalize();
            }
            return view.RightDirection;
        }

        /// <summary>Every reference an element offers for the mode asked. The caller keeps the ones along the direction.</summary>
        private static IEnumerable<ReferenceInfo> Candidates(Document doc, View view, Element element, string mode)
        {
            if (element is Grid grid) return new[] { ReferenceSupport.Grid(grid) };
            if (element is Level level)
                return new[] { new ReferenceInfo { Reference = level.GetPlaneReference(), Normal = XYZ.BasisZ, Point = new XYZ(view.Origin.X, view.Origin.Y, level.ProjectElevation) } };
            if (element is ReferencePlane plane)
                return new[] { new ReferenceInfo { Reference = plane.GetReference(), Normal = plane.Normal, Point = plane.BubbleEnd } };

            var result = new List<ReferenceInfo>();

            if (element is Wall wall)
            {
                if (mode != "faces")
                {
                    var centre = WallCentre(doc, wall);
                    if (centre != null) result.Add(centre);
                    else mode = "faces"; // no centre reference: measure to the faces instead
                }
                if (mode != "center")
                    foreach (var layer in new[] { ShellLayerType.Exterior, ShellLayerType.Interior })
                        foreach (var reference in HostObjectUtils.GetSideFaces(wall, layer))
                            if (wall.GetGeometryObjectFromReference(reference) is PlanarFace face)
                            {
                                var box = face.GetBoundingBox();
                                result.Add(new ReferenceInfo { Reference = reference, Normal = face.FaceNormal, Point = face.Evaluate((box.Min + box.Max) / 2.0) });
                            }
                return result;
            }

            if (element is FamilyInstance instance)
            {
                var named = ReferenceSupport.Named(instance).Where(n => n.Normal.GetLength() > 1e-9).ToList();
                var centres = named.Where(n => n.Name.StartsWith("Center", StringComparison.Ordinal)).ToList();
                var sides = named.Where(n => !n.Name.StartsWith("Center", StringComparison.Ordinal)).ToList();

                // A named side plane sits at the face it is named for, not at the insertion point.
                foreach (var info in sides)
                    info.Point = PlanePoint(instance, info) ?? info.Point;

                if (mode != "faces" && centres.Count > 0) result.AddRange(centres);
                if (mode != "center" || centres.Count == 0)
                    result.AddRange(sides.Count > 0 ? sides : ReferenceSupport.Faces(instance, view));
                return result;
            }

            return ReferenceSupport.Faces(element, view);
        }

        /// <summary>
        /// The reference of a wall's centre line. Revit gives no direct call for it; it answers to a
        /// reference string built from the wall's unique id. Null when this Revit does not accept it.
        /// </summary>
        private static ReferenceInfo WallCentre(Document doc, Wall wall)
        {
            var curve = (wall.Location as LocationCurve)?.Curve;
            if (!(curve is Line)) return null;
            try
            {
                var reference = Reference.ParseFromStableRepresentation(doc, $"{wall.UniqueId}:-9999:1:SURFACE");
                return reference == null ? null : new ReferenceInfo { Reference = reference, Normal = wall.Orientation, Point = curve.Evaluate(0.5, true) };
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        /// <summary>Where a named side plane of an instance lies: on the bounding box face on that side.</summary>
        private static XYZ PlanePoint(FamilyInstance instance, ReferenceInfo info)
        {
            var box = instance.get_BoundingBox(null);
            if (box == null) return null;
            var centre = (box.Min + box.Max) / 2.0;
            var corners = new List<XYZ>();
            foreach (var x in new[] { box.Min.X, box.Max.X })
            foreach (var y in new[] { box.Min.Y, box.Max.Y })
            foreach (var z in new[] { box.Min.Z, box.Max.Z })
                corners.Add(new XYZ(x, y, z));

            var positions = corners.Select(c => info.Normal.DotProduct(c - centre)).ToList();
            var low = info.Name == "Left" || info.Name == "Back" || info.Name == "Bottom";
            var high = info.Name == "Right" || info.Name == "Front" || info.Name == "Top";
            if (!low && !high) return null;
            return centre + info.Normal * (low ? positions.Min() : positions.Max());
        }
    }
}
