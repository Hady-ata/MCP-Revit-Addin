using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using MCP.Core.Sandbox;

namespace MCP.Core.Tools.Concept
{
    // The Concept Sandbox: early massing kept outside the Revit model. What each tool does to the scene
    // is in Core/Sandbox/SandboxOps.cs (no Revit API); these classes are the tool names, the words and
    // the argument lists. Answers carry "status"; errors are {"status":"error","message":...}.

    public abstract class SandboxTool : QueryCommandBase
    {
        public const string Group = "Concept Sandbox";

        public override string Category => Group;
        public override bool ReadOnly => false; // changes the sandbox scene, never the model

        protected static JsonObject Args(CommandContext context) =>
            context.Params.Root.ValueKind == JsonValueKind.Object ? (JsonObject)JsonNode.Parse(context.Params.Root.GetRawText()) : new JsonObject();
    }

    public sealed class SandboxOpenCommand : SandboxTool
    {
        public override string Name => "sandbox_open";

        public override string Description =>
            "Opens the Concept Sandbox: a light 3D scene for early design (massing options, stacking, area and FAR studies) " +
            "that lives outside the Revit model. Work there first and send to Revit only when the user agrees. The viewer is " +
            "a page in the user's browser, served by this add-in on this computer; it follows every change you make. It is a " +
            "viewer only: the user orbits and looks, and cannot draw or edit in it. Each project name is its own scene, " +
            "saved after every change. Returns the address, the project, whether a viewer is already open and the other " +
            "projects.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("project", "Project / scene name. Omit to reopen the last one ('default' the first time).")
            .Boolean("openBrowser", "Open the viewer in the user's browser. Default true; it is not opened twice.", false, true)
            .Build();

        public override object Execute(CommandContext context) => SandboxOps.Open(Args(context));
    }

    public sealed class SandboxSetSiteCommand : SandboxTool
    {
        public override string Name => "sandbox_set_site";

        public override string Description =>
            "Sets the site of the sandbox scene: its boundary and the planning limits to check the massing against (floor " +
            "area ratio, height, ground coverage, setback). Coordinates are mm, in Revit's model coordinates. A limit given " +
            "as null is removed; one left out stays. Returns the metrics with a 'checks' list (FAR, site coverage, height; a " +
            "mass over the boundary or inside the setback is listed only when it happens).";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("boundary", "Boundary polygon [[x,y],...] in mm. Omit to keep the boundary and change only the limits.", "array")
            .String("name", "Site name.")
            .Number("maxFar", "Maximum floor area ratio (GFA / site area).")
            .Number("maxHeightM", "Maximum building height in metres.")
            .Number("maxCoveragePct", "Maximum ground coverage in %.")
            .Number("setbackM", "Minimum distance from the boundary in metres.")
            .Boolean("clear", "Remove the site.", false, false)
            .Build();

        public override object Execute(CommandContext context) => SandboxOps.SetSite(Args(context));
    }

    public sealed class SandboxAddMassesCommand : SandboxTool
    {
        public override string Name => "sandbox_add_masses";

        public override string Description =>
            "Adds building masses to the sandbox scene: extruded footprints with a use and a number of floors. Each mass: " +
            "'name', 'use' (residential, office, retail, hotel, parking, amenity, podium, core, landscape, education, " +
            "healthcare, industrial, mixed: it sets the colour and the area breakdown), and its outline as 'footprint' " +
            "[[x,y],...] or 'box' {x, y, width, depth, rotationDeg} where x,y is the CENTRE; 'base' (mm above 0, default 0), " +
            "'floors' and 'floorHeight' (mm, default 3500), or 'height' (mm) instead of floors. Optional: 'void' true (a " +
            "hole: floors of other masses it passes through lose the shared area), 'opacity', 'color' '#rrggbb', " +
            "'efficiency' (net / gross, default 0.8), 'notes'. All lengths in mm. Returns the new ids and the metrics: GFA, " +
            "NSA, footprint, height, the breakdown by use and by mass, and the site checks. Look at the result with " +
            "sandbox_capture.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("masses", "JSON array of masses, e.g. [{\"name\":\"Podium\",\"use\":\"retail\",\"box\":{\"x\":0,\"y\":0,\"width\":60000,\"depth\":40000},\"floors\":3,\"floorHeight\":4500}]", "object", true)
            .Boolean("replaceAll", "Delete every existing mass first (a fresh option). Default false.", false, false)
            .Build();

        public override object Execute(CommandContext context) => SandboxOps.AddMasses(Args(context));
    }

    public sealed class SandboxUpdateMassesCommand : SandboxTool
    {
        public override string Name => "sandbox_update_masses";

        public override string Description =>
            "Changes masses of the sandbox scene. Each update names a mass by 'id' and gives only what changes: 'name', " +
            "'use', 'footprint' or 'box', 'base', 'floors', 'floorHeight', 'height', 'opacity', 'void', 'color', " +
            "'efficiency', 'notes'; and to transform it: 'move' [dx,dy,dz] mm, 'rotateDeg' (about its centre, " +
            "counter-clockwise) and 'scale' (a number, or [x,y], about its centre). Changing floors or floorHeight " +
            "recomputes the height; changing only the height recomputes the floors. Returns the ids changed and the metrics.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("updates", "JSON array of changes, e.g. [{\"id\":\"m3\",\"floors\":25},{\"id\":\"m4\",\"move\":[5000,0,0]}]", "object", true)
            .Build();

        public override object Execute(CommandContext context) => SandboxOps.UpdateMasses(Args(context));
    }

    public sealed class SandboxAddFreeformCommand : SandboxTool
    {
        public override string Name => "sandbox_add_freeform";

        public override string Description =>
            "Adds freeform geometry to the sandbox scene: curves, and forms made from them (twisting or tapering towers, " +
            "curved bridges, organic shapes, curved atria). A curve: 'name', 'points' [[x,y,z],...] in mm, 'mode' 'poly' " +
            "(straight between the points, default), 'through' (smooth, passing through them) or 'cv' (smooth, pulled by " +
            "them), 'closed' true for a profile. A form: 'name', 'type' 'sweep' (one closed profile carried along a path), " +
            "'sweepBlend' (two or more profiles along a path, changing from one to the next) or 'loft' (through two or " +
            "more profiles in order, no path), 'path' and 'profiles' as curve ids, 'void' true to show it as a hole, 'use', " +
            "'floorHeight'. Inside one call '$0' means the first curve of that call, '$1' the second. A profile is taken " +
            "where it is drawn, relative to the start of the path. Give 'id' to change an existing curve or form. The " +
            "add-in builds the forms itself: their volume, top and an estimated floor area (volume / floor height) are in " +
            "the metrics. A void form is drawn as a hole but is not subtracted from other masses.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("curves", "Curves to add or change (JSON array).", "object")
            .Array("forms", "Forms to add or change (JSON array).", "object")
            .Build();

        public override object Execute(CommandContext context) => SandboxOps.AddFreeform(Args(context));
    }

    public sealed class SandboxAddOverlayCommand : SandboxTool
    {
        public override string Name => "sandbox_add_overlay";

        public override string Description =>
            "Lays a drawing into the sandbox scene at its real size, as a reference to build over: a plan flat on the " +
            "ground, or an elevation or section standing upright. The size comes from the page size and the drawing scale " +
            "(1:100 unless 'scale' says otherwise), or from 'widthMm'. An image (png, jpg, bmp, gif) is drawn in the viewer. " +
            "A PDF page is placed at the right size but the viewer shows only its frame and name, because this add-in has " +
            "no PDF renderer: give an image of the page to see the drawing. Give 'id' to move, turn or resize an overlay.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("filePath", "Full path of the PDF or image file.", true)
            .Integer("page", "PDF page number (1-based). Default 1.", false, 1)
            .String("plane", "'plan' (default), 'elevation' or 'section' (upright, standing on the rotationDeg line).", false, "plan")
            .Array("origin", "Bottom-left corner [x,y,z] mm. Default [0,0,0].", "number")
            .Number("scale", "Drawing scale denominator, e.g. 100 for 1:100 (used when widthMm is not given).")
            .Number("widthMm", "Real width of the page in mm (overrides scale).")
            .Number("rotationDeg", "Rotation in degrees (counter-clockwise, in plan).")
            .Number("opacity", "Opacity 0.05-1. Default 0.7.")
            .String("name", "Display name.")
            .String("id", "Id of an existing overlay to change instead of adding a new one.")
            .Build();

        public override object Execute(CommandContext context) => SandboxOps.AddOverlay(Args(context));
    }

    public sealed class SandboxDeleteCommand : SandboxTool
    {
        public override string Name => "sandbox_delete";
        public override bool Destructive => true;

        public override string Description =>
            "Deletes things from the sandbox scene by id (masses, forms, curves, comments, overlays, imported context), or " +
            "everything of one kind with 'what'. Deleting a curve also deletes the forms made from it. Masses, curves and " +
            "forms come back with sandbox_undo; comments, overlays and context do not. Returns how many were removed.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Array("ids", "Ids to delete.", "string")
            .String("what", "Optional: 'all-masses', 'all-forms', 'all-curves', 'all-comments', 'all-overlays', 'all-context'.")
            .Build();

        public override object Execute(CommandContext context) => SandboxOps.Delete(Args(context));
    }

    public sealed class SandboxUndoCommand : SandboxTool
    {
        public override string Name => "sandbox_undo";

        public override string Description =>
            "Steps back through the changes of the sandbox's geometry (site, masses, curves, forms), or forward again with " +
            "'redo'. Up to 50 steps are kept, for as long as Revit stays open and the same project is open. Comments, " +
            "overlays, settings and imported context are not part of it. Returns how many steps were taken, how many are " +
            "left each way, and the metrics.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Integer("steps", "How many steps. Default 1.", false, 1)
            .Boolean("redo", "true = redo instead of undo.", false, false)
            .Build();

        public override object Execute(CommandContext context) => SandboxOps.Undo(Args(context));
    }

    public sealed class SandboxSettingsCommand : SandboxTool
    {
        public override string Name => "sandbox_settings";

        public override string Description =>
            "Reads or changes how the sandbox viewer draws the scene; call it with no arguments to read. 'style': 'use' " +
            "colours masses by use, 'white' is a plain white model, 'realistic' is kept for compatibility and draws like " +
            "'use'. The sun direction sets the shading of the faces; this viewer does not cast shadows, so 'shadows' is " +
            "stored but has no effect. 'cutHeightM' hides everything above a height, to look inside.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("style", "'use', 'white' or 'realistic'.")
            .Number("sunAzimuthDeg", "Sun azimuth in degrees from north, clockwise (90 = east, 180 = south).")
            .Number("sunAltitudeDeg", "Sun altitude in degrees above the horizon.")
            .Boolean("shadows", "Stored only: this viewer does not cast shadows.")
            .Boolean("floorLines", "Draw a line at every floor.")
            .String("background", "Background colour '#rrggbb'.")
            .Number("cutHeightM", "Hide everything above this height (m); negative clears the cut.")
            .Build();

        public override object Execute(CommandContext context) => SandboxOps.Settings(Args(context));
    }

    public sealed class SandboxCommentsCommand : SandboxTool
    {
        public override string Name => "sandbox_comments";

        public override string Description =>
            "Comments pinned in the sandbox scene: numbered pins at a point or on a mass, each with replies and an open / " +
            "resolved status. 'read' lists them (open ones unless 'status' says otherwise), 'add' pins a new one (give " +
            "'position' or 'massId', which puts it on top of that mass), 'reply' answers one and can resolve it, 'resolve', " +
            "'reopen' and 'delete' act on one by 'id'. The viewer is for looking only, so every comment here was made " +
            "through this tool; write down what the user tells you as comments so the review stays with the scene.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("action", "'read' (default), 'add', 'reply', 'resolve', 'reopen' or 'delete'.", false, "read")
            .String("status", "read: 'open' (default), 'resolved' or 'all'.", false, "open")
            .String("id", "Comment id for reply / resolve / reopen / delete.")
            .String("text", "Text for add / reply.")
            .Array("position", "add: pin position [x,y,z] mm.", "number")
            .String("massId", "add: the mass the pin is on.")
            .Boolean("resolve", "reply: also mark it resolved.", false, false)
            .Build();

        public override object Execute(CommandContext context) => SandboxOps.Comments(Args(context));
    }

    public sealed class SandboxGetSceneCommand : SandboxTool
    {
        public override string Name => "sandbox_get_scene";
        public override bool ReadOnly => true;

        public override string Description =>
            "Returns the whole sandbox scene: site, masses, curves, forms, comments, overlays, imported context and " +
            "settings, with the metrics (GFA, NSA, footprint, height, FAR, coverage, the breakdown by use and by mass, " +
            "freeform volumes and the site checks) and whether a viewer is open. Lengths are mm; areas in the metrics are " +
            "m². Read it before changing a scene you did not build in this conversation.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .Boolean("includeComments", "Include comments. Default true.", false, true)
            .Build();

        public override object Execute(CommandContext context) => SandboxOps.GetScene(Args(context));
    }

    public sealed class SandboxCaptureCommand : SandboxTool
    {
        public override string Name => "sandbox_capture";
        public override bool ReadOnly => true;

        public override string Description =>
            "Returns a picture of the sandbox scene, drawn by the open viewer. Use it after every round of changes to see " +
            "what you built before telling the user about it. The viewer must be open (sandbox_open) and its browser tab " +
            "must not have been closed. 'view' picks the camera: 'current' is what the user is looking at, or 'aerial', " +
            "'top', 'front', 'side', 'street'; 'eye' and 'target' set it exactly. Open comments show as numbered pins. " +
            "'quality' is accepted for compatibility: there is one quality.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("view", "'current' (default), 'aerial', 'top', 'front', 'side', 'street'.", false, "current")
            .Integer("width", "Image width px (256-4096). Default 1280.", false, 1280)
            .Integer("height", "Image height px (256-4096). Default 800.", false, 800)
            .String("quality", "Accepted for compatibility; has no effect.")
            .Array("eye", "Optional camera position [x,y,z] mm.", "number")
            .Array("target", "Optional camera target [x,y,z] mm.", "number")
            .String("style", "Optional style just for this image: 'use', 'white', 'realistic'.")
            .Build();

        public override object Execute(CommandContext context)
        {
            // Plain words, not JSON, as in docs/reference.
            if (!SandboxServer.ViewerOpen)
                throw new McpException(McpErrorCodes.InvalidParams, "The sandbox viewer is not open. Call sandbox_open (it opens the browser), wait a few seconds, then capture.");

            var args = Args(context);
            var view = (SandboxScene.Text(args, "view") ?? "current").Trim().ToLowerInvariant();
            if (Array.IndexOf(new[] { "current", "aerial", "top", "front", "side", "street" }, view) < 0)
                throw SandboxOps.Fail("'view' must be 'current', 'aerial', 'top', 'front', 'side' or 'street'.");

            var request = new JsonObject
            {
                ["view"] = view,
                ["width"] = Math.Max(256, Math.Min(4096, SandboxScene.Int(args, "width", 1280))),
                ["height"] = Math.Max(256, Math.Min(4096, SandboxScene.Int(args, "height", 800)))
            };
            foreach (var key in new[] { "eye", "target" })
            {
                var point = SandboxScene.Points(new JsonArray(args[key] == null ? null : JsonNode.Parse(args[key].ToJsonString())), 3);
                if (args[key] != null && point == null) throw SandboxOps.Fail($"'{key}' must be [x,y,z] in mm.");
                if (point != null) request[key] = new JsonArray(point[0][0], point[0][1], point[0][2]);
            }
            var style = (SandboxScene.Text(args, "style") ?? "").Trim().ToLowerInvariant();
            if (style == "use" || style == "white" || style == "realistic") request["style"] = style;
            else if (style.Length > 0) throw SandboxOps.Fail("'style' must be 'use', 'white' or 'realistic'.");

            // Revit waits here while the page in the browser draws and sends the picture back.
            var bytes = SandboxServer.Capture(request, TimeSpan.FromSeconds(12), out var problem);
            if (bytes == null) throw new McpException(McpErrorCodes.InvalidParams, problem);

            var file = Path.Combine(SandboxServer.CaptureFolder, $"{SandboxScene.SafeName(SandboxScene.Text(SandboxScene.Scene, "name"))}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            File.WriteAllBytes(file, bytes);
            return new Dictionary<string, object>
            {
                ["status"] = "success", ["view"] = view, ["width"] = request["width"].GetValue<int>(), ["height"] = request["height"].GetValue<int>(),
                ["files"] = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object> { ["path"] = file, ["bytes"] = bytes.Length, ["mimeType"] = "image/png", ["base64"] = Convert.ToBase64String(bytes) }
                }
            };
        }
    }
}
