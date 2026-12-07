using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Creation
{
    /// <summary>
    /// ramp_to_floor: replaces ramps with sloped floors. Each upward face of a ramp (its slope, and a
    /// landing when it has one) becomes a floor with the same outline, and the ramp is then deleted.
    /// </summary>
    public sealed class RampToFloorCommand : ModelCommandBase
    {
        public override string Name => "ramp_to_floor";
        public override string Category => CreationSupport.Category;

        public override string Description =>
            "Replaces ramps with sloped floors of the same outline and slope, in one Undo step: the ramp is deleted once its " +
            "floors exist. Pass the ramp element ids. floorTypeName is optional; without it the first floor type of the " +
            "model is used. An element that is not a ramp, or whose top surface cannot be read, is skipped and kept.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("elementIds", "Ids of the ramps to convert.", "integer", required: true)
            .String("floorTypeName", "Floor type for the new floors. Default: the first floor type.")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var typeName = context.Params.GetString("floorTypeName");
            var type = !string.IsNullOrWhiteSpace(typeName)
                ? ToolSupport.FindType<FloorType>(doc, typeName, "Floor type")
                : new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>()
                      .FirstOrDefault(t => t.Category != null && t.Category.GetBuiltInCategory() == BuiltInCategory.OST_Floors)
                  ?? throw McpException.NotFound("The model has no floor types.");

            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
            if (levels.Count == 0) throw McpException.NotFound("The model has no levels.");

            var floors = new List<long>();
            var converted = new List<long>();
            var skipped = new List<Dictionary<string, object>>();

            foreach (var id in ToolSupport.RequireIds(context.Params))
            {
                var ramp = doc.GetElement(id);
                if (ramp?.Category == null || ramp.Category.GetBuiltInCategory() != BuiltInCategory.OST_Ramps)
                {
                    skipped.Add(new Dictionary<string, object> { ["elementId"] = id.GetIdValue(), ["reason"] = "Not a ramp." });
                    continue;
                }

                using (var step = new SubTransaction(doc))
                {
                    step.Start();
                    try
                    {
                        var tops = TopFaces(ramp);
                        if (tops.Count == 0) throw new InvalidOperationException("The ramp has no upward flat surface to copy.");

                        var made = new List<long>();
                        foreach (var face in tops) made.Add(FloorFrom(doc, face, type, levels).Id.GetIdValue());
                        doc.Delete(ramp.Id);
                        step.Commit();

                        floors.AddRange(made);
                        converted.Add(id.GetIdValue());
                    }
                    catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is InvalidOperationException)
                    {
                        if (step.HasStarted() && !step.HasEnded()) step.RollBack();
                        skipped.Add(new Dictionary<string, object> { ["elementId"] = id.GetIdValue(), ["reason"] = ex.Message });
                    }
                }
            }

            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["floorsCreated"] = floors.Count,
                ["skipped"] = skipped.Count,
                ["floorIds"] = floors,
                ["rampsReplaced"] = converted,
                ["skippedElements"] = skipped
            };
        }

        /// <summary>Flat faces of the ramp that look up: the walking surface.</summary>
        private static List<PlanarFace> TopFaces(Element ramp)
        {
            var faces = new List<PlanarFace>();
            var geometry = ramp.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine });
            if (geometry == null) return faces;

            var solids = new List<Solid>();
            foreach (var item in geometry)
            {
                if (item is Solid solid && solid.Volume > 1e-9) solids.Add(solid);
                else if (item is GeometryInstance instance)
                    solids.AddRange(instance.GetInstanceGeometry().OfType<Solid>().Where(s => s.Volume > 1e-9));
            }

            foreach (var solid in solids)
                foreach (Face face in solid.Faces)
                    if (face is PlanarFace planar && planar.FaceNormal.Z > 0.5) // steeper than 60 degrees is a side, not a surface
                        faces.Add(planar);
            return faces;
        }

        private static Floor FloorFrom(Document doc, PlanarFace face, FloorType type, IList<Level> levels)
        {
            var tolerance = doc.Application.ShortCurveTolerance;
            var normal = face.FaceNormal;

            // Outline of the face, as straight edges.
            var outlines = face.GetEdgesAsCurveLoops()
                .Select(loop => loop.SelectMany(curve => curve.Tessellate().Skip(1)).ToList())
                .Where(points => points.Count >= 3).ToList();
            if (outlines.Count == 0) throw new InvalidOperationException("The ramp surface has no closed outline.");

            var all = outlines.SelectMany(p => p).ToList();
            var lowZ = all.Min(p => p.Z);
            var level = levels.LastOrDefault(l => l.Elevation <= lowZ + 1e-6) ?? levels[0];

            // Which way is uphill on the plan, and how steep.
            var uphill = new XYZ(-normal.X, -normal.Y, 0);
            var sloped = uphill.GetLength() > 1e-6;

            var loops = new List<CurveLoop>();
            foreach (var outline in outlines)
            {
                var flat = new List<XYZ>();
                foreach (var p in outline.Select(p => new XYZ(p.X, p.Y, level.Elevation)))
                    if (flat.Count == 0 || flat[flat.Count - 1].DistanceTo(p) > tolerance) flat.Add(p);
                if (flat.Count > 1 && flat[0].DistanceTo(flat[flat.Count - 1]) <= tolerance) flat.RemoveAt(flat.Count - 1);
                if (flat.Count < 3) continue;

                var loop = new CurveLoop();
                for (var i = 0; i < flat.Count; i++) loop.Append(Line.CreateBound(flat[i], flat[(i + 1) % flat.Count]));
                loops.Add(loop);
            }
            if (loops.Count == 0) throw new InvalidOperationException("The ramp surface is too small to make a floor from.");

            Floor floor;
            if (sloped)
            {
                uphill = uphill.Normalize();
                var slope = Math.Sqrt(normal.X * normal.X + normal.Y * normal.Y) / normal.Z; // rise over run
                var tail = all.OrderBy(p => uphill.DotProduct(p)).First();
                var head = all.OrderByDescending(p => uphill.DotProduct(p)).First();
                var run = uphill.DotProduct(head - tail);
                var start = new XYZ(tail.X, tail.Y, level.Elevation);
                floor = Floor.Create(doc, loops, type.Id, level.Id, false, Line.CreateBound(start, start + uphill * run), slope);
            }
            else
            {
                floor = Floor.Create(doc, loops, type.Id, level.Id);
            }

            floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)?.Set(lowZ - level.Elevation);
            return floor;
        }
    }
}
