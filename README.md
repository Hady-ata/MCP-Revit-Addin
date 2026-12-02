# MCP for Revit

A Revit add-in that lets an LLM model in Revit. It is a **Model Context Protocol (MCP) server**: Claude Desktop,
Claude Code, the built-in chat and scripts call its 49 Revit tools over a local endpoint. Every request is queued and run on Revit's main thread through `ExternalEvent`. Every model
change is wrapped in a named `Transaction`, so it can be undone with **Ctrl+Z**.

One code base builds for **Revit 2022–2024 (.NET Framework 4.8)** and **Revit 2025–2026 (.NET 8)**.

---

## Using an LLM with Revit

Open **MCP → Console** and pick the model in the **LLM** box. **Claude** works in this release.
**DeepSeek** and **ChatGPT** are listed but disabled until a later sprint.

With **Claude** selected, choose how to connect:

| Option | How it works | You need |
|---|---|---|
| **Claude Desktop / Claude Code (MCP)** (default) | You chat in the Claude app, which calls the Revit tools over MCP. | Claude Desktop or Claude Code. No API key in Revit. |
| **Type in Revit (API key)** | You chat in the **Assistant** tab, and the add-in runs Claude with the same tools. | An Anthropic API key, entered in the Assistant tab. |

Every tool call runs on Revit's main thread in its own transaction, so every change Claude makes can be undone
with Ctrl+Z. Keep Revit open with the endpoint running (**Start**).

### Claude Desktop

1. In the Assistant tab, click **Add to Claude Desktop**. This adds a `revit` server to
   `%AppData%\Claude\claude_desktop_config.json` and keeps a `.bak` copy of the old file. Microsoft Store installs
   of Claude are detected too.
2. Quit Claude Desktop completely, including from the system tray, then start it again.
3. Ask Claude to model something. The Revit tools appear in the chat's tools menu.

If Claude shows the tools but calling them fails, click **Test connection** in the Assistant tab. It runs exactly
what Claude Desktop runs and shows which step fails:

1. Claude Desktop config.
2. Connect to endpoint.
3. List Revit tools.
4. Run a tool in Revit.

Logs: `%APPDATA%\Claude\logs\mcp-server-revit.log` (Claude Desktop), `%AppData%\MCP\logs\companion-<date>.log`
and `%AppData%\MCP\logs\mcp-<date>.log` (add-in).

While Revit is in the background, it only runs queued work after its window receives a message. The add-in posts a
`WM_NULL` message to Revit's main window after each request so calls from Claude run straight away
(`Core/RevitWakeUp.cs`). A request still waits while Revit shows a modal dialog or is in an edit mode, such as a
sketch or an in-place family. It fails after `requestTimeoutSeconds` (default 50 s, below Claude Desktop's own
time limit).

Claude Desktop starts local MCP servers as processes, so the entry runs `Companion\MCP.Companion.exe bridge`. That
program passes each MCP message between Claude Desktop and the endpoint. To set it up by hand, use **Copy config JSON**:

```json
{ "mcpServers": { "revit": { "command": "<add-in folder>\\Companion\\MCP.Companion.exe",
                             "args": ["bridge", "--url", "http://localhost:48884/mcp/"] } } }
```

### Claude Code

Claude Code connects to the endpoint directly over HTTP:

```bash
claude mcp add --transport http revit http://localhost:48884/mcp/
```

Run `/mcp` in Claude Code to check that `revit` is connected.

### Type in Revit (API key)

Paste an Anthropic API key and click **Save key**. The key is encrypted with Windows DPAPI for the current Windows user
and stored in `%AppData%\MCP\settings.json`. If no key is saved, the add-in uses the `ANTHROPIC_API_KEY` environment
variable.

The chat runs in a separate process, `Companion\MCP.Companion.exe chat`, which uses the official Anthropic C# SDK.
It can't run inside Revit: the SDK needs System.Text.Json 10, and Revit 2025/2026 have already loaded version 8.
Defaults:

* Model `claude-opus-5-5`, set by `claudeModel` in the settings file.
* Effort `medium`.
* Server-side refusal fallback turned on.
* At most 25 tool rounds per message.

The add-in passes the key to the companion through an environment variable, never on the command line, and never
writes it to a log. The companion calls Revit through the same MCP endpoint, and exits when Revit or the console
window closes.

### Adding DeepSeek / ChatGPT later

`Llm/LlmProviders.cs` lists the providers. To add one:

1. Implement `Llm/IChatAssistant` for it.
2. Set `IsAvailable = true` in `Llm/LlmProviders.cs`.
3. Create the new assistant in the factory in `Ribbon/Commands/RibbonCommands.cs`.

Any MCP-capable client can already use the endpoint, because it is not tied to Claude.

---

## Architecture

```
 MCP client / script                        Revit process
 ───────────────────                        ─────────────────────────────────────────────────────────────
 POST http://localhost:48884/mcp/  ──▶  Transport/LocalHttpRequestSource      (thread-pool threads)
                                              │  McpRequest + TaskCompletionSource
                                              ▼
                                        Core/RequestQueue ── ExternalEvent.Raise()
                                              │
                         Revit idle ──▶ Core/McpExternalEventHandler.Execute   (Revit MAIN thread)
                                              │
                                              ▼
                                        Core/CommandDispatcher
                                              │  TransactionMode: None | Auto (one Transaction) | Manual
                                              ▼
                                        Commands/*  (ICommandHandler, stateless, auto-discovered)
                                              │
 JSON-RPC response  ◀──────────────────  McpResponse (result | error, warnings, duration)

 Console window (WPF, MVVM) ──▶ Services/* interfaces ──▶ the same RequestQueue
```

| Folder | Responsibility |
|---|---|
| `App.cs`, `McpHost.cs` | `IExternalApplication` entry point and composition root (wires every service). |
| `Core/` | Request and response model, queue, `IExternalEventHandler`, dispatcher, `TransactionRunner` (commit or rollback, warnings collected without dialogs), registry, settings, logger. |
| `Transport/` | `IRequestSource` abstraction plus the localhost HTTP JSON-RPC implementation. Never touches the Revit API. |
| `Commands/` | Command handlers grouped as Query, Parameters, Create, Modify, Views, Batch and Export. |
| `Utilities/` | Shared JSON→geometry parsing, units, element/type/level resolution, parameter read/write, element serialisation, filtering. |
| `Compat/` | All Revit-version `#if` differences (`ElementId.Value` vs `IntegerValue`, etc.) and JSON options. |
| `Mvvm/`, `Services/`, `ViewModels/`, `Views/`, `Resources/` | MVVM console UI. ViewModels depend only on service interfaces (no Revit API). All UI resources are in `Resources/ATAResourceDictionary.xaml`. |
| `Ribbon/` | "MCP" ribbon tab: **Console** and **Start / Stop**. |

### Threading and transaction rules

* Only `McpExternalEventHandler.Execute` calls into the Revit API. Transports and the UI only enqueue work.
* `ModelCommandBase` handlers run inside **one** named transaction (`MCP: create_wall`). Failures roll it back.
* Revit warnings are deleted and returned in `meta.warnings`. Revit errors roll the transaction back.
* `Manual` handlers (stairs edit scope, batch `TransactionGroup`, changing the active view) own their transactions.
* `batch` assimilates all steps into a single undo entry.

## Building

Requires the .NET 8 SDK. Revit API reference assemblies come from NuGet (`Nice3point.Revit.Api.*`), so a
Revit installation is not needed to compile.

```bash
dotnet build MCP.sln -c Release.R24 -p:Platform=x64
```

| Configuration | Revit | Target framework | Output |
|---|---|---|---|
| `Debug.R22` / `Release.R22` | 2022 | net48 | `src/MCP/bin/Release.R22/MCP.dll` |
| `Debug.R23` / `Release.R23` | 2023 | net48 | `src/MCP/bin/Release.R23/MCP.dll` |
| `Debug.R24` / `Release.R24` | 2024 | net48 | `src/MCP/bin/Release.R24/MCP.dll` |
| `Debug.R25` / `Release.R25` | 2025 | net8.0-windows | `src/MCP/bin/Release.R25/MCP.dll` |
| `Debug.R26` / `Release.R26` | 2026 | net8.0-windows | `src/MCP/bin/Release.R26/MCP.dll` |

Compilation symbols: `REVIT2022` … `REVIT2026`, `REVIT2023_OR_GREATER`, `REVIT2024_OR_GREATER`,
`REVIT2025_OR_GREATER`, `REVIT2026_OR_GREATER`, and `NETFRAMEWORK` or `NET8_0_OR_GREATER` from the SDK.

To support a new Revit year, add `Debug.R27;Release.R27` and one `RevitVersion` property group in `MCP.csproj`.
Then adjust `Compat/RevitCompat.cs` if the API changed.

### Deployment

Revit only loads add-ins listed in a `.addin` manifest in `%AppData%\Autodesk\Revit\Addins\<year>\`.
Every **Debug** build on Windows writes `MCP.addin` there, pointing at the DLL just built
(`src\MCP\bin\Debug.R2x\MCP.dll`), so restarting Revit (or pressing F5) loads the debuggable build.
Release builds leave that folder alone. Otherwise a later Release build would replace the registration, and Revit
would load optimised code while you debug. Every build also writes a copy of the manifest next to the DLL.

* Register a Release build: `dotnet build -c Release.R25 -p:RegisterAddin=true`
* Skip registration: `-p:RegisterAddin=false`

To deploy elsewhere, copy the whole output folder for the matching year, including the `Companion` sub-folder (the
Claude Desktop bridge and chat program). Then put the generated `MCP.addin` in that year's `Addins` folder and edit
its `<Assembly>` path.

## Settings

`%AppData%\MCP\settings.json` is created on first run:

```json
{
  "port": 48884,
  "autoStart": true,
  "requestTimeoutSeconds": 50,
  "defaultUnits": "mm",
  "authToken": null,
  "maxQueueLength": 500,
  "maxRequestsPerCycle": 25,
  "selectedLlm": "claude",
  "claudeMode": "mcp",
  "claudeModel": "claude-opus-5-5",
  "claudeApiKeyProtected": null
}
```

If `authToken` is set, clients must send it in the `X-MCP-Token` header. Logs are written to `%AppData%\MCP\logs`.

## Protocol

The endpoint handles two kinds of request at the same URL:

* **MCP (Streamable HTTP with JSON responses):** `initialize`, `notifications/*` (answered with HTTP 202), `ping`, `tools/list` and `tools/call`.
  * Protocol versions `2025-06-18`, `2025-03-26` and `2024-11-05` are supported.
  * `initialize` returns an `Mcp-Session-Id`.
  * Requests from browsers with a non-local `Origin` are rejected.
  * When `export_view_image` returns base64, the images come back as MCP `image` blocks.
* **Direct commands** (shown below) for scripts and tests.

```bash
curl -s -X POST http://localhost:48884/mcp/ -H "Content-Type: application/json" -d '{"jsonrpc":"2.0","id":1,"method":"get_elements","params":{"category":"OST_Walls","limit":5}}'
```

```json
{"jsonrpc":"2.0","id":1,"result":{"total":12,"offset":0,"count":5,"units":"mm","elements":[...]},"meta":{"durationMs":14.2}}
```

* `GET /mcp/health` returns the endpoint status.
* Errors use JSON-RPC codes. Add-in specific codes: `-32001` no document, `-32002` not found, `-32003` transaction failed, `-32004` Revit API error, `-32005` timeout.
* Every request can pass `"units": "mm" | "cm" | "m" | "ft" | "in"`. Lengths and points in params and results use that unit. Angles are always in degrees.
* Points can be written as `[x,y,z]`, `[x,y]` or `{"x":..,"y":..,"z":..}`. Profiles can be a list of points, a list of curves, or `{"type":"rectangle"|"circle",...}`.
* `list_commands` returns every command with its description and example params. An MCP server can use it to generate its tool list.

## Commands (50)

| Group | Commands |
|---|---|
| Query | `get_elements`, `get_element_info`, `get_types`, `get_levels`, `get_views`, `get_document_info`, `get_selection`, `set_selection`, `list_commands` |
| Parameters | `set_parameter` (single, bulk or mixed updates, instance or type, all-or-nothing) |
| Create | `create_wall`, `create_floor`, `create_ceiling`, `create_roof`, `create_opening`, `create_family_instance`, `create_column`, `create_beam`, `create_foundation`, `create_level`, `create_grid`, `create_room`, `create_stairs`, `create_railing`, `create_model_line`, `create_detail_line`, `create_reference_plane`, `create_direct_shape` |
| Annotate | `create_text_note`, `create_dimension`, `create_tag` |
| Modify | `move_elements`, `copy_elements`, `rotate_elements`, `mirror_elements`, `array_elements`, `delete_elements`, `change_type`, `join_geometry`, `duplicate_type`, `pin_elements`, `group_elements` |
| Views | `create_view` (plan, ceiling, structural, section, elevation, 3D, drafting), `create_sheet`, `set_active_view`, `isolate_hide`, `override_graphics` |
| Batch | `batch`: several commands as one undo step, with `$stepId` references to earlier results |
| Export | `export_data` (JSON or CSV, or a schedule), `export_view_image` (PNG, JPG, BMP or TIFF, optional base64) |

### Examples

```jsonc
// Walls around a room, a door in the first wall and a floor, as one undo step
{"method":"batch","params":{"steps":[
  {"id":"walls","command":"create_wall","params":{"points":[[0,0],[5000,0],[5000,4000],[0,4000]],"closed":true,"height":3000}},
  {"id":"door","command":"create_family_instance","params":{"category":"OST_Doors","hostId":"$walls.elementIds[0]","point":[2500,0,0]}},
  {"command":"create_floor","params":{"profile":[[0,0],[5000,0],[5000,4000],[0,4000]]}}
]}}

// Set parameters
{"method":"set_parameter","params":{"elementIds":[123,456],"parameter":"Comments","value":"Reviewed"}}

// Export doors to CSV
{"method":"export_data","params":{"category":"OST_Doors","format":"csv","parameters":["Mark","Width","Height"]}}

// Capture the active view as PNG and return it inline
{"method":"export_view_image","params":{"pixelSize":1600,"returnBase64":true}}
```

## Adding a command

```csharp
public sealed class CountRoomsCommand : QueryCommandBase          // or ModelCommandBase to modify the model
{
    public override string Name => "count_rooms";
    public override string Description => "Counts placed rooms.";
    public override object Execute(CommandContext ctx) =>
        new { count = new FilteredElementCollector(ctx.Document).OfCategory(BuiltInCategory.OST_Rooms).GetElementCount() };
}
```

No registration is needed. `CommandRegistry` finds every `ICommandHandler` at startup.

## UI and theme

The console (**MCP → Console**) is a borderless, modeless WPF window built with MVVM. Its layout follows the
other ATA tool windows:

* A dark header with the ATA logo, a centred title and minimise/close buttons. Drag the header to move the window.
* A dark info band with the endpoint status, the **Copy**, **Start** and **Stop** buttons, the **LLM** combo box and,
  for Claude, the connection radio buttons.
* A white content card with four tabs:
  * **Assistant**: Claude Desktop / Claude Code setup, or the in-Revit chat with Claude.
  * **Activity**: a live request log.
  * **Commands**: the command catalog with example params.
  * **Run**: execute any command through the same queue that remote clients use.
* A light footer with the actions (**Execute**, **Clear Log**, **Close**) and the queue status.
* A busy overlay while a request waits for Revit.

All UI resources are in one file, `src/MCP/Resources/ATAResourceDictionary.xaml`: palette, logo image,
converters and every control style. Windows only merge that dictionary. Images used by the UI must be listed
as `<Resource>` items in `MCP.csproj`.

| Key | Colour | Use |
|---|---|---|
| `DarkBrush` / `primaryDark` | `#2B3744` | header, info band, primary buttons, grid headers |
| `LightBrush` / `accentBlue` | `#C5CFD6` | footer, text on dark, unselected tabs |
| `GrayBrush` / `secondaryDark` | `#A7A9AB` | borders, secondary buttons, selection, muted text |
| `LightGrayBrush` / `lightGray` | `#D1D3D4` | window background |

## Notes and limits

* Requests are processed only while Revit is idle. An open modal dialog or edit mode delays them until the timeout.
* The HTTP endpoint binds to `localhost` only. Set `authToken` when other users share the machine.
* `create_stairs` uses `StairsEditScope`. It creates straight runs only.
* Compilation has been verified for all five configurations. Runtime behaviour has to be validated inside Revit.
