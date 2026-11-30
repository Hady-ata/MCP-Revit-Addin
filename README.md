# MCP for Revit

A Revit add-in that exposes the Revit API to external clients (an MCP server, scripts, AI agents) through a
JSON-RPC endpoint. Every request is queued and run on Revit's main thread through `ExternalEvent`. Every model
change is wrapped in a named `Transaction`, so it can be undone with **Ctrl+Z**.

One code base builds for **Revit 2022–2024 (.NET Framework 4.8)** and **Revit 2025–2026 (.NET 8)**.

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

Copy the whole output folder for the matching year (it includes `System.Text.Json` and its dependencies for
net48) and register `MCP.App` with a standard application `.addin` manifest. The manifest is not part of this
repository.

## Debugging (Visual Studio)

Visual Studio chooses the debugger from the target framework of the **active configuration**:

| Configuration | Runtime | Debugger | Revit started by F5 |
|---|---|---|---|
| `Debug.R22` – `Debug.R24` | .NET Framework 4.8 | Managed (.NET Framework) | Revit 2022 – 2024 |
| `Debug.R25` – `Debug.R26` | .NET 8 (CoreCLR) | Managed (CoreCLR) | Revit 2025 – 2026 |

`Properties/launchSettings.json` has a single profile, **Revit**. Its executable is `$(RevitExecutable)`, which
`MCP.csproj` builds from the same configuration. The Revit year that starts and the debugger that attaches
therefore always come from the configuration dropdown.

If Revit is installed somewhere else, set `RevitInstallDir` in a `Directory.Build.props` or a
`MCP.csproj.user` file, for example `D:\Autodesk\Revit 2025`.

> *"The debugger was configured to use the Desktop CLR (.NET Framework) Managed debugger, but the target process
> loaded the CoreCLR (.NET Core) runtime"*

This error means Revit 2025 or 2026 was started while a net48 configuration was active. To fix it:

1. Close Visual Studio. Delete `src\MCP\MCP.csproj.user` and the `.vs` folder, because they can keep an old
   launch profile. Reopen `MCP.sln`.
2. In the configuration dropdown, select `Debug.R25` (or `Debug.R26`). It must not be `Debug.R22`–`R24`.
3. The profile beside the Start button should show **Revit**.
4. The `.addin` manifest for that Revit year must point to the same build, for example
   `src\MCP\bin\Debug.R25\MCP.dll`.
5. To attach to a running Revit instead, use **Debug › Attach to Process › Revit.exe** with code type
   **Managed (.NET Core, .NET 5+)** for 2025+, or **Managed (.NET Framework 4.x)** for 2022–2024.

### If F5 still reports the CoreCLR / Desktop CLR error: attach at startup

This method does not rely on Visual Studio choosing the debugger in advance:

1. Select the `Debug.R2X` configuration for your Revit year and the launch profile **Revit (attach at startup)**.
2. Press **Ctrl+F5** (Start Without Debugging). Revit starts with `MCP_ATTACH_DEBUGGER=1`.
3. While Revit loads the add-in, `App.OnStartup` calls `Debugger.Launch()`. In the *Choose Just-In-Time Debugger*
   dialog, pick the Visual Studio instance that has `MCP.sln` open.
4. Visual Studio detects the runtime Revit loaded (CoreCLR for 2025+) and attaches with the correct engine.
   Breakpoints, including those in `OnStartup`, are then hit.

You can also set `MCP_ATTACH_DEBUGGER=1` as a user environment variable and start Revit from the Start menu.
The hook exists only in Debug builds.

## Settings

`%AppData%\MCP\settings.json` is created on first run:

```json
{
  "port": 48884,
  "autoStart": true,
  "requestTimeoutSeconds": 120,
  "defaultUnits": "mm",
  "authToken": null,
  "maxQueueLength": 500,
  "maxRequestsPerCycle": 25
}
```

If `authToken` is set, clients must send it in the `X-MCP-Token` header. Logs are written to `%AppData%\MCP\logs`.

## Protocol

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
* A dark info band with the endpoint status and the **Copy**, **Start** and **Stop** buttons.
* A white content card with three tabs:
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
