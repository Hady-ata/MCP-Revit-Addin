using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using MCP.Core.Compat;
using MCP.Core;
using MCP.Core.Utilities;

namespace MCP.Core.Tools.Create
{
    /// <summary>
    /// create_stairs – straight-run assembled stairs between two levels.
    ///
    /// Uses <see cref="TransactionMode.Manual"/>: stairs can only be edited inside a
    /// <c>StairsEditScope</c>, which must be started OUTSIDE any transaction and owns its own inner
    /// Transaction. The whole scope is still a single undoable operation.
    ///
    /// Example: {"baseLevelName":"Level 1","topLevelName":"Level 2","start":[0,0],"end":[5000,0],"width":1200}
    /// </summary>
    public sealed class CreateStairsCommand : CommandBase
    {
        public override string Name => "create_stairs";
        public override string Category => "Create";
        public override TransactionMode TransactionMode => TransactionMode.Manual;

        public override string Description =>
            "Create a straight stair run. Params: baseLevelId|baseLevelName, topLevelId|topLevelName, start, end (run path in plan), " +
            "width (actual run width), justification (Left, Center, Right, LeftExterior, RightExterior), typeName (StairsType).";
        public override string ExampleParams =>
            "{\"baseLevelName\":\"Level 1\",\"topLevelName\":\"Level 2\",\"start\":[0,0],\"end\":[5000,0],\"width\":1200}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            if (doc.IsModifiable)
                throw new McpException(McpErrorCodes.TransactionFailed, "create_stairs cannot run inside an open transaction.");

            var baseLevel = ElementResolver.ResolveLevel(ctx, "baseLevel");
            var topLevel = ElementResolver.ResolveLevel(ctx, "topLevel");
            var start = p.RequireXyz("start");
            var end = p.RequireXyz("end");
            var path = GeometryParser.CreateLine(new XYZ(start.X, start.Y, baseLevel.Elevation), new XYZ(end.X, end.Y, baseLevel.Elevation));
            var justification = p.GetEnum("justification", StairsRunJustification.Center);
            var width = p.GetLength("width");
            var stairsType = p.Has("typeName") || p.Has("typeId") ? ElementResolver.ResolveType<StairsType>(ctx) : null;

            ElementId stairsId;
            var collector = new FailureCollector();
            using (var scope = new StairsEditScope(doc, "MCP: create_stairs"))
            {
                stairsId = scope.Start(baseLevel.Id, topLevel.Id);
                using (var tx = new Transaction(doc, "MCP: stairs run"))
                {
                    var options = tx.GetFailureHandlingOptions();
                    options.SetFailuresPreprocessor(collector);
                    tx.SetFailureHandlingOptions(options);
                    tx.Start();
                    try
                    {
                        var run = StairsRun.CreateStraightRun(doc, stairsId, path, justification);
                        if (width.HasValue) run.ActualRunWidth = width.Value;
                        if (stairsType != null) doc.GetElement(stairsId).ChangeTypeId(stairsType.Id);
                        tx.Commit();
                    }
                    catch
                    {
                        if (tx.HasStarted() && !tx.HasEnded()) tx.RollBack();
                        TransactionRunner.AppendWarnings(ctx.Warnings, collector);
                        throw; // disposing the un-committed scope cancels it
                    }
                }
                scope.Commit(collector);
            }
            TransactionRunner.AppendWarnings(ctx.Warnings, collector);

            var stairs = doc.GetElement(stairsId) as Stairs;
            return ElementSerializer.Created(doc, new[] { stairsId }, ctx.Units, new Dictionary<string, object>
            {
                ["risers"] = stairs?.ActualRisersNumber,
                ["riserHeight"] = stairs == null ? (double?)null : ctx.Units.FromInternal(stairs.ActualRiserHeight),
                ["treadDepth"] = stairs == null ? (double?)null : ctx.Units.FromInternal(stairs.ActualTreadDepth)
            });
        }
    }

    /// <summary>
    /// create_railing – railings on stairs/ramps or along a sketched path.
    /// Examples:
    ///   {"stairsId":12345,"placement":"Treads"}
    ///   {"points":[[0,0],[5000,0],[5000,3000]],"levelName":"Level 2","typeName":"900mm Pipe"}
    /// </summary>
    public sealed class CreateRailingCommand : ModelCommandBase
    {
        public override string Name => "create_railing";
        public override string Category => "Create";
        public override string Description =>
            "Create railings. Either stairsId (+placement Treads|Stringers) or a path: points (open polyline) | curves, + level. Optional typeId|typeName (RailingType).";
        public override string ExampleParams => "{\"points\":[[0,0],[5000,0],[5000,3000]],\"levelName\":\"Level 2\"}";

        public override object Execute(CommandContext ctx)
        {
            var doc = ctx.Document;
            var p = ctx.Params;
            var type = ElementResolver.ResolveType<RailingType>(ctx);

            var stairsId = p.GetElementId("stairsId");
            if (stairsId != null)
            {
                var placement = p.GetEnum("placement", RailingPlacementPosition.Treads);
                var created = Railing.Create(doc, stairsId, type.Id, placement);
                return ElementSerializer.Created(doc, created, ctx.Units);
            }

            var level = ElementResolver.ResolveLevel(ctx);
            var loop = new CurveLoop();
            if (p.Has("curves"))
            {
                foreach (var c in p.GetArray("curves")) loop.Append(GeometryParser.ParseCurve(p, c));
            }
            else
            {
                var pts = p.GetArray("points").Select(e => p.ParseXyz(e)).Select(x => new XYZ(x.X, x.Y, level.Elevation)).ToList();
                if (pts.Count < 2) throw McpException.InvalidParams("'points' needs at least 2 points.");
                for (var i = 0; i < pts.Count - 1; i++) loop.Append(GeometryParser.CreateLine(pts[i], pts[i + 1]));
            }

            var railing = Railing.Create(doc, loop, type.Id, level.Id);
            ParameterHelper.ApplyParameterMap(railing, p.GetObject("parameters"), ctx.Units);
            return ElementSerializer.Created(railing, ctx.Units);
        }
    }
}
