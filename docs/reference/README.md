# AI Samurai reference capture

The add-in is being brought to the same tool surface as AI Samurai (`mcp-server-revit`, add-in
1.6.4.0, server `MCP_Server` 1.0.0.0, MCP protocol 2025-06-18). AI Samurai's source is not
available, so behaviour is matched by observation. This folder is the acceptance spec.

| File | What it is |
|---|---|
| `tools.json` | The server's `initialize` result (instructions, capabilities) and its full `tools/list`: 108 tools with descriptions, input schemas and annotations. Captured 2026-12-07. |
| `samples/<tool>.json` | Results of calling a tool on a test model: arguments used, `isError`, content. |
| `samples/_error_revit_not_reachable.json` | The error text when no Revit session has the connection started. |

`tools.json` and `samples/` hold another vendor's text and are kept out of git (see `.gitignore`).
They are a local working reference: tool descriptions in this add-in are written in our own words,
and the source of AI Samurai's built-in library commands is never copied.

To refresh: run the server executable over stdio, send `initialize` then `tools/list`, and write
the result here. Samples need Revit open with AI Samurai started and a test model active.

## Capture status

- [x] Tool list and server instructions
- [x] `get_workflow_guide`, `list_workflow_nodes`, `list_saved_revit_commands` (55 built-ins: ids, names,
      descriptions, parameters; no source), `list_revit_workflows` (14 built-in examples)
- [x] Read-only tools on a scratch project made from an office template (2 levels, 109 views, 15 sheets,
      139 families, no model geometry): 35 sample files
- [x] Error texts: Revit not reachable, Revit busy, unknown job id, per-element errors
      (`NO_LOCATION_CURVE`, `NOT_WALL`)
- [x] Element-based getters on geometry made for the capture (5 walls, 2 floors, 3 columns, 1 beam,
      2 rooms): `get_wall_points`, `get_slab_points`, `get_column_data_by_element_ids`,
      `get_curve_location_by_element_ids`, `get_element_references_in_view` (faces and instances),
      `check_interference`, `check_missing_tags`, `get_all_rooms`, `includeParameters` on levels and rooms
- [x] Model-changing tools, on the scratch project, approved by the user on 2026-12-07:
      `create_walls`, `create_floor`, `create_floor_from_rooms`, `create_point_based_family`,
      `create_line_based_family`, `create_detail_lines`, `create_view_filter`, `create_views_batch`,
      `create_sheets_batch`, `place_views_on_sheets_batch`, `set_view_placements_on_sheets_batch`,
      `dimension_elements`, `place_dimensions_generic`, `set_parameters_by_element_ids`,
      `select_elements`, `color_splash`, `capture_view`, `execute_code`, `run_revit_command` (one
      built-in report), the comment tools, `export_pdf` / `export_dwg` / `export_dwf_x` / `export_ifc`,
      `read_pdf`, `post_revit_command` (list only)
- [x] Error samples: unknown wall type, unknown level, duplicate sheet number, unknown title block,
      worksharing off (`create_worksets`), NWC exporter missing, forbidden API in `execute_code`
- [x] Library, workflow, ribbon app and sandbox tools, approved by the user on 2026-12-07 and run
      with test entries named `MCP-Reference-Test*` that were deleted afterwards:
      `save_revit_command` (new, update, compile error), `get_revit_command` (own command only),
      `get_revit_command_history`, `restore_revit_command` (version and recycle bin),
      `delete_saved_revit_command` (in use, then deleted), `run_revit_command` (saved, default inputs,
      unknown id), `save_revit_workflow` (valid and invalid), `run_revit_workflow`,
      `delete_revit_workflow`, `save_revit_app` (valid and unknown id), `list_revit_apps`,
      `delete_revit_app`, every `sandbox_*` tool except a successful `sandbox_capture`
- [x] `start_recording` / `stop_recording` and the error answers of `get_recording`,
      `draft_command_from_recording`, `delete_recording`
- [ ] Not recorded: `get_recording`, `draft_command_from_recording` and `delete_recording` on a
      recording with steps. A recording with no user steps is not saved, and the tools' own calls are
      never recorded, so this needs the user to do something in Revit while recording.
- [ ] Not recorded: `sandbox_capture` with the viewer open (needs the browser), `publish_comments`,
      `import_comments`, `revit_ui_action`, `post_revit_command` (post)
- [ ] Not recorded, nothing to run them on: `ramp_to_floor` with a real ramp, `read_sketch` with a
      sketch, `get_rooms_for_elements` with a hit (columns inside a room returned no room), a clash
      with pairs in `check_interference`

## Findings from the write capture

- `create_sheets_batch` does not skip a duplicate sheet number as its description says: the whole call
  fails and no sheet is created. An unknown title block answers `success: true` with an `error` text.
- `titleBlockName` and the `titleBlock` of `get_all_sheets` are the title block **type** name.
- Result keys differ per tool and are reproduced as they are: `walls_created` / `wall_element_ids`,
  `floorId` / `offset_mm`, `instances_created` / `element_ids`, `createdSheets`, `created` / `skipped`.
- Preview AI changes was on in the session. `execute_code` returned
  `"preview": {"previewed": true, "committed": true, "added": 2, "modified": 0, "deleted": 0}`; the
  create tools in the same session returned no `preview` key. The add-in uses the same `preview` object.
- `includeParameters` returns a map of parameter name to raw value: text, integers for yes/no, ids for
  element references, lengths in mm and areas in m2.
- A room's `name` is Revit's full room name (name and number, "MCP Test A 901"); empty `department`
  and `comments` are `null`.
- `ramp_to_floor` on an element that is not a ramp answers `success: true, floorsCreated: 0, skipped: 1`.
- The structural getters answer in metres with `elevationM` / `topElevationM`.
- Library, workflow and app tools answer `{"ok": true, ...}`; failures are
  `{"ok": false, "error": "<code>", "message": ...}` with codes `compile_failed` (plus `diagnostics`),
  `not_found`, `in_use` (plus `usedBy`), `invalid_workflow` (plus `problems`), `unknown_command`,
  `blocked` (forbidden API).
- Ids of saved commands, workflows and apps are 32 hex characters. Commands are stored in
  `%AppData%\AISamurai\Commands`, apps in `...\Apps`, recordings in `...\Recordings`.
- A saved command keeps earlier versions (`versions: [{version, savedUtc, name, codeLines}]`); a
  deleted one goes to a recycle bin for 30 days. Deleting a command that an app or workflow uses is
  refused until `force` is passed.
- `run_revit_workflow` answers per step: `node`, `title`, `ok`, `skipped`, `skipReason`,
  `continuedAfterError`, `error`, `ms`, `outputs`, plus `singleUndo`, `failedSteps` and `preview`.
- Sandbox ids are a letter and a running number: `m` mass, `k` curve, `f` form, `c` comment,
  `o` overlay, `x` context. Every geometry change answers the full `metrics` object.

Result envelopes seen so far are not uniform, and the add-in reproduces each tool's own:
`{"status":"success", ...}` (most getters), `{"success":true, ...}` (`get_elements_in_active_view`,
`get_view_placements_on_sheet`), `{"ok":true, ...}` (library, workflows, apps), or no flag at all
(`get_all_warnings`, `get_all_work_sets`, `get_view_sets`, `check_missing_tags`). Paged results add
`total`, `offset`, `returned`, and `nextOffset` only while more remain.

## Conventions observed

- **Units:** lengths mm, areas m2, volumes m3, angles degrees, in and out. The structural getters
  (`get_column_data_by_element_ids`, `get_slab_points`, `get_wall_points`) and the points of
  `get_element_references_in_view` are in metres. There is no per-call unit argument.
- **Ids:** 64-bit numbers. Runtime-compiled code avoids `ElementId.Value` / `IntegerValue` and
  `new ElementId(int)`; it uses `id.ToString()` and a `MakeId(long)` helper.
- **Names over ids on input:** type, level and view names are matched case-insensitively
  (`wallTypeName`, `levelName`).
- **Paging:** `limit` and `offset` arguments; the result carries `total`, `returned`, and
  `nextOffset` while more remain. `limit: 0` means all.
- **Busy:** when a dialog or edit mode is open the call says Revit is busy and nothing changed.
- **Long calls:** the call returns `status: 'running'` with a `jobId`; `get_job_result` polls it.
  The original request is never resent.
- **Sessions:** `list_revit_instances` (pid, version, port, active document and view, busy,
  add-in version) and `select_revit_instance`. Default port 8080.
- **Preview AI changes:** a user-only switch. Each model change is shown coloured (added green,
  modified yellow, deleted red) and waits for Commit or Roll back. Results carry `preview`;
  `rolled_back_by_user` means nothing was kept. The Revit UI tools bypass it.
- **Code execution:** `UiApp`, `UiDoc`, `Doc` in scope; one auto transaction, rolled back on
  exception; the user sees and approves the code; a forbidden-API list is rejected before compile.
- **Annotations:** tools carry `readOnlyHint` and `destructiveHint` only.
- **Capabilities:** `tools.listChanged`, `prompts.listChanged`, `logging`. One prompt:
  `auto_detect_drawing_naming`.
- **Server instructions:** a numbered list telling the client the order to work in: library first,
  then workflows, then code; then units, paging, busy, preview, sandbox, Revit UI.

## The online library, ours

AI Samurai's online shared library is its own cloud service. The six tools keep their names
(`search_online_library`, `get_online_library_item`, `install_online_library_item`,
`publish_to_online_library`, `rate_online_library_item`, `check_online_library_updates`) and the
same arguments, but here they work on **the office's own shared library: a folder**, with no outside
service, no account and no review step.

- The folder is `SharedLibraryPath` in `%AppData%\MCP\settings.json`, or the `MCP_SHARED_LIBRARY`
  environment variable (which wins). Point everybody at the same network folder to share one
  library. With neither set it is `%ProgramData%\MCP\SharedLibrary` on the computer.
- A configured folder must already exist: the add-in does not create it, so a mistyped path cannot
  start a second, empty library somewhere on a network drive. Only the default folder is created.
- `items\<n>.json` is one published command or workflow (ids count up from 1);
  `ratings\<n>\<user>.json` one rating per person; `runs\<n>\<user>.json` that person's run and
  success counts, written by `run_revit_command` and `run_revit_workflow` for installed items.
- People are named by their Windows user name. Published items appear at once.
- What differs from the reference: results are ours (none were recorded); search matches words in
  name, intent, tags, description and group and does not include the user's local items;
  `visibility: private` hides an item from everybody but its author.

## Implementation status in the add-in

| Area | State |
|---|---|
| Tool schemas, annotations, server instructions | Done (`ToolSchema`, `McpToolCatalog`) |
| Paging helper | Done (`Core/Utilities/Paging.cs`) |
| Busy answer, jobs, `get_job_result` | Done, not yet run in Revit |
| Several sessions: port fallback, instance files, bridge routing, `list_revit_instances`, `select_revit_instance` | Done; bridge checked with no session running, not yet with two |
| Preview AI changes | Done, not yet run in Revit. The `preview` object matches the recorded one; the rolled-back result is ours (not recorded) |
| `test_echo_request` | Done. Result shape is ours: AI Samurai's was not recorded (it opens a dialog) |
| Getters: `get_all_levels`, `get_all_grids`, `get_all_rooms`, `get_all_views`, `get_all_sheets`, `get_all_families`, `get_all_family_types`, `get_all_warnings`, `get_all_work_sets`, `get_view_sets`, `get_elements_in_active_view` | Written against the samples, not yet compared in Revit. To confirm there: `discipline`, the row order of views, families and types, and the row shape of `get_all_warnings` and `get_view_sets` (the samples were empty) |
| Element getters: `get_curve_location_by_element_ids`, `get_view_placements_on_sheet`, `get_schedule_data`, `get_category_parameters`, `get_category_parameter_values`, `get_rooms_for_elements`; structural: `get_wall_points`, `get_slab_points`, `get_column_data_by_element_ids` | Written against the samples, not yet run in Revit |
| Create: `create_walls`, `create_floor`, `create_floor_from_rooms`, `create_detail_lines`, `create_worksets`, `create_point_based_family`, `create_line_based_family`, `create_view_filter` | Written against the samples, not yet run in Revit. `create_worksets` success shape is ours (only the not-workshared error was recorded) |
| Edit: `select_elements`, `color_splash`, `set_parameters_by_element_ids` | Written against the samples, not yet run in Revit. An id that is not in the model is reported in `missingElements` |
| Views and sheets: `create_views_batch`, `create_sheets_batch`, `place_views_on_sheets_batch`, `set_view_placements_on_sheets_batch`, `capture_view` | Written against the samples, not yet run in Revit. To confirm there: which way a section and an elevation look, and image export inside the rolled-back transaction used for zoom and isolate. Deliberate differences: an unknown title block is an error (the reference answers `success: true` with an `error`); `capture_view` answers JSON plus the image, and ignores `includeSketch` / `includeComments` for now |
| Checks: `check_missing_tags`, `check_interference` | Written against the samples, not yet run in Revit. The shape of a clash pair is ours (no sample had a clash) |
| The 50 older commands | No longer in the tool list; still runnable from the console until they move to the command library |
| Exports: `export_pdf`, `export_dwg`, `export_dwf_x`, `export_ifc`, `export_nwc` | Written against the samples, not yet run in Revit. Each sheet is exported on its own so the file name is exactly the one asked for; `exportedFiles` is returned by all five (the reference returns it for PDF and DWG only) |
| `post_revit_command` | Written; `list` matches the sample, the `post` result is ours (not recorded) |
| `get_element_references_in_view`, `place_dimensions_generic` | Written against the samples, not yet run in Revit. To confirm there: which named planes a column reports in a plan, and that the face references are accepted by a dimension |
| `read_pdf` | Written with PdfPig 0.1.16. Checked outside Revit on the PDF exported during recording: the text starts exactly as the recorded sample. Not yet run inside Revit, where the library loads beside Revit's own assemblies |
| `dimension_elements`, `ramp_to_floor` | Written, not yet run in Revit. To confirm there: the wall centre-line reference (falls back to the wall faces when Revit refuses it), the side the line lands on, and a ramp's slope direction. `ramp_to_floor` was only recorded on a non-ramp |
| `execute_code` | Written. The C# compiler runs in the Companion (`MCP.Companion.exe compile`); the add-in checks the forbidden list, asks the user in Revit, loads and runs the result in one transaction. Checked outside Revit: test snippets compile against the Revit 2022 (.NET Framework) and Revit 2025 (.NET 8) reference sets, with the helpers and WPF types; a bad snippet gives `compile_failed` with id, message, line and column. Not yet run in Revit: loading the compiled code, the approval dialog, the run itself. Error codes other than `blocked`, `compile_failed` and `not_found` are ours |
| Command library: `save_revit_command`, `list_saved_revit_commands`, `get_revit_command`, `get_revit_command_history`, `run_revit_command`, `delete_saved_revit_command`, `restore_revit_command` | Written, not yet run in Revit. Stored in `%AppData%\MCP\Library\Commands`. The built-ins are the 48 older handlers (`builtin.<group>.<name>`): they have no C# to read, and take their JSON arguments as `inputsJson`. `delete_saved_revit_command` refuses a command that saved workflows or apps use, unless `force`. Not done: the input form (`xaml` is stored only), `Revit.Async` for a command's own windows |
| Workflows: `get_workflow_guide`, `list_workflow_nodes`, `save_revit_workflow`, `run_revit_workflow`, `list_revit_workflows`, `delete_revit_workflow` | Written. 39 built-in nodes with the reference's keys, input names and output names; stored in `%AppData%\MCP\Library\Workflows`. Checked outside Revit: the three example workflows pass validation and order correctly, and unknown keys, missing links, wrong inputs and outputs, circles and duplicate ids are reported (the two problems of the recorded bad workflow come out word for word). Not yet run in Revit: every node's Revit work, the one-Undo run, `continueOnError`, If / Merge / For Each / sub-workflow at run time, the approval dialog. Ours: the three examples (`builtin.wf.*`, built from nodes only), the guide's wording, `title` in the listed nodes, and `missing_inputs` when an ask-at-run input has no value (there is no window to ask in) |
| Apps: `save_revit_app`, `list_revit_apps`, `delete_revit_app` | Written, not yet run in Revit. Stored in `%AppData%\MCP\Library\Apps` and listed only: **no ribbon tab is drawn** (UI is out of scope). The ribbon fields of the reference are returned with what is true here (`ribbonRefreshed: false`, `placedButtons: 0`, `slotCount: 0`) and the message says so. Unknown ids give `unknown_command` / `unknown_workflow` and nothing is saved |
| Recordings: `start_recording`, `stop_recording`, `get_recording`, `list_recordings`, `delete_recording`, `draft_command_from_recording` | Written, not yet run in Revit: none of it could be checked outside Revit. A step is one committed transaction seen through `DocumentChanged`; before values come from snapshots of what the user had selected (read on `Idling`); the add-in's own tool calls are left out. No recorder panel and no ribbon button: a recording ends only with `stop_recording`. Stored in `%AppData%\MCP\Library\Recordings`. The step shape is ours: the reference recording had no steps, so only the envelope (`status`, `summary`, `patterns`, `notCaptured`, `canDraftCommand`, `steps`) and the error texts were seen. To confirm in Revit: that selection snapshots arrive before the edit, the cost of `Idling` with a large selection (snapshots stop above 300 elements), Undo and Redo steps, and that the drafted command compiles and runs |
| `get_revit_ui`, `revit_ui_action` | Written as connection tools (they answer off Revit's main thread). Loaded and called outside Revit: listing, error answers and key parsing work; nothing was pressed or read in a real Revit window. Result shapes other than `windows` are ours |
| `read_sketch` | Written, not yet run in Revit. There is no sketch layer: the sketch is the user's own detail lines, texts and dimensions, found by selection, by a line style named 'AI Sketch' or 'MCP Sketch', or as everything in the view (`source` 'markup' and 'session' are refused). Shapes, labels, typed-over dimensions, grid and wall context and the picture are produced; none of it was compared with the reference on a real sketch |
| Comments: `add_comments`, `read_comments`, `reply_to_comment`, `update_comment`, `set_comment_status`, `publish_comments`, `flush_comments`, `export_comments`, `import_comments` | Written, not yet run in Revit. Kept in `%AppData%\MCP\Comments`; `publish_comments` writes them into the model (Extensible Storage). **Comments are not drawn in Revit**: they show in the picture `read_comments` returns and in the CSV / BCF 2.1 exports. BCF has no snapshots; points on sheets are supported only as `pointsIn: 'sheet'` |
| Sandbox scene: `sandbox_open`, `sandbox_set_site`, `sandbox_add_masses`, `sandbox_update_masses`, `sandbox_add_freeform`, `sandbox_add_overlay`, `sandbox_delete`, `sandbox_undo`, `sandbox_settings`, `sandbox_comments`, `sandbox_get_scene` | Written and **run outside Revit** (the scene code has no Revit API): the recorded sequence gives the recorded numbers (GFA 4480 then 5440, FAR 1.87 then 2.27, the checks, ids, comment messages, undo / redo counts). Not yet called through Revit. Ours: forms are built and measured by the add-in (the reference leaves that to its viewer), so `metrics.forms` is filled without a viewer and a form's GFA is volume / floor height; a void form is not subtracted from masses; a mass's lost area under a void is exact only when one of the two outlines is convex |
| Sandbox viewer and `sandbox_capture` | Written and **run outside Revit** against the real server code on a test port: the page loads, follows scene changes, and a capture request comes back as a PNG (view, size and style honoured). Served at `http://localhost:<port>/sandbox/` by the add-in's own listener, loopback only and without the token header (a browser cannot send it). **The viewer is view-only**: no drawing, push/pull or pinning by the user, no shadows, one render quality. An image overlay is drawn; **a PDF overlay shows only its frame and name** (no PDF renderer). Not yet run with Revit holding the listener: while a capture waits, Revit's thread is blocked for up to 12 s |
| `sandbox_import_from_revit`, `sandbox_send_to_revit` | Written, **not run at all**: both need Revit. Import walks a 3D view with `CustomExporter` into a mesh file under `%LocalAppData%\MCP\sandbox\context` (default budget 300,000 triangles, not the reference's 1,500,000). Send makes Mass-category DirectShapes marked `SBX:<id>` (found again through `ApplicationDataId`), levels within 10 mm reused, optional floors; forms go as faceted shapes, voids are not sent. To confirm there: that the Mass category takes DirectShapes, the elevation `Level.Create` uses, and a swept form passing the shape builder |
| Shared library: `search_online_library`, `get_online_library_item`, `install_online_library_item`, `publish_to_online_library`, `rate_online_library_item`, `check_online_library_updates` | Written. The store was **run outside Revit** on a scratch folder: numbering, private items hidden from others, one rating per person, run and success counts, search ranking, line differences, and the unreachable-folder answer. The six tools themselves were not called (install and publish compile through the Companion inside Revit). No reference results existed to match |
