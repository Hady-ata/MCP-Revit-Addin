# MCP for Revit

A Revit add-in that lets an AI assistant work in the open Revit model. It is a **Model Context
Protocol (MCP) server** inside Revit: Claude Desktop, Claude Code, the built-in chat and scripts call
its tools over a local endpoint.

The tools carry the same names, arguments and working conventions as AI Samurai
(`mcp-server-revit`), so prompts and habits built on that server work here. The code is its own,
written from what AI Samurai's tools were seen to accept and return; none of its source is used.
`docs/reference/README.md` records what was observed and how far each tool has been checked.

One code base builds for **Revit 2022–2024 (.NET Framework 4.8)** and **Revit 2025–2026 (.NET 8)**.

> **Status.** All 108 tools are written and all configurations build with no warnings. Most of them
> have **not yet been run inside Revit**. Parts that have no Revit API in them (the sandbox scene and
> viewer, the shared library store, workflow validation, schemas) were run outside Revit. Treat the
> add-in as untested on real models until the checks listed under *Verification* are done.

---

## What it does

| Area | What the assistant can do |
|---|---|
| Read the model | Levels, grids, rooms, views, sheets, families and types, warnings, worksets, schedules, parameters and their values, element curves and structural data. |
| Create and edit | Walls, floors (also from rooms, and ramped), detail lines, worksets, view filters, point and line based families; set parameters; select and colour elements. |
| Views and sheets | Create views and sheets in batches, place views on sheets, capture a view as a picture, dimension elements. |
| Check | Missing tags, interferences. |
| Export | PDF, DWG, DWFx, IFC, NWC; read the text of a PDF. |
| Run code | C# written by the assistant, shown to the user and approved in Revit before it runs. |
| Command library | Save code as a named command with inputs, list, run, version history, a 30-day bin. The 48 older commands of this add-in are its built-ins. |
| Shared library | Publish, search, install, rate and update commands and workflows across the office, through a shared folder. |
| Workflows | Node graphs of tools and commands, with If, For Each and sub-workflows. |
| Recordings | Record what the user does in Revit as steps, so the assistant can continue the pattern. |
| Sketch and comments | Read what the user drew with detail lines, text and dimensions as exact geometry; numbered review comments on views, with CSV and BCF exchange. |
| Concept Sandbox | Early massing outside the model, with areas, FAR and site checks, seen in a browser viewer, then sent to Revit as masses. |
| Revit's own UI | Read ribbon, dialogs and windows, press a button, post a Revit command. |

The full tool list is at the end of this file.

## How to use it

### 1. Start it in Revit

Open a model. On the **BIM Tools** tab, panel **AI**:

- **MCP Start / Stop** starts or stops the endpoint. It starts by itself when `autoStart` is on.
- **MCP Console** opens the console window: connection status, the LLM choice, the **Preview AI
  changes** checkbox, and four tabs (**Assistant**, **Activity**, **Commands**, **Run**).

### 2. Connect an assistant

| Option | How it works | You need |
|---|---|---|
| **Claude Desktop** | You chat in Claude Desktop, which calls the Revit tools. | Claude Desktop. No API key in Revit. |
| **Claude Code** | The same, from Claude Code. | Claude Code. |
| **Type in Revit** | You chat in the console's **Assistant** tab; the add-in runs Claude with the same tools. | An Anthropic API key. |

**Claude Desktop and Claude Code** need no setup. Each time Revit starts, the add-in checks both
apps and registers its bridge (`Companion\MCP.Companion.exe bridge`) where it is missing or out of
date. The Assistant tab shows the result, one line per app.

- **Claude Desktop:** a `revit` server in `claude_desktop_config.json` (the old file is kept as
  `.bak`). The first time, quit Claude Desktop completely, including from the system tray, and start
  it again.
- **Claude Code:** a user-level `revit` server, added with Claude Code's own `claude mcp add`. If
  `revit` already belongs to another product there, the add-in leaves it alone and registers as
  `revit-mcp-addin`. New Claude Code sessions pick it up.

The bridge finds the running Revit sessions by itself, so the entries stay valid when a session ends
up on another port. An entry made by the add-in for another Revit year is kept as long as its bridge
is not older. Set `registerWithClaude` to `false` in the settings to manage the entries yourself.

**Type in Revit.** Paste an Anthropic API key and click **Save key**. The key is encrypted with
Windows DPAPI for the current Windows user and stored in `%AppData%\MCP\settings.json`; without one
the add-in uses the `ANTHROPIC_API_KEY` environment variable. The chat runs in
`Companion\MCP.Companion.exe chat` (model `claude-opus-5-5`, set by `claudeModel`). The key is passed
to it through an environment variable, never on a command line or into a log. DeepSeek and ChatGPT are
listed in the LLM box but disabled.

### 3. Ask

The assistant reads the working rules when it connects: look before changing, try the command
library and the shared library before writing code, build a workflow for jobs of several steps, and
do early design in the sandbox before the model.

### What the user is asked in Revit

- **Code.** Before `execute_code` or `run_revit_command` runs C#, Revit shows the code and waits for
  the user. "Do not ask again" lasts for that Revit session. Code that names a forbidden API
  (`File.Delete`, `Process.Start`, `Registry.`, `Environment.Exit` and the like) is refused before it
  is compiled.
- **Preview AI changes.** A checkbox in the console that only the user switches, off by default.
  While on, every model change is shown coloured in the active view (added green, modified yellow;
  deleted elements are counted) and Revit asks **Commit** or **Roll back**. The prompt is modal, so
  the view cannot be panned while it is open.

Nothing else asks: with the preview off, a create or set tool changes the model as soon as it is
called. The assistant is told to say what it will change first.

### How calls behave

- **Compact tool list.** A client is given 16 tools, not 108: the everyday ones (levels, views,
  types, elements in view, parameters, select, capture, the command library, `execute_code`, the
  connection tools) and two helpers. `list_revit_tools` names and describes the others;
  `call_revit_tool` runs any of them by name with the same arguments and the same result. This
  takes about 4,000 tokens of every conversation, where the full list takes about 26,000. Set
  `compactToolList` to `false` in the settings to list every tool, then restart the assistant.
- **Units.** Lengths in mm, areas in m², volumes in m³, angles in degrees, in and out. The
  structural getters and `get_element_references_in_view` answer in metres, as their descriptions say.
- **Paging.** List tools take `limit` and `offset`; the answer has `total`, `returned`, and
  `nextOffset` while more remain. `limit: 0` returns everything.
- **Busy.** A call waits `busyWaitSeconds` (8) for Revit. If a dialog, an edit mode or another
  command is in the way, it answers that Revit is busy and nothing changed.
- **Long calls.** A call that Revit has started but not finished after `jobWaitSeconds` (30) answers
  `{"status":"running","jobId":"..."}`. Read the outcome with `get_job_result`; never send the call again.
- **Several Revit sessions.** The first session listens on `port` (48884); the next takes the next
  free port. Through the Claude Desktop bridge, `list_revit_instances` and `select_revit_instance`
  choose the session. A client connected straight to one session's URL stays on that session.

### The shared library

`search_online_library`, `get_online_library_item`, `install_online_library_item`,
`publish_to_online_library`, `rate_online_library_item` and `check_online_library_updates` work on
**the office's own library, which is a folder**. There is no outside service, account or review step.

- Set the folder with `sharedLibraryPath` in `%AppData%\MCP\settings.json`, or with the
  `MCP_SHARED_LIBRARY` environment variable (which wins). Give everybody the same network folder to
  share one library. With neither set it is `%ProgramData%\MCP\SharedLibrary` on the one computer.
- A configured folder must already exist. The add-in does not create it, so a mistyped path cannot
  start a second, empty library on a network drive.
- Published items appear at once, under the author's Windows user name. Ratings are one per person.
  Runs of installed items are counted, so a hit shows how often it worked for colleagues.
- An installed item is a colleague's code and runs with the user's rights in their model. The
  assistant is told to read it first, and the code approval prompt still applies.

### The Concept Sandbox

`sandbox_open` gives the address of a viewer served by the add-in on this computer
(`http://localhost:<port>/sandbox/`) and opens it in the browser. The viewer follows every change the
assistant makes and shows the areas and site checks. **It is for looking only**: left mouse orbits,
right mouse or Shift pans, the wheel zooms. Nothing is drawn or edited there. Scenes are saved per
project name in `%AppData%\MCP\Sandbox`.

## Undo behaviour

- **One call, one Undo step.** Every tool that changes the model does it in one named transaction
  (`MCP: create_walls`). If it fails, the transaction is rolled back and nothing is kept.
- **Code.** `execute_code` and `run_revit_command` run in one transaction, rolled back if the code
  throws. A command saved with `noTransaction` (exports, printing, opening or saving documents)
  manages its own transactions and may leave several steps, or none.
- **Workflows.** A run is one Undo step, unless one of its steps must own its transactions; then the
  steps appear separately.
- **Preview AI changes.** Commit leaves one Undo step. Roll back leaves nothing.
- **Sandbox.** Nothing in the sandbox touches the model until `sandbox_send_to_revit`, which is one
  Undo step. The sandbox has its own undo (`sandbox_undo`, 50 steps of geometry, for the Revit session).
- **Not in Revit's Undo**, because they are files or settings outside the model:
  exported files; saved commands, workflows, apps and recordings (a deleted command stays 30 days in
  a bin, `restore_revit_command`); shared library items and ratings; comments until
  `publish_comments` writes them into the model; the selection; what `revit_ui_action` and
  `post_revit_command` press in Revit's own interface.
- Revit warnings raised by a change are dismissed and returned with the answer. Revit errors roll the
  change back.

## Limits

**Not yet run in Revit.** See *Status* above and *Verification* below.

**AI Samurai features this add-in does not have.** The tools exist, but AI Samurai's own windows were
left out on purpose:

| AI Samurai | Here |
|---|---|
| Sketch layer and palette in Revit | None. `read_sketch` reads the user's own detail lines, texts and dimensions: the selection, a line style named `AI Sketch` or `MCP Sketch`, or everything in the view. |
| Comment pins drawn in Revit | Comments are not drawn in Revit. They show in the picture `read_comments` returns and in the CSV / BCF exports. BCF has no snapshots. |
| Recorder panel and ribbon button | A recording starts and stops only through `start_recording` and `stop_recording`. |
| Workflow window, command input forms, app ribbon tabs | None. Workflows, a command's form layout and apps are stored and listed; nothing is drawn. `save_revit_app` answers `ribbonRefreshed: false`. |
| Sandbox viewer with drawing tools, shadows, render quality | View-only viewer, shaded faces without shadows, one quality. A PDF overlay shows its frame and name only (no PDF renderer); an image overlay is drawn. Imports stop at 300,000 triangles by default. |
| Online library: cloud service, reviewed items | A shared folder; items appear unreviewed. Search does not include the user's local items. |
| The `auto_detect_drawing_naming` prompt | Not provided; the prompt list is empty. |
| Revit 2027 | Not built. 2022 to 2026 only. |

**Other limits.**

- Requests run only when Revit is idle. An open dialog or edit mode gives the busy answer.
- The endpoint binds to `localhost` only. Set `authToken` when other people use the same computer;
  clients then send it in the `X-MCP-Token` header. The sandbox viewer address works without the
  token, because a browser cannot send it; it serves the sandbox scene and nothing of the model.
- While `sandbox_capture` waits for the browser, Revit is blocked for up to 12 seconds.
- Code is compiled by `MCP.Companion.exe`, so `execute_code` and saving or installing commands need
  the `Companion` folder beside the add-in.
- A void in the sandbox reduces floor area exactly only when it or the mass it cuts has a convex
  outline. A freeform void is drawn but not subtracted. A freeform's floor area is volume / floor height.
- The 48 older commands are no longer tools. They run as built-in library commands
  (`builtin.<group>.<name>`) through `run_revit_command`, and have not been run that way yet.

---

## Settings and data

`%AppData%\MCP\settings.json` is created on first run:

```json
{
  "port": 48884,
  "autoStart": true,
  "requestTimeoutSeconds": 120,
  "busyWaitSeconds": 8,
  "jobWaitSeconds": 30,
  "previewChanges": false,
  "defaultUnits": "mm",
  "authToken": null,
  "registerWithClaude": true,
  "compactToolList": true,
  "sharedLibraryPath": null,
  "maxQueueLength": 500,
  "maxRequestsPerCycle": 25,
  "selectedLlm": "claude",
  "claudeMode": "mcp",
  "claudeModel": "claude-opus-5-5",
  "claudeApiKeyProtected": null
}
```

`defaultUnits` applies only to the older commands run as built-ins; the tools always use mm.

| Where | What |
|---|---|
| `%AppData%\MCP\logs` | Logs |
| `%AppData%\MCP\instances` | One file per running Revit session |
| `%AppData%\MCP\Library\Commands`, `Workflows`, `Apps`, `Recordings` | The local library |
| `%AppData%\MCP\Comments` | Review comments not yet published into a model |
| `%AppData%\MCP\Sandbox` | Sandbox scenes |
| `%LocalAppData%\MCP\sandbox` | Imported context meshes and captured pictures |
| `%ProgramData%\MCP\SharedLibrary` | The shared library, unless another folder is set |

## Building

Requires the .NET 8 SDK. The Revit API comes from NuGet (`Nice3point.Revit.Api.*`), so Revit is not
needed to compile.

```bash
dotnet build Source/MCP.csproj -c Release.R25 -p:DeployToRevit=false
```

| Configuration | Revit | Target framework |
|---|---|---|
| `Debug.R22` / `Release.R22` | 2022 | net48 |
| `Debug.R23` / `Release.R23` | 2023 | net48 |
| `Debug.R24` / `Release.R24` | 2024 | net48 |
| `Debug.R25` / `Release.R25` | 2025 | net8.0-windows |
| `Debug.R26` / `Release.R26` | 2026 | net8.0-windows |

Without `-p:DeployToRevit=false` a build copies its output to
`%AppData%\Autodesk\Revit\Addins\<year>\MCP\` and `MCP.addin` beside it, so restarting Revit (or F5)
loads it. The copy fails while Revit has `MCP.dll` loaded: close Revit first. To install on another
computer, copy the `MCP` folder (with its `Companion` sub-folder) and `MCP.addin` into that year's
`Addins` folder. Claude is registered there the first time Revit starts with the add-in.

To support a new Revit year, add its configurations and one `RevitVersion` property group in
`Source/MCP.csproj`, then adjust `Core/Compat/RevitCompat.cs` if the API changed.

## Verification

- **Build:** every configuration, 0 warnings.
- **Tool list against the reference:** with Revit running,
  `python -I -X utf8 tools/surface_diff.py` compares names, arguments and required flags with
  `docs/reference/tools.json` (kept out of git).
- **In Revit, still to do:** run each model-changing tool on a scratch model and check one Undo step
  each; Preview Commit and Roll back; the busy answer with a dialog open; two sessions with instance
  selection; code approval and a forbidden-API refusal; a recording; `sandbox_import_from_revit` and
  `sandbox_send_to_revit`; the shared library tools against a real shared folder.
  `docs/reference/README.md` lists, per tool, what in particular needs confirming.

## How it is built

```
 MCP client / script                        Revit process
 ───────────────────                        ─────────────────────────────────────────────────────
 POST http://localhost:48884/mcp/  ──▶  Core/Server/LocalHttpRequestSource   (thread-pool threads)
 GET  http://localhost:48884/sandbox/         │  McpRequest + TaskCompletionSource
                                              ▼
                                        Core/RequestQueue ── ExternalEvent.Raise()
                                              │
                         Revit idle ──▶ Core/McpExternalEventHandler.Execute   (Revit MAIN thread)
                                              ▼
                                        Core/CommandDispatcher  (transaction, preview, jobs)
                                              ▼
                                        Core/Tools/*  (ICommandHandler, found at startup)
```

The repository layout: `MCP.addin` and this README at the root, everything
else under `Source/`.

| Folder (under `Source/`) | Responsibility |
|---|---|
| `App.cs`, `McpHost.cs`, `RibbonBuilder.cs` | Entry point, wiring, and the ribbon: tab **BIM Tools**, panel **AI**. |
| `Commands/` | The ribbon buttons' thin `IExternalCommand`s. |
| `Core/` | Requests, queue, `IExternalEventHandler`, dispatcher, `TransactionRunner`, `ChangePreview`, settings, logger. No WPF types. |
| `Core/Tools/` | The tool handlers by group. `Query`, `Create`, `Modify`, `Views`, `Batch`, `Export`, `Parameters` hold the older commands, now built-ins. |
| `Core/Server/` | The local HTTP endpoint, the MCP protocol, jobs, session files, Revit UI reading. Never touches the Revit API. |
| `Core/Scripting/` | Code checking and running, the command library, the shared library. |
| `Core/Workflows/`, `Core/Recording/`, `Core/Sketching/`, `Core/Sandbox/` | Workflow nodes and runner; the step recorder; sketch analysis, comment store and view pictures; the sandbox scene, form meshes, viewer page and its server side. |
| `Core/Utilities/`, `Core/Compat/` | Units, paging, geometry parsing, element lookup; every Revit-version difference and the JSON options. |
| `Services/`, `ViewModels/`, `Models/`, `UI/`, `Resources/` | The console window (MVVM on CommunityToolkit.Mvvm) and the services it uses. |
| `Companion/` | `MCP.Companion.exe`, a separate program: the Claude Desktop bridge, the in-Revit chat, and the C# compiler for `execute_code`. |

**Threading.** Only `McpExternalEventHandler.Execute` calls the Revit API. The HTTP side and the
console only queue work. The tools that read Revit's own windows answer off the main thread, so they
work while a dialog is open.

**Adding a tool.** Derive from `QueryCommandBase` (reads) or `ModelCommandBase` (one transaction),
give it a `Name`, a `Description` and an `InputSchema`, and it is found at startup:

```csharp
public sealed class CountRoomsCommand : QueryCommandBase
{
    public override string Name => "count_rooms";
    public override string Description => "Counts the placed rooms of the model.";
    public override object InputSchema { get; } = ToolSchema.Create().Build();
    public override object Execute(CommandContext context) => new Dictionary<string, object>
    {
        ["count"] = new FilteredElementCollector(context.Document).OfCategory(BuiltInCategory.OST_Rooms).GetElementCount()
    };
}
```

**Protocol.** MCP over Streamable HTTP with JSON answers (`initialize`, `ping`, `tools/list`,
`tools/call`; versions `2025-06-18`, `2025-03-26`, `2024-11-05`). A tool can also be called directly
as a JSON-RPC method, for scripts and tests:

```bash
curl -s -X POST http://localhost:48884/mcp/ -H "Content-Type: application/json" -d '{"jsonrpc":"2.0","id":1,"method":"get_all_levels","params":{}}'
```

`GET /mcp/health` returns the endpoint status. Requests from a browser page of another origin are
refused.

## Tools (108)

With the compact tool list on (the default) a client sees 16 of these and reaches the rest through
`list_revit_tools` and `call_revit_tool`; see "How calls behave". Every tool below can still be
called directly by name.

| Group | Tools |
|---|---|
| Connection | `list_revit_instances`, `select_revit_instance`, `get_job_result`, `test_echo_request` |
| Getters | `get_all_levels`, `get_all_grids`, `get_all_rooms`, `get_all_views`, `get_all_sheets`, `get_all_families`, `get_all_family_types`, `get_all_warnings`, `get_all_work_sets`, `get_view_sets`, `get_elements_in_active_view`, `get_rooms_for_elements`, `get_schedule_data`, `get_category_parameters`, `get_category_parameter_values`, `get_curve_location_by_element_ids`, `get_element_references_in_view`, `get_view_placements_on_sheet` |
| Structural (metres) | `get_column_data_by_element_ids`, `get_slab_points`, `get_wall_points` |
| Create | `create_walls`, `create_floor`, `create_floor_from_rooms`, `ramp_to_floor`, `create_detail_lines`, `create_worksets`, `create_view_filter`, `create_line_based_family`, `create_point_based_family` |
| Views and sheets | `create_views_batch`, `create_sheets_batch`, `place_views_on_sheets_batch`, `set_view_placements_on_sheets_batch`, `capture_view` |
| Annotate and check | `dimension_elements`, `place_dimensions_generic`, `check_missing_tags`, `check_interference`, `color_splash` |
| Edit | `select_elements`, `set_parameters_by_element_ids` |
| Export | `export_pdf`, `export_dwg`, `export_dwf_x`, `export_ifc`, `export_nwc`, `read_pdf` |
| Revit UI | `get_revit_ui`, `revit_ui_action`, `post_revit_command` |
| Code and command library | `execute_code`, `save_revit_command`, `list_saved_revit_commands`, `get_revit_command`, `get_revit_command_history`, `run_revit_command`, `delete_saved_revit_command`, `restore_revit_command` |
| Shared library | `search_online_library`, `get_online_library_item`, `install_online_library_item`, `publish_to_online_library`, `rate_online_library_item`, `check_online_library_updates` |
| Apps | `save_revit_app`, `list_revit_apps`, `delete_revit_app` |
| Workflows | `get_workflow_guide`, `list_workflow_nodes`, `save_revit_workflow`, `run_revit_workflow`, `list_revit_workflows`, `delete_revit_workflow` |
| Recordings | `start_recording`, `stop_recording`, `get_recording`, `list_recordings`, `delete_recording`, `draft_command_from_recording` |
| Sketch and comments | `read_sketch`, `add_comments`, `read_comments`, `reply_to_comment`, `update_comment`, `set_comment_status`, `publish_comments`, `flush_comments`, `export_comments`, `import_comments` |
| Concept Sandbox | `sandbox_open`, `sandbox_set_site`, `sandbox_add_masses`, `sandbox_update_masses`, `sandbox_add_freeform`, `sandbox_add_overlay`, `sandbox_delete`, `sandbox_undo`, `sandbox_settings`, `sandbox_comments`, `sandbox_get_scene`, `sandbox_capture`, `sandbox_import_from_revit`, `sandbox_send_to_revit` |
