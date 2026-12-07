using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using MCP.Core.Compat;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Checks
{
    // Model checks. They read only.

    public sealed class CheckMissingTagsCommand : QueryCommandBase
    {
        public override string Name => "check_missing_tags";
        public override string Category => "Check";

        public override string Description =>
            "Finds the elements of one category that have no tag in the given views, and returns their ids per view. " +
            "category is the category name, e.g. 'Walls', 'Doors', 'Rooms'. Rooms, areas and spaces are checked against " +
            "their own kind of tag. A tag counts only in the view it is placed in.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("viewIds", "Ids of the views to check (from get_all_views).", "integer", required: true)
            .String("category", "Category name, e.g. 'Doors'.", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var category = ToolSupport.FindCategory(doc, context.Params.RequireString("category"));
            var views = new List<Dictionary<string, object>>();

            foreach (var viewId in ToolSupport.RequireIds(context.Params, "viewIds"))
            {
                var view = ToolSupport.RequireView(doc, viewId.GetIdValue());
                var tagged = Tagged(doc, view);
                var untagged = ToolSupport.ElementsOf(doc, category, view.Id)
                    .Select(e => e.Id.GetIdValue()).Where(id => !tagged.Contains(id)).OrderBy(id => id).ToList();

                views.Add(new Dictionary<string, object>
                {
                    ["viewId"] = view.Id.GetIdValue(),
                    ["viewName"] = view.Name,
                    ["category"] = category.Name,
                    ["untaggedElementIds"] = untagged,
                    ["count"] = untagged.Count
                });
            }

            return new Dictionary<string, object> { ["views"] = views, ["totalViews"] = views.Count };
        }

        /// <summary>Ids of everything a tag in this view points at.</summary>
        private static HashSet<long> Tagged(Document doc, View view)
        {
            var ids = new HashSet<long>();

            foreach (var tag in new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>())
                foreach (var id in tag.GetTaggedLocalElementIds())
                    ids.Add(id.GetIdValue());

            foreach (var tag in new FilteredElementCollector(doc, view.Id).OfClass(typeof(SpatialElementTag)).Cast<SpatialElementTag>())
            {
                ElementId id = null;
                if (tag is RoomTag room) id = room.TaggedLocalRoomId;
                else if (tag is AreaTag area) id = area.Area?.Id;
                else if (tag is SpaceTag space) id = space.Space?.Id;
                if (id != null && id != ElementId.InvalidElementId) ids.Add(id.GetIdValue());
            }
            return ids;
        }
    }

    public sealed class CheckInterferenceCommand : QueryCommandBase
    {
        public override string Name => "check_interference";
        public override string Category => "Check";

        public override string Description =>
            "Finds elements of two categories whose solids intersect (a clash check). categoryName1 is a category of this " +
            "model, e.g. 'Walls', 'Structural Framing', 'Ducts'. categoryName2 is a category of this model, or of a linked " +
            "model when linkInstanceId (the id of the Revit link instance) is given. Returns the element counts of both " +
            "sets, clashCount, and up to maxResults pairs (default 100) with ids, names and categories. Elements that only " +
            "touch are not clashes. Large categories take time.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("categoryName1", "First category, in this model.", required: true)
            .String("categoryName2", "Second category: in this model, or in the linked model when linkInstanceId is given.", required: true)
            .Integer("linkInstanceId", "Optional element id of the Revit link instance to check against.", false, -1)
            .Integer("maxResults", "Most clash pairs to return. Default 100.", false, 100)
            .Build();

        public override object Execute(CommandContext context)
        {
            var doc = context.Document;
            var args = context.Params;
            var name1 = args.RequireString("categoryName1");
            var name2 = args.RequireString("categoryName2");
            var max = Math.Max(0, args.GetInt("maxResults", 100));
            var set1 = ToolSupport.ElementsOf(doc, ToolSupport.FindCategory(doc, name1));

            var linkId = args.GetElementId("linkInstanceId");
            var clashes = new List<Dictionary<string, object>>();
            var count = 0;
            int set2Count;

            if (linkId != null && linkId.GetIdValue() > 0)
            {
                var link = doc.GetElement(linkId) as RevitLinkInstance
                           ?? throw McpException.NotFound($"Element {linkId.GetIdValue()} is not a Revit link.");
                var linkDoc = link.GetLinkDocument() ?? throw McpException.InvalidParams("The linked model is not loaded.");
                var set2 = ToolSupport.ElementsOf(linkDoc, ToolSupport.FindCategory(linkDoc, name2));
                set2Count = set2.Count;

                var transform = link.GetTotalTransform();
                var hostIds = set1.Select(e => e.Id).ToList();
                foreach (var other in set2)
                {
                    if (hostIds.Count == 0) break;
                    var hits = new HashSet<long>();
                    foreach (var solid in Solids(other))
                    {
                        var moved = SolidUtils.CreateTransformed(solid, transform);
                        foreach (var hit in new FilteredElementCollector(doc, hostIds).WherePasses(new ElementIntersectsSolidFilter(moved)))
                            if (hits.Add(hit.Id.GetIdValue()))
                            {
                                count++;
                                if (clashes.Count < max) clashes.Add(Pair(hit, other, true));
                            }
                    }
                }
            }
            else
            {
                var set2 = ToolSupport.ElementsOf(doc, ToolSupport.FindCategory(doc, name2));
                set2Count = set2.Count;
                var ids2 = set2.Select(e => e.Id).ToList();
                var seen = new HashSet<string>();

                foreach (var element in set1)
                {
                    if (ids2.Count == 0) break;
                    foreach (var hit in new FilteredElementCollector(doc, ids2).WherePasses(new ElementIntersectsElementFilter(element)))
                    {
                        var a = element.Id.GetIdValue();
                        var b = hit.Id.GetIdValue();
                        if (a == b) continue;
                        // the same pair is found from both sides when the two categories are the same
                        if (!seen.Add(Math.Min(a, b) + ":" + Math.Max(a, b))) continue;
                        count++;
                        if (clashes.Count < max) clashes.Add(Pair(element, hit, false));
                    }
                }
            }

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["categoryName1"] = name1,
                ["categoryName2"] = name2,
                ["set1Count"] = set1.Count,
                ["set2Count"] = set2Count,
                ["clashCount"] = count,
                ["returnedCount"] = clashes.Count,
                ["clashes"] = clashes
            };
        }

        private static Dictionary<string, object> Pair(Element first, Element second, bool secondIsLinked) => new Dictionary<string, object>
        {
            ["element1Id"] = first.Id.GetIdValue(),
            ["element1Name"] = first.Name,
            ["element1Category"] = first.Category?.Name,
            ["element2Id"] = second.Id.GetIdValue(),
            ["element2Name"] = second.Name,
            ["element2Category"] = second.Category?.Name,
            ["element2InLink"] = secondIsLinked
        };

        private static IEnumerable<Solid> Solids(Element element)
        {
            var geometry = element.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine });
            return geometry == null ? Enumerable.Empty<Solid>() : Solids(geometry);
        }

        private static IEnumerable<Solid> Solids(GeometryElement geometry)
        {
            foreach (var item in geometry)
            {
                if (item is Solid solid && solid.Volume > 1e-9) yield return solid;
                else if (item is GeometryInstance instance)
                    foreach (var inner in Solids(instance.GetInstanceGeometry()))
                        yield return inner;
            }
        }
    }
}
