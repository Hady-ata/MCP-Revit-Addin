using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MCP.Core.Compat;
using MCP.Core.Scripting;

namespace MCP.Core.Tools.Library
{
    // execute_code and the command library. Their answers carry "ok", and their errors are
    // {"ok": false, "error": code, "message": ...}, as in docs/reference.

    internal static class LibrarySupport
    {
        public const string Category = "Code and library";
        public const string BuiltInPrefix = "builtin.";

        private const string BuiltInNote =
            "Compiled into the add-in, so there is no C# to read. Run it with run_revit_command; inputsJson is its JSON arguments, as in exampleInputs.";

        public static string BuiltInId(ICommandHandler handler) =>
            BuiltInPrefix + (handler.Category ?? "general").Trim().ToLowerInvariant().Replace(' ', '-') + "." + handler.Name.Replace('_', '-');

        /// <summary>The commands that ship with the add-in: the handlers that are not MCP tools themselves.</summary>
        public static IEnumerable<ICommandHandler> BuiltIns(CommandContext context) =>
            context.Dispatcher.Registry.All.Where(h => CommandRegistry.IsLegacy(h) && h.Name != "list_commands" && h.Name != "batch");

        public static ICommandHandler FindBuiltIn(CommandContext context, string idOrName)
        {
            var wanted = (idOrName ?? "").Trim();
            return BuiltIns(context).FirstOrDefault(h =>
                string.Equals(BuiltInId(h), wanted, StringComparison.OrdinalIgnoreCase) || string.Equals(h.Name, wanted, StringComparison.OrdinalIgnoreCase));
        }

        public static Dictionary<string, object> DescribeBuiltIn(ICommandHandler handler, bool full)
        {
            var row = new Dictionary<string, object>
            {
                ["id"] = BuiltInId(handler),
                ["name"] = handler.Name,
                ["description"] = handler.Description,
                ["group"] = "Built-in · " + handler.Category,
                ["tags"] = null,
                ["intent"] = null,
                ["builtin"] = true,
                ["parameters"] = new List<object>(),
                ["exampleInputs"] = handler.ExampleParams
            };
            if (full)
            {
                row["noTransaction"] = handler.TransactionMode != TransactionMode.Auto;
                row["code"] = null;
                row["note"] = BuiltInNote;
            }
            return row;
        }

        public static Dictionary<string, object> Describe(JsonObject entry, bool full)
        {
            var row = new Dictionary<string, object>
            {
                ["id"] = CommandLibrary.Text(entry, "id"),
                ["name"] = CommandLibrary.Text(entry, "name"),
                ["description"] = CommandLibrary.Text(entry, "description"),
                ["group"] = CommandLibrary.Text(entry, "group"),
                ["tags"] = CommandLibrary.Text(entry, "tags"),
                ["intent"] = CommandLibrary.Text(entry, "intent"),
                ["builtin"] = false,
                ["parameters"] = entry["parameters"] ?? new JsonArray(),
                ["createdUtc"] = CommandLibrary.Text(entry, "createdUtc")
            };
            if (full)
            {
                row["noTransaction"] = CommandLibrary.Flag(entry, "noTransaction");
                row["code"] = CommandLibrary.Text(entry, "code");
                var xaml = CommandLibrary.Text(entry, "xaml");
                if (!string.IsNullOrEmpty(xaml)) row["xaml"] = xaml;
            }
            var deleted = CommandLibrary.Text(entry, "deletedUtc");
            if (deleted != null) row["deletedUtc"] = deleted;
            return row;
        }

        public static bool Matches(Dictionary<string, object> row, string[] words)
        {
            if (words.Length == 0) return true;
            var text = string.Join(" ", new[] { "id", "name", "group", "description", "tags", "intent" }.Select(k => row.TryGetValue(k, out var v) ? v as string : null));
            return words.All(w => text.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>An argument that holds JSON, sent as a string or already as JSON.</summary>
        public static JsonElement JsonArgument(CommandContext context, string name, string fallback, JsonValueKind kind)
        {
            JsonElement value;
            if (!context.Params.TryGet(name, out var given) || given.ValueKind == JsonValueKind.Null) value = JsonCompat.Parse(fallback);
            else if (given.ValueKind == JsonValueKind.String)
            {
                var text = given.GetString();
                try
                {
                    value = JsonCompat.Parse(string.IsNullOrWhiteSpace(text) ? fallback : text);
                }
                catch (JsonException ex)
                {
                    throw ScriptError.Create("invalid_json", $"'{name}' is not valid JSON: {ex.Message}");
                }
            }
            else value = given;

            if (value.ValueKind != kind)
                throw ScriptError.Create("invalid_json", $"'{name}' must be a JSON {(kind == JsonValueKind.Array ? "array" : "object")}.");
            return value;
        }

        public static object Plain(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.String: return value.GetString();
                case JsonValueKind.Number: return value.TryGetInt64(out var whole) ? (object)whole : value.GetDouble();
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                case JsonValueKind.Array: return value.EnumerateArray().Select(Plain).ToList();
                case JsonValueKind.Object:
                    return value.EnumerateObject().ToDictionary(p => p.Name, p => Plain(p.Value), StringComparer.OrdinalIgnoreCase);
                default: return null;
            }
        }

        /// <summary>The inputs given, filled up with the defaults of the command. Missing required ones are an error.</summary>
        public static Dictionary<string, object> Inputs(JsonObject entry, JsonElement given)
        {
            var inputs = (Dictionary<string, object>)Plain(given);
            var missing = new List<string>();

            if (entry["parameters"] is JsonArray parameters)
                foreach (var item in parameters.OfType<JsonObject>())
                {
                    var name = CommandLibrary.Text(item, "Name");
                    if (string.IsNullOrEmpty(name) || (inputs.TryGetValue(name, out var have) && have != null)) continue;

                    if (item["Default"] != null) inputs[name] = Plain(JsonCompat.Parse(item["Default"].ToJsonString()));
                    else if (CommandLibrary.Flag(item, "Required")) missing.Add(name);
                }

            if (missing.Count > 0)
                throw ScriptError.Create("missing_inputs", "Required inputs are missing: " + string.Join(", ", missing) + ".",
                    new Dictionary<string, object> { ["missing"] = missing });
            return inputs;
        }
    }

    public sealed class ExecuteCodeCommand : ModelCommandBase
    {
        public override string Name => "execute_code";
        public override string Category => LibrarySupport.Category;
        public override string TransactionName => "MCP: code";

        public override string Description =>
            "The way out when no tool fits: compiles C# statements and runs them inside this Revit session. Use it ONLY then. " +
            "In scope: UIApplication UiApp, UIDocument UiDoc, Document Doc, the namespaces System, System.Linq, " +
            "System.Collections.Generic, Autodesk.Revit.DB (with Architecture and Structure) and Autodesk.Revit.UI, and the " +
            "helpers Collect(category, scope), Bic(name), Get(e, name), Set(e, name, value), P(e, name), Mm(mm), ToMm(feet), " +
            "PointOf(e), MakeId(long). End with `return <expr>;` to get the value back as JSON (element ids come back as " +
            "numbers, points in mm). The code runs in one Revit transaction: committed when it finishes, rolled back when it " +
            "throws. The user is shown the code and must approve it before it runs. Write code that builds on Revit " +
            "2022-2026: no ElementId.Value, ElementId.IntegerValue or new ElementId(int); use id.ToString() and " +
            "MakeId(long). Refused before compiling: File.Delete, File.WriteAll*, Directory.Delete, Process.Start, " +
            "Registry.*, Environment.Exit, AppDomain, DllImport, WebClient, HttpClient, Assembly.Load.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("code", "C# statements. End with `return <expr>;` to get a value back. Example: " +
                            "`return new FilteredElementCollector(Doc).OfClass(typeof(Level)).Cast<Level>().Select(l => l.Name).ToList();`", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var code = context.Params.GetString("code");
            var script = ScriptEngine.Compile(code);
            CodeApproval.Require("Run this code in Revit?", "An AI assistant wants to run C# code in this model. Open the details to read it.", code);
            return new Dictionary<string, object> { ["ok"] = true, ["result"] = ScriptEngine.Run(script, context.UIApplication, null) };
        }
    }

    public sealed class SaveRevitCommandCommand : QueryCommandBase
    {
        public override string Name => "save_revit_command";
        public override string Category => LibrarySupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Saves reusable C# as a command in the local library, to be run again with run_revit_command. Use it after a " +
            "snippet has worked with execute_code and the user asks to keep it. The code is the same kind as for " +
            "execute_code (same scope, helpers and rules) with one difference: every input is read with Param<T>(\"name\") " +
            "instead of being written into the code, e.g. Param<int>(\"rows\"), Param<double>(\"spacing\"), " +
            "Param<string>(\"folder\"), Param<ElementId>(\"level\"), Ids(\"elements\"), Table(\"rows\"). parametersJson is a JSON " +
            "array, as a string, that describes the inputs; each item is { Name (the Param key), Label, Kind, Default, " +
            "Options (for Dropdown), Columns (for Table), DependsOn, Required, Min, Max, Unit }. Kind is one of Text, " +
            "Number, Bool, Dropdown, FilePath, FolderPath, PickElement, PickElements, SelectLevel, SelectView, " +
            "SelectCategory, SelectFamilyType, SelectParameter, ExcelTable, Table. Text, Dropdown, FilePath, FolderPath, " +
            "SelectCategory and SelectParameter are read as string; Number as double or int; Bool as bool; PickElement, " +
            "SelectLevel, SelectView and SelectFamilyType as ElementId; PickElements as a list of ElementId; the tables as " +
            "rows. Use \"[]\" for no inputs. The code is compiled before saving: when it does not build nothing is written " +
            "and the errors are returned. Pass 'id' to overwrite a saved command (its earlier version is kept in the " +
            "history); a built-in id saves a copy. noTransaction true is for code that exports, prints, opens or saves " +
            "documents, or manages its own transactions. Always give 'intent': one sentence of what the user asked for.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("name", "Display name, e.g. 'Place Column Grid'.", required: true)
            .String("description", "Short description of what the command does.", required: true)
            .String("code", "C# that reads its inputs with Param<T>(\"name\"). Same scope and rules as execute_code.", required: true)
            .String("parametersJson", "JSON array, as a string, describing the inputs. \"[]\" for none.", required: true)
            .String("group", "Optional group label for the library list, e.g. 'Structural'.", false, "")
            .String("xaml", "Optional form layout as a XAML fragment. Stored; this add-in has no input form yet.", false, "")
            .String("intent", "One sentence, in the user's terms, of what they asked for.", false, "")
            .String("tags", "Optional search words, space separated.", false, "")
            .String("id", "Id of a saved command to overwrite. Empty to create a new one.", false, "")
            .Boolean("noTransaction", "true for code that must run outside a transaction. Omit on update to keep the saved setting.")
            .Build();

        public override object Execute(CommandContext context)
        {
            var args = context.Params;
            var name = (args.GetString("name") ?? "").Trim();
            if (name.Length == 0) throw ScriptError.Create("invalid_command", "'name' is required.");
            var code = args.GetString("code");
            var parameters = LibrarySupport.JsonArgument(context, "parametersJson", "[]", JsonValueKind.Array);
            foreach (var item in parameters.EnumerateArray())
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("Name", out var n) || n.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(n.GetString()))
                    throw ScriptError.Create("invalid_parameters", "Every item of parametersJson needs a \"Name\" (capital N): the key the code reads with Param<T>.");

            ScriptEngine.Compile(code); // nothing is written when it does not build

            var id = (args.GetString("id") ?? "").Trim();
            var existing = CommandLibrary.IsId(id) ? CommandLibrary.Find(id) : null;
            if (id.Length > 0 && existing == null && !id.StartsWith(LibrarySupport.BuiltInPrefix, StringComparison.OrdinalIgnoreCase))
                throw ScriptError.Create("not_found", "No saved command with that id. Leave 'id' empty to create a new one.");

            var now = DateTime.UtcNow.ToString("o");
            var entry = new JsonObject
            {
                ["id"] = existing != null ? id : CommandLibrary.NewId(),
                ["name"] = name,
                ["description"] = args.GetString("description") ?? "",
                ["group"] = args.GetString("group") ?? "",
                ["tags"] = args.GetString("tags") ?? "",
                ["intent"] = args.GetString("intent") ?? "",
                ["noTransaction"] = args.Has("noTransaction") ? args.GetBool("noTransaction", false) : CommandLibrary.Flag(existing, "noTransaction"),
                ["code"] = code,
                ["xaml"] = args.GetString("xaml") ?? "",
                ["parameters"] = JsonNode.Parse(parameters.GetRawText()),
                ["createdUtc"] = CommandLibrary.Text(existing, "createdUtc") ?? now,
                ["updatedUtc"] = now
            };
            CommandLibrary.Save(entry);

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["id"] = CommandLibrary.Text(entry, "id"),
                ["updated"] = existing != null,
                ["name"] = name,
                ["noTransaction"] = CommandLibrary.Flag(entry, "noTransaction"),
                ["folder"] = CommandLibrary.Folder
            };
        }
    }

    public sealed class ListSavedRevitCommandsCommand : QueryCommandBase
    {
        private const string Hint =
            "Built-in commands (builtin=true) are compiled into the add-in for Revit 2022-2026. Run one with run_revit_command; get_revit_command shows its example inputs.";

        public override string Name => "list_saved_revit_commands";
        public override string Category => LibrarySupport.Category;
        public override bool ReadOnly => false; // as in the reference

        public override string Description =>
            "Lists the command library: the built-in commands that ship with the add-in (builtin=true, ids 'builtin.*': " +
            "roofs, ceilings, stairs, railings, openings, levels, grids, rooms, text, tags, moving, copying, rotating, " +
            "mirroring, arrays, joins, groups, type changes, graphic overrides and more) and the user's own saved commands, " +
            "each with its inputs. CHECK THIS FIRST before writing code: when a command fits, run it with run_revit_command. " +
            "'search' filters: every word must appear in the id, name, group, description, tags or intent. deleted=true " +
            "lists the recycle bin instead (kept 30 days).";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("search", "Optional search words.", false, "")
            .Boolean("deleted", "List the recycle bin instead of the library. Default false.", false, false)
            .Build();

        public override object Execute(CommandContext context)
        {
            var words = (context.Params.GetString("search") ?? "").Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
            var deleted = context.Params.GetBool("deleted", false);

            var rows = new List<Dictionary<string, object>>();
            if (!deleted)
                rows.AddRange(LibrarySupport.BuiltIns(context).Select(h => LibrarySupport.DescribeBuiltIn(h, false)).OrderBy(r => (string)r["id"], StringComparer.Ordinal));
            rows.AddRange((deleted ? CommandLibrary.Deleted() : CommandLibrary.All()).Select(e => LibrarySupport.Describe(e, false)));
            rows = rows.Where(r => LibrarySupport.Matches(r, words)).ToList();

            return new Dictionary<string, object> { ["ok"] = true, ["count"] = rows.Count, ["commands"] = rows, ["deleted"] = deleted, ["hint"] = Hint };
        }
    }

    public sealed class GetRevitCommandCommand : QueryCommandBase
    {
        public override string Name => "get_revit_command";
        public override string Category => LibrarySupport.Category;
        public override bool ReadOnly => false; // as in the reference

        public override string Description =>
            "Returns one library command in full, by id or exact name: its inputs and, for a saved command, its C# code. " +
            "A built-in command has no code to read; it returns example inputs instead.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("id", "Command id (e.g. 'builtin.create.create-roof') or exact name.", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var id = context.Params.RequireString("id");
            Dictionary<string, object> row;
            var builtIn = LibrarySupport.FindBuiltIn(context, id);
            if (builtIn != null) row = LibrarySupport.DescribeBuiltIn(builtIn, true);
            else
            {
                var entry = CommandLibrary.Find(id) ?? throw ScriptError.Create("not_found", "No command with that id or name. Call list_saved_revit_commands.");
                row = LibrarySupport.Describe(entry, true);
            }

            var result = new Dictionary<string, object> { ["ok"] = true };
            foreach (var pair in row) result[pair.Key] = pair.Value;
            return result;
        }
    }

    public sealed class GetRevitCommandHistoryCommand : QueryCommandBase
    {
        public override string Name => "get_revit_command_history";
        public override string Category => LibrarySupport.Category;

        public override string Description =>
            "Lists the earlier versions of a saved command: one is kept each time it is overwritten, newest first, up to 20. " +
            "includeCode adds each version's code, to compare them.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("id", "Saved command id.", required: true)
            .Boolean("includeCode", "Include each version's code. Default false.", false, false)
            .Build();

        public override object Execute(CommandContext context)
        {
            var entry = CommandLibrary.Find(context.Params.RequireString("id"))
                        ?? throw ScriptError.Create("not_found", "No saved command with that id. Built-in commands have no history.");
            var id = CommandLibrary.Text(entry, "id");
            var includeCode = context.Params.GetBool("includeCode", false);

            var versions = CommandLibrary.History(id).Select((v, i) =>
            {
                var code = CommandLibrary.Text(v, "code") ?? "";
                var row = new Dictionary<string, object>
                {
                    ["version"] = i + 1,
                    ["savedUtc"] = CommandLibrary.Text(v, "savedUtc"),
                    ["name"] = CommandLibrary.Text(v, "name"),
                    ["codeLines"] = code.Length == 0 ? 0 : code.Split('\n').Length
                };
                if (includeCode) row["code"] = code;
                return row;
            }).ToList();

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["id"] = id,
                ["name"] = CommandLibrary.Text(entry, "name"),
                ["versions"] = versions,
                ["hint"] = versions.Count == 0
                    ? "No earlier versions: the command has not been overwritten."
                    : "version 1 is the most recent earlier version. Restore one with restore_revit_command (id, version)."
            };
        }
    }

    public sealed class RunRevitCommandCommand : QueryCommandBase
    {
        public override string Name => "run_revit_command";
        public override string Category => LibrarySupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Runs a library command, built-in or saved, in the open model, after the user approves it in Revit. For a saved " +
            "command inputsJson is an object keyed by input name (see list_saved_revit_commands): Text, Dropdown, FilePath, " +
            "FolderPath take a string; Number a number; Bool true or false; SelectCategory 'OST_Walls'; SelectLevel, " +
            "SelectView, SelectFamilyType, PickElement an element id number; PickElements an array of id numbers; Table " +
            "and ExcelTable an array of row objects {\"Column\": value}. Inputs left out take their defaults; required ones " +
            "that are missing are reported. For a built-in command inputsJson is its JSON arguments, as in the " +
            "exampleInputs that get_revit_command returns. A command that changes the model is one Undo step.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("id", "Command id or exact name.", required: true)
            .String("inputsJson", "JSON object of input values keyed by input name.", false, "{}")
            .Build();

        public override object Execute(CommandContext context)
        {
            var id = context.Params.RequireString("id");
            var given = LibrarySupport.JsonArgument(context, "inputsJson", "{}", JsonValueKind.Object);

            var builtIn = LibrarySupport.FindBuiltIn(context, id);
            if (builtIn != null)
            {
                if (builtIn.TransactionMode != TransactionMode.None || builtIn.Destructive)
                    CodeApproval.Require($"Run '{builtIn.Name}' in Revit?", "An AI assistant wants to run this built-in command. Open the details to see its inputs.", given.GetRawText());
                var result = context.Dispatcher.ExecuteBuiltIn(builtIn.Name, context, given);
                return new Dictionary<string, object> { ["ok"] = true, ["result"] = result, ["command"] = builtIn.Name };
            }

            var entry = CommandLibrary.Find(id) ?? throw ScriptError.Create("not_found", "No command with that id or name. Call list_saved_revit_commands.");
            var name = CommandLibrary.Text(entry, "name");
            var code = CommandLibrary.Text(entry, "code");
            var inputs = LibrarySupport.Inputs(entry, given);
            var script = ScriptEngine.Compile(code);
            CodeApproval.Require($"Run '{name}' in Revit?", "An AI assistant wants to run this saved command. Open the details to read its code.",
                "Inputs: " + given.GetRawText() + "\n\n" + code);

            Func<object> work = () => new Dictionary<string, object>
            {
                ["ok"] = true, ["result"] = ScriptEngine.Run(script, context.UIApplication, inputs), ["command"] = name
            };
            // A command that came from the shared library counts its runs there, so colleagues see how it does.
            try
            {
                var result = CommandLibrary.Flag(entry, "noTransaction") ? work() : context.Dispatcher.RunInTransaction(context, "MCP: " + name, work);
                SharedLibrary.CountRun(entry, true);
                return result;
            }
            catch (Exception)
            {
                SharedLibrary.CountRun(entry, false);
                throw;
            }
        }
    }

    public sealed class DeleteSavedRevitCommandCommand : QueryCommandBase
    {
        public override string Name => "delete_saved_revit_command";
        public override string Category => LibrarySupport.Category;
        public override bool Destructive => true;

        public override string Description =>
            "Moves a saved command to the recycle bin, where it can be brought back for 30 days with restore_revit_command " +
            "(deleted=true). When saved workflows or apps use the command it is NOT deleted and they are listed: confirm " +
            "with the user, then call again with force=true. Built-in commands cannot be deleted.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("id", "Id of the saved command to delete.", required: true)
            .Boolean("force", "Delete even when something uses it. Default false.", false, false)
            .Build();

        public override object Execute(CommandContext context)
        {
            var id = context.Params.RequireString("id").Trim();
            if (LibrarySupport.FindBuiltIn(context, id) != null)
                throw ScriptError.Create("builtin", "Built-in commands are part of the add-in and cannot be deleted.");
            var entry = CommandLibrary.IsId(id) ? CommandLibrary.Find(id) : null;
            if (entry == null) throw ScriptError.Create("not_found", "No saved command with that id. Call list_saved_revit_commands.");

            if (!context.Params.GetBool("force", false))
            {
                var name = CommandLibrary.Text(entry, "name");
                var workflows = WorkflowSupport.UsersOfCommand(context, id, name);
                var apps = AppSupport.UsersOf("CommandId", id, name);
                if (workflows.Count + apps.Count > 0)
                    throw ScriptError.Create("in_use",
                        $"'{name}' is used by {workflows.Count} workflow(s) and {apps.Count} app(s), so it was not deleted. Confirm with the user, then call again with force=true.",
                        new Dictionary<string, object> { ["workflows"] = workflows, ["apps"] = apps });
            }
            CommandLibrary.MoveToBin(id);

            return new Dictionary<string, object>
            {
                ["ok"] = true, ["id"] = id, ["message"] = "Moved to the recycle bin (restorable for 30 days with restore_revit_command)."
            };
        }
    }

    public sealed class RestoreRevitCommandCommand : QueryCommandBase
    {
        public override string Name => "restore_revit_command";
        public override string Category => LibrarySupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Restores a saved command: an earlier version (version 1 is the most recent earlier one, from " +
            "get_revit_command_history; the version it replaces is kept in the history), or with deleted=true a command " +
            "from the recycle bin.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("id", "Saved command id.", required: true)
            .Integer("version", "Version number from get_revit_command_history (default 1).", false, 1)
            .Boolean("deleted", "Restore from the recycle bin instead of the history. Default false.", false, false)
            .Build();

        public override object Execute(CommandContext context)
        {
            var id = context.Params.RequireString("id").Trim();

            if (context.Params.GetBool("deleted", false))
            {
                var restored = CommandLibrary.RestoreFromBin(id)
                               ?? throw ScriptError.Create("not_found", "The recycle bin has no command with that id, or a command with that id is already in the library.");
                return new Dictionary<string, object>
                {
                    ["ok"] = true, ["id"] = id, ["name"] = CommandLibrary.Text(restored, "name"), ["message"] = "Restored from the recycle bin."
                };
            }

            var current = CommandLibrary.IsId(id) ? CommandLibrary.Find(id) : null;
            if (current == null) throw ScriptError.Create("not_found", "No saved command with that id.");
            var version = context.Params.GetInt("version", 1);
            var history = CommandLibrary.History(id);
            if (version < 1 || version > history.Count)
                throw ScriptError.Create("not_found", $"The command has {history.Count} earlier version(s); there is no version {version}.");

            var earlier = history[version - 1];
            earlier.Remove("savedUtc");
            earlier["id"] = id;
            earlier["updatedUtc"] = DateTime.UtcNow.ToString("o");
            CommandLibrary.Save(earlier);

            return new Dictionary<string, object>
            {
                ["ok"] = true, ["id"] = id, ["name"] = CommandLibrary.Text(earlier, "name"),
                ["message"] = "Restored; the version it replaced is kept in the history."
            };
        }
    }
}
