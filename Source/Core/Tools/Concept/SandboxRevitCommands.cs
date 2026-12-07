using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using MCP.Core.Compat;
using MCP.Core.Sandbox;
using MCP.Core.Tools.Creation;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Concept
{
    /// <summary>
    /// sandbox_import_from_revit: what a 3D view shows, as triangles, laid into the sandbox as context.
    /// It reads the model and changes nothing in it.
    /// </summary>
    public sealed class SandboxImportFromRevitCommand : SandboxTool
    {
        public override string Name => "sandbox_import_from_revit";

        public override string Description =>
            "Brings what a Revit 3D view shows into the sandbox as context: the existing building or surroundings, as plain " +
            "geometry to design against or to review. Nothing in the model changes. What is imported is what the view " +
            "shows, so hide or isolate in the view first, or pass 'categories'. The geometry is written to a file and drawn " +
            "by the viewer in its material colours; it does not count in the areas. An earlier import is replaced unless " +
            "'keepPrevious' is true. Large models: use 'coarse' and a category list; the import stops at 'maxTriangles' and " +
            "says so with 'truncated'. Linked models shown in the view are included.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Integer("viewId", "3D view id. Omit for the active view if it is 3D, else the default {3D} view.")
            .Array("categories", "Only these categories (names, partial match), e.g. ['Walls','Floors','Roofs'].", "string")
            .String("detail", "How finely curved faces are split: 'coarse', 'medium' (default) or 'fine'.", false, "medium")
            .Integer("maxTriangles", "Triangle budget. Default 300,000: the viewer is a plain browser page.", false, 300000)
            .Boolean("keepPrevious", "Keep earlier imports. Default false.", false, false)
            .String("name", "Display name.")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var args = context.Params;

            View3D view;
            var id = args.GetElementId("viewId");
            if (id != null && id != ElementId.InvalidElementId)
                view = doc.GetElement(id) as View3D ?? throw SandboxOps.Fail($"View {id.GetIdValue()} is not a 3D view.");
            else
                view = doc.ActiveView as View3D
                       ?? new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>().Where(v => !v.IsTemplate)
                           .OrderBy(v => v.Name == "{3D}" ? 0 : v.IsPerspective ? 2 : 1).FirstOrDefault()
                       ?? throw SandboxOps.Fail("The model has no 3D view. Create one, or pass viewId.");
            if (view.IsTemplate) throw SandboxOps.Fail("A view template cannot be imported.");

            var detail = (args.GetString("detail") ?? "medium").Trim().ToLowerInvariant();
            if (detail != "coarse" && detail != "medium" && detail != "fine") throw SandboxOps.Fail("'detail' must be 'coarse', 'medium' or 'fine'.");

            var collector = new MeshCollector(doc, detail == "coarse" ? 2 : detail == "fine" ? 9 : 5, Math.Max(1000, args.GetInt("maxTriangles", 300000)),
                (args.GetStringList("categories") ?? new List<string>()).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList());
            using (var exporter = new CustomExporter(doc, collector) { IncludeGeometricObjects = false, ShouldStopOnError = false })
                exporter.Export((View)view);

            if (collector.Triangles == 0)
                throw SandboxOps.Fail($"View '{view.Name}' shows no geometry{(collector.Wanted.Count > 0 ? " in the categories asked for" : "")}.");

            var display = string.IsNullOrWhiteSpace(args.GetString("name")) ? $"{doc.Title} - {view.Name}" : args.GetString("name").Trim();
            var file = Path.Combine(SandboxServer.ContextFolder,
                $"{SandboxScene.SafeName(doc.Title)}_{SandboxScene.SafeName(view.Name)}_{DateTime.Now:yyyyMMdd_HHmmss}.json".Replace(' ', '-'));
            collector.Write(file, display, doc.Title, view.Name);

            string contextId = null;
            SandboxScene.Change(false, scene =>
            {
                var list = (JsonArray)scene["context"];
                if (!args.GetBool("keepPrevious", false)) list.Clear();
                contextId = SandboxScene.NextId(scene, "x");
                list.Add(new JsonObject
                {
                    ["id"] = contextId, ["name"] = display, ["file"] = file, ["document"] = doc.Title, ["view"] = view.Name,
                    ["elements"] = collector.Elements, ["triangles"] = collector.Triangles, ["visible"] = true
                });
            });

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["filePath"] = file,
                ["fileSizeKb"] = (int)Math.Ceiling(new FileInfo(file).Length / 1024.0),
                ["view"] = view.Name,
                ["document"] = doc.Title,
                ["elements"] = collector.Elements,
                ["triangles"] = collector.Triangles,
                ["groups"] = collector.Groups,
                ["categories"] = collector.Categories,
                ["truncated"] = collector.Truncated,
                ["boundsMm"] = new Dictionary<string, object> { ["min"] = collector.Min, ["max"] = collector.Max },
                ["contextId"] = contextId,
                ["hint"] = SandboxServer.ViewerOpen ? "The open viewer shows it within a second or two." : "Open the viewer with sandbox_open to see it."
            };
        }

        /// <summary>Collects the triangles Revit hands out for a view, grouped by category and material colour. Points are kept in mm.</summary>
        private sealed class MeshCollector : IExportContext
        {
            private sealed class Group
            {
                public string Name, Color;
                public double Opacity;
                public readonly List<int> Positions = new List<int>();
                public readonly List<int> Indices = new List<int>();
            }

            private readonly Stack<Transform> _transforms = new Stack<Transform>();
            private readonly Stack<Document> _documents = new Stack<Document>();
            private readonly Dictionary<string, Group> _groups = new Dictionary<string, Group>();
            private readonly HashSet<string> _categories = new HashSet<string>();
            private readonly int _detail, _budget;
            private string _category, _color = "#B8B8B4";
            private double _opacity = 1;
            private bool _counted;

            public readonly List<string> Wanted;
            public int Elements, Triangles;
            public bool Truncated;
            public readonly int[] Min = { int.MaxValue, int.MaxValue, int.MaxValue }, Max = { int.MinValue, int.MinValue, int.MinValue };
            public int Groups => _groups.Count;
            public List<string> Categories => _categories.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();

            public MeshCollector(Document doc, int detail, int budget, List<string> wanted)
            {
                _detail = detail;
                _budget = budget;
                Wanted = wanted;
                _documents.Push(doc);
                _transforms.Push(Transform.Identity);
            }

            public bool Start() => true;
            public void Finish() { }
            public bool IsCanceled() => Truncated;

            public RenderNodeAction OnViewBegin(ViewNode node)
            {
                node.LevelOfDetail = _detail;
                return RenderNodeAction.Proceed;
            }

            public void OnViewEnd(ElementId elementId) { }

            public RenderNodeAction OnElementBegin(ElementId elementId)
            {
                var name = _documents.Peek().GetElement(elementId)?.Category?.Name;
                _counted = false;
                // Inside a family instance or a link the outer element already decided.
                if (name == null) return RenderNodeAction.Proceed;
                if (Wanted.Count > 0 && !Wanted.Any(w => name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0) && !(_documents.Peek().GetElement(elementId) is RevitLinkInstance))
                    return RenderNodeAction.Skip;
                _category = name;
                return RenderNodeAction.Proceed;
            }

            public void OnElementEnd(ElementId elementId) { }

            public RenderNodeAction OnInstanceBegin(InstanceNode node)
            {
                _transforms.Push(_transforms.Peek().Multiply(node.GetTransform()));
                return RenderNodeAction.Proceed;
            }

            public void OnInstanceEnd(InstanceNode node) => _transforms.Pop();

            public RenderNodeAction OnLinkBegin(LinkNode node)
            {
                var linked = node.GetDocument();
                if (linked == null) return RenderNodeAction.Skip;
                _documents.Push(linked);
                _transforms.Push(_transforms.Peek().Multiply(node.GetTransform()));
                return RenderNodeAction.Proceed;
            }

            public void OnLinkEnd(LinkNode node)
            {
                // Only when OnLinkBegin went in.
                if (_documents.Count > 1 && node.GetDocument() != null)
                {
                    _documents.Pop();
                    _transforms.Pop();
                }
            }

            public RenderNodeAction OnFaceBegin(FaceNode node) => RenderNodeAction.Proceed;
            public void OnFaceEnd(FaceNode node) { }
            public void OnRPC(RPCNode node) { }
            public void OnLight(LightNode node) { }

            public void OnMaterial(MaterialNode node)
            {
                var color = node.Color;
                _color = color != null && color.IsValid ? $"#{color.Red:X2}{color.Green:X2}{color.Blue:X2}" : "#B8B8B4";
                _opacity = Math.Round(Math.Max(0.1, 1 - node.Transparency), 2);
            }

            public void OnPolymesh(PolymeshTopology mesh)
            {
                if (Truncated || _category == null) return;
                if (Triangles + mesh.NumberOfFacets > _budget)
                {
                    Truncated = true;
                    return;
                }

                var key = _category + "|" + _color + "|" + _opacity.ToString(CultureInfo.InvariantCulture);
                if (!_groups.TryGetValue(key, out var group)) _groups[key] = group = new Group { Name = _category, Color = _color, Opacity = _opacity };
                if (!_counted)
                {
                    Elements++;
                    _counted = true;
                    _categories.Add(_category);
                }

                var transform = _transforms.Peek();
                var first = group.Positions.Count / 3;
                foreach (var point in mesh.GetPoints())
                {
                    var p = transform.OfPoint(point);
                    var mm = new[] { (int)Math.Round(Metric.Mm(p.X)), (int)Math.Round(Metric.Mm(p.Y)), (int)Math.Round(Metric.Mm(p.Z)) };
                    for (var i = 0; i < 3; i++)
                    {
                        Min[i] = Math.Min(Min[i], mm[i]);
                        Max[i] = Math.Max(Max[i], mm[i]);
                    }
                    group.Positions.AddRange(mm);
                }
                foreach (var facet in mesh.GetFacets())
                {
                    group.Indices.Add(first + facet.V1);
                    group.Indices.Add(first + facet.V2);
                    group.Indices.Add(first + facet.V3);
                }
                Triangles += mesh.NumberOfFacets;
            }

            public void Write(string file, string name, string document, string view)
            {
                using (var writer = new StreamWriter(file, false, new UTF8Encoding(false)))
                {
                    writer.Write("{\"name\":" + JsonCompat.Serialize(name) + ",\"document\":" + JsonCompat.Serialize(document) + ",\"view\":" + JsonCompat.Serialize(view) + ",\"units\":\"mm\"");
                    writer.Write($",\"boundsMm\":{{\"min\":[{string.Join(",", Min)}],\"max\":[{string.Join(",", Max)}]}},\"groups\":[");
                    var firstGroup = true;
                    foreach (var group in _groups.Values)
                    {
                        if (!firstGroup) writer.Write(',');
                        firstGroup = false;
                        writer.Write("{\"name\":" + JsonCompat.Serialize(group.Name) + ",\"color\":\"" + group.Color + "\",\"opacity\":" + group.Opacity.ToString(CultureInfo.InvariantCulture) + ",\"positions\":[");
                        writer.Write(string.Join(",", group.Positions));
                        writer.Write("],\"indices\":[");
                        writer.Write(string.Join(",", group.Indices));
                        writer.Write("]}");
                    }
                    writer.Write("]}");
                }
            }
        }
    }

    /// <summary>
    /// sandbox_send_to_revit: the agreed massing becomes Mass elements in the model, with levels at the
    /// floor heights and, when asked, a floor per storey. One Undo step.
    /// </summary>
    public sealed class SandboxSendToRevitCommand : ModelCommandBase
    {
        private const string Application = "MCP Sandbox";

        public override string Name => "sandbox_send_to_revit";
        public override string Category => SandboxTool.Group;
        public override string TransactionName => "MCP: sandbox to Revit";

        public override string Description =>
            "Puts the sandbox massing into the Revit model, once the user has agreed to it. Each mass becomes a Mass-" +
            "category DirectShape at the same coordinates (mm in the sandbox = the model's coordinates); freeform forms are " +
            "sent as faceted shapes. Voids are not sent. With 'createLevels' a level is made at every floor height that has " +
            "no level within 10 mm; with 'createFloors' a floor of the mass's outline is placed at every storey. Every " +
            "element is marked 'SBX:<sandbox id>', so sending the same id again replaces what it made before. It is one " +
            "Undo step. Masses are hidden in most views: tell the user to turn on 'Show Mass' or the Mass category.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("ids", "Ids of masses and forms to send. Omit for all.", "string")
            .Boolean("createMasses", "Create the masses as Mass elements. Default true.", false, true)
            .Boolean("createLevels", "Create levels at floor heights. Default true.", false, true)
            .Boolean("createFloors", "Create a floor per storey of each mass. Default false.", false, false)
            .String("floorTypeName", "Floor type name for createFloors (the default floor type when omitted).")
            .String("levelPrefix", "Prefix for new level names. Default 'SBX'.", false, "SBX")
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var args = context.Params;
            var wanted = new HashSet<string>(args.GetStringList("ids") ?? new List<string>());
            bool makeMasses = args.GetBool("createMasses", true), makeLevels = args.GetBool("createLevels", true), makeFloors = args.GetBool("createFloors", false);
            if (!makeMasses && !makeLevels && !makeFloors) throw SandboxOps.Fail("Nothing to do: createMasses, createLevels and createFloors are all false.");

            List<JsonObject> masses, forms;
            JsonObject scene;
            lock (SandboxScene.Gate)
            {
                scene = (JsonObject)JsonNode.Parse(SandboxScene.Scene.ToJsonString());
                masses = SandboxScene.Items(scene, "masses").Where(m => wanted.Count == 0 || wanted.Contains(SandboxScene.Text(m, "id"))).ToList();
                forms = SandboxScene.Items(scene, "forms").Where(f => wanted.Count == 0 || wanted.Contains(SandboxScene.Text(f, "id"))).ToList();
            }
            var unknown = wanted.Where(id => masses.All(m => SandboxScene.Text(m, "id") != id) && forms.All(f => SandboxScene.Text(f, "id") != id)).ToList();
            if (unknown.Count > 0) throw SandboxOps.Fail($"no mass or form '{string.Join("', '", unknown)}'");

            var skipped = masses.Where(m => SandboxScene.Flag(m, "void")).Concat(forms.Where(f => SandboxScene.Flag(f, "void"))).Select(m => SandboxScene.Text(m, "id")).ToList();
            masses = masses.Where(m => !SandboxScene.Flag(m, "void")).ToList();
            forms = forms.Where(f => !SandboxScene.Flag(f, "void")).ToList();
            if (masses.Count + forms.Count == 0) throw SandboxOps.Fail("There is nothing to send: the scene has no solid masses or forms" + (wanted.Count > 0 ? " among those ids." : "."));

            FloorType floorType = null;
            if (makeFloors)
            {
                var typeName = args.GetString("floorTypeName");
                floorType = !string.IsNullOrWhiteSpace(typeName)
                    ? ToolSupport.FindType<FloorType>(doc, typeName, "Floor type")
                    : doc.GetElement(doc.GetDefaultElementTypeId(ElementTypeGroup.FloorType)) as FloorType
                      ?? new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().FirstOrDefault(t => !t.IsFoundationSlab)
                      ?? throw SandboxOps.Fail("The model has no floor type to make the floors with.");
            }

            // What an earlier send of the same ids made goes first.
            var sending = new HashSet<string>(masses.Concat(forms).Select(m => "SBX:" + SandboxScene.Text(m, "id")));
            var old = new FilteredElementCollector(doc).OfClass(typeof(DirectShape)).Cast<DirectShape>()
                .Where(s => s.ApplicationId == Application && sending.Contains(s.ApplicationDataId ?? "")).Select(s => s.Id).ToList();
            old.AddRange(new FilteredElementCollector(doc).OfClass(typeof(Floor)).WhereElementIsNotElementType()
                .Where(f => sending.Contains(f.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "")).Select(f => f.Id));
            var replaced = old.Count;
            if (old.Count > 0) doc.Delete(old);

            // Levels: one within 10 mm is reused, else made when asked.
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            var names = new HashSet<string>(levels.Select(l => l.Name), StringComparer.OrdinalIgnoreCase);
            var prefix = string.IsNullOrWhiteSpace(args.GetString("levelPrefix")) ? "SBX" : args.GetString("levelPrefix").Trim();
            var levelsCreated = new List<string>();
            var tolerance = Metric.FromMm(10);

            Level LevelAt(double mm, bool create)
            {
                var feet = Metric.FromMm(mm);
                var level = levels.OrderBy(l => Math.Abs(l.ProjectElevation - feet)).FirstOrDefault(l => Math.Abs(l.ProjectElevation - feet) <= tolerance);
                if (level != null || !create) return level;

                level = Level.Create(doc, feet);
                var name = $"{prefix} {(mm >= 0 ? "+" : "")}{(mm / 1000).ToString("0.00", CultureInfo.InvariantCulture)}";
                for (var n = 2; names.Contains(name); n++) name = $"{prefix} {(mm >= 0 ? "+" : "")}{(mm / 1000).ToString("0.00", CultureInfo.InvariantCulture)} ({n})";
                level.Name = name;
                names.Add(name);
                levels.Add(level);
                levelsCreated.Add(name);
                return level;
            }

            Level Below(double mm) => levels.Where(l => l.ProjectElevation <= Metric.FromMm(mm) + tolerance).OrderByDescending(l => l.ProjectElevation).FirstOrDefault()
                                      ?? levels.OrderBy(l => l.ProjectElevation).FirstOrDefault();

            var category = new ElementId(BuiltInCategory.OST_Mass);
            if (!DirectShape.IsValidCategoryId(category, doc))
            {
                category = new ElementId(BuiltInCategory.OST_GenericModel);
                context.Warnings.Add("This model does not take DirectShapes in the Mass category; Generic Models was used.");
            }

            DirectShape Shape(JsonObject item, IList<GeometryObject> geometry)
            {
                var shape = DirectShape.CreateElement(doc, category);
                shape.ApplicationId = Application;
                shape.ApplicationDataId = "SBX:" + SandboxScene.Text(item, "id");
                shape.SetShape(geometry);
                var name = SandboxScene.Text(item, "name");
                if (!string.IsNullOrWhiteSpace(name)) shape.Name = name;
                shape.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(shape.ApplicationDataId);
                var use = SandboxScene.Text(item, "use");
                if (!string.IsNullOrWhiteSpace(use)) shape.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(use);
                return shape;
            }

            var created = new List<object>();
            var floorsCreated = 0;
            foreach (var mass in masses)
            {
                var id = SandboxScene.Text(mass, "id");
                var footprint = SandboxScene.Points(mass["footprint"]);
                if (SandboxScene.Area(footprint) < 0) footprint.Reverse();
                double baseMm = SandboxScene.Num(mass, "base"), height = SandboxScene.Num(mass, "height"), floorHeight = Math.Max(1, SandboxScene.Num(mass, "floorHeight", 3500));
                var floors = Math.Max(1, SandboxScene.Int(mass, "floors", 1));

                if (makeLevels)
                    for (var i = 0; i < floors; i++) LevelAt(baseMm + i * floorHeight, true);

                long? massId = null;
                try
                {
                    if (makeMasses)
                    {
                        var loop = new CurveLoop();
                        var points = footprint.Select(p => Metric.FromMm(p[0], p[1], baseMm)).ToList();
                        for (var i = 0; i < points.Count; i++) loop.Append(Line.CreateBound(points[i], points[(i + 1) % points.Count]));
                        var solid = GeometryCreationUtilities.CreateExtrusionGeometry(new[] { loop }, XYZ.BasisZ, Metric.FromMm(height));
                        massId = Shape(mass, new GeometryObject[] { solid }).Id.GetIdValue();
                    }

                    if (makeFloors)
                        for (var i = 0; i < floors; i++)
                        {
                            var at = baseMm + i * floorHeight;
                            var level = LevelAt(at, false) ?? Below(at) ?? throw new InvalidOperationException("the model has no level to host a floor");
                            var floor = Floors.Create(doc, floorType, level, new[] { (IList<XYZ>)footprint.Select(p => Metric.FromMm(p[0], p[1], 0)).ToList() },
                                at - Metric.Mm(level.ProjectElevation));
                            floor.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set("SBX:" + id);
                            floorsCreated++;
                        }
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is InvalidOperationException)
                {
                    // One bad outline (crossing itself, a very short edge) must not stop the others.
                    context.Warnings.Add($"'{SandboxScene.Text(mass, "name")}' ({id}) could not be made: {ex.Message}");
                    continue;
                }

                created.Add(new Dictionary<string, object>
                {
                    ["sandboxId"] = id, ["name"] = SandboxScene.Text(mass, "name"), ["massId"] = massId, ["baseLevel"] = (LevelAt(baseMm, false) ?? Below(baseMm))?.Name
                });
            }

            if (makeMasses)
                foreach (var form in forms)
                {
                    var id = SandboxScene.Text(form, "id");
                    var mesh = FormMesh.Build(scene, form, out var problem);
                    if (mesh == null)
                    {
                        context.Warnings.Add($"'{SandboxScene.Text(form, "name")}' ({id}) was not sent: {problem}");
                        continue;
                    }

                    try
                    {
                        var builder = new TessellatedShapeBuilder { Target = TessellatedShapeBuilderTarget.AnyGeometry, Fallback = TessellatedShapeBuilderFallback.Mesh };
                        builder.OpenConnectedFaceSet(true);
                        foreach (var t in mesh.Triangles)
                        {
                            var corners = t.Select(i => Metric.FromMm(mesh.Vertices[i][0], mesh.Vertices[i][1], mesh.Vertices[i][2])).ToList();
                            // A triangle squeezed to a line (a cap point on its ring, a path doubling back) is left out.
                            if (corners[0].DistanceTo(corners[1]) < 1e-4 || corners[1].DistanceTo(corners[2]) < 1e-4 || corners[2].DistanceTo(corners[0]) < 1e-4) continue;
                            if ((corners[1] - corners[0]).CrossProduct(corners[2] - corners[0]).GetLength() < 1e-8) continue;
                            builder.AddFace(new TessellatedFace(corners, ElementId.InvalidElementId));
                        }
                        builder.CloseConnectedFaceSet();
                        builder.Build();
                        var shape = Shape(form, builder.GetBuildResult().GetGeometricalObjects());
                        var low = mesh.Vertices.Min(v => v[2]);
                        created.Add(new Dictionary<string, object>
                        {
                            ["sandboxId"] = id, ["name"] = SandboxScene.Text(form, "name"), ["massId"] = shape.Id.GetIdValue(), ["baseLevel"] = (LevelAt(low, false) ?? Below(low))?.Name
                        });
                    }
                    catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is InvalidOperationException)
                    {
                        context.Warnings.Add($"'{SandboxScene.Text(form, "name")}' ({id}) could not be made: {ex.Message}");
                    }
                }

            var result = new Dictionary<string, object>
            {
                ["status"] = "success",
                ["created"] = created,
                ["levelsCreated"] = levelsCreated,
                ["replacedElements"] = replaced,
                ["note"] = "Masses are Mass-category DirectShapes marked 'SBX:<sandbox id>'; sending the same ids again replaces them. Turn on the Mass category / 'Show Mass' in the view to see them."
            };
            if (makeFloors) result["floorsCreated"] = floorsCreated;
            if (skipped.Count > 0) result["skippedVoids"] = skipped;
            return result;
        }
    }
}
