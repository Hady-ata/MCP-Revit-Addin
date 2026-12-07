using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using MCP.Core.Scripting;
using MCP.Core.Workflows;

namespace MCP.Core.Tools.Library
{
    // The shared library, under the tool names AI Samurai uses for its online library. Here it is the
    // office's own folder (see SharedLibrary): nothing leaves the network, there is no account and no
    // review step. Answers are {"ok": true, ...}; failures {"ok": false, "error": code, "message": ...}.

    internal static class SharedSupport
    {
        public const string Where = "This is the office's own shared library: a folder (SharedLibraryPath in %AppData%\\MCP\\settings.json, or the " +
                                    "MCP_SHARED_LIBRARY environment variable; %ProgramData%\\MCP\\SharedLibrary when neither is set), not an outside service.";

        public static JsonObject Require(CommandContext context)
        {
            var id = (long)Math.Round(context.Params.GetDouble("id") ?? 0);
            return SharedLibrary.Get(id) ?? throw ScriptError.Create("not_found", $"The shared library has no item {id}. Call search_online_library.");
        }

        public static long? SharedId(JsonObject local) => local?["sharedId"] is JsonValue value && value.TryGetValue<long>(out var id) ? id : (long?)null;

        /// <summary>The local command or workflow installed from a shared item, if any.</summary>
        public static JsonObject Installed(JsonObject item)
        {
            var id = SharedLibrary.IdOf(item);
            var all = CommandLibrary.Text(item, "kind") == "workflow" ? WorkflowLibrary.Store.All() : CommandLibrary.All();
            return all.FirstOrDefault(e => SharedId(e) == id);
        }

        public static string Now() => DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

        public static JsonNode Copy(JsonNode node) => node == null ? null : JsonNode.Parse(node.ToJsonString());

        /// <summary>The parts of a saved command that travel: what it is and how it runs, not where it came from.</summary>
        public static JsonObject CommandPayload(JsonObject entry) => new JsonObject
        {
            ["name"] = CommandLibrary.Text(entry, "name"),
            ["description"] = CommandLibrary.Text(entry, "description") ?? "",
            ["group"] = CommandLibrary.Text(entry, "group") ?? "",
            ["tags"] = CommandLibrary.Text(entry, "tags") ?? "",
            ["intent"] = CommandLibrary.Text(entry, "intent") ?? "",
            ["noTransaction"] = CommandLibrary.Flag(entry, "noTransaction"),
            ["code"] = CommandLibrary.Text(entry, "code") ?? "",
            ["xaml"] = CommandLibrary.Text(entry, "xaml") ?? "",
            ["parameters"] = Copy(entry["parameters"]) ?? new JsonArray()
        };

        /// <summary>Saves a travelling command into the local library, over 'existing' when there is one.</summary>
        public static string SaveLocalCommand(JsonObject payload, JsonObject existing, Action<JsonObject> mark)
        {
            var entry = (JsonObject)Copy(payload);
            entry["id"] = CommandLibrary.Text(existing, "id") ?? CommandLibrary.NewId();
            entry["createdUtc"] = CommandLibrary.Text(existing, "createdUtc") ?? Now();
            entry["updatedUtc"] = Now();
            mark(entry);
            CommandLibrary.Save(entry);
            return CommandLibrary.Text(entry, "id");
        }
    }

    public sealed class SearchOnlineLibraryCommand : QueryCommandBase
    {
        public override string Name => "search_online_library";
        public override string Category => LibrarySupport.Category;

        public override string Description =>
            "Searches the SHARED library: commands and workflows that colleagues published for each other. Call it after " +
            "list_saved_revit_commands finds nothing that fits and before writing new code with execute_code. Say what the " +
            "user wants in plain words ('number doors by room', 'export sheets to pdf by set'). Each hit has id, kind, " +
            "name, intent (what its author needed), author, rating and ratingCount, runs and successRate (how often it " +
            "worked when colleagues ran it): prefer well-rated, often-run ones. 'installedAs' is the local id when it is " +
            "already installed. An empty query lists everything. " + SharedSupport.Where + " When the folder cannot be " +
            "reached the answer says so: carry on with the local library.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("query", "What the user wants to do, in plain words.", true)
            .String("kind", "Optional: 'command' or 'workflow'. Empty = both.", false, "")
            .Integer("limit", "Max results (1-30). Default 10.", false, 10)
            .Build();

        public override object Execute(CommandContext context)
        {
            var args = context.Params;
            var kind = (args.GetString("kind") ?? "").Trim().ToLowerInvariant();
            if (kind.Length > 0 && kind != "command" && kind != "workflow") throw ScriptError.Create("invalid_kind", "'kind' must be 'command', 'workflow' or empty.");
            var words = SharedLibrary.Words(args.GetString("query"));
            var limit = Math.Max(1, Math.Min(30, args.GetInt("limit", 10)));

            var items = SharedLibrary.Visible().Where(i => kind.Length == 0 || CommandLibrary.Text(i, "kind") == kind).ToList();
            var hits = items.Select(i => new { Item = i, Score = SharedLibrary.Score(i, words) }).Where(h => h.Score > 0)
                .Select(h => new { h.Score, Row = SharedLibrary.Summary(h.Item, CommandLibrary.Text(SharedSupport.Installed(h.Item), "id")) })
                .OrderByDescending(h => h.Score).ThenByDescending(h => h.Row["rating"] as double? ?? 0).ThenByDescending(h => (int)h.Row["runs"])
                .Take(limit).Select(h => h.Row).ToList();

            var result = new Dictionary<string, object>
            {
                ["ok"] = true, ["query"] = args.GetString("query") ?? "", ["count"] = hits.Count, ["results"] = hits,
                ["itemsInLibrary"] = items.Count, ["library"] = SharedLibrary.Root
            };
            if (hits.Count == 0)
                result["note"] = items.Count == 0
                    ? "The shared library is empty. Build what is needed; when it has worked, the user can share it with publish_to_online_library."
                    : "Nothing matches those words. Try other words or an empty query to list everything, or build it.";
            return result;
        }
    }

    public sealed class GetOnlineLibraryItemCommand : QueryCommandBase
    {
        public override string Name => "get_online_library_item";
        public override string Category => LibrarySupport.Category;

        public override string Description =>
            "Reads one item of the shared library in full: for a command its C# code and the inputs it declares, for a " +
            "workflow its nodes and the author's commands that travel with it, with the ratings and comments colleagues " +
            "left. Use it to check that an item really does what is needed before installing it, or to see how somebody " +
            "solved a similar task. " + SharedSupport.Where;

        public override object InputSchema { get; } = ToolSchema.Create()
            .Integer("id", "Numeric id from search_online_library.", true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var item = SharedSupport.Require(context);
            var result = SharedLibrary.Summary(item, CommandLibrary.Text(SharedSupport.Installed(item), "id"));
            result["ok"] = true;
            result["tags"] = CommandLibrary.Text(item, "tags") ?? "";
            result["publishedUtc"] = CommandLibrary.Text(item, "publishedUtc");

            if (CommandLibrary.Text(item, "kind") == "workflow")
            {
                result["nodes"] = SharedSupport.Copy(item["nodes"]);
                result["bundledCommands"] = (item["commands"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(c => new Dictionary<string, object>
                {
                    ["name"] = CommandLibrary.Text(c, "name"), ["description"] = CommandLibrary.Text(c, "description"),
                    ["code"] = CommandLibrary.Text(c, "code"), ["parameters"] = SharedSupport.Copy(c["parameters"])
                }).ToList();
            }
            else
            {
                var payload = item["command"] as JsonObject;
                result["code"] = CommandLibrary.Text(payload, "code");
                result["parameters"] = SharedSupport.Copy(payload?["parameters"]);
                result["noTransaction"] = CommandLibrary.Flag(payload, "noTransaction");
            }

            result["ratings"] = SharedLibrary.Ratings(SharedLibrary.IdOf(item)).OrderByDescending(r => CommandLibrary.Text(r, "utc")).Select(r => new Dictionary<string, object>
            {
                ["user"] = CommandLibrary.Text(r, "user"), ["stars"] = SharedLibrary.Int(r, "stars"), ["comment"] = CommandLibrary.Text(r, "comment"), ["utc"] = CommandLibrary.Text(r, "utc")
            }).ToList();
            return result;
        }
    }

    public sealed class InstallOnlineLibraryItemCommand : QueryCommandBase
    {
        public override string Name => "install_online_library_item";
        public override string Category => LibrarySupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Copies an item of the shared library into the user's local library and returns its local id ('installedAs'); " +
            "then run it with run_revit_command or run_revit_workflow by that id. A command is compiled against this Revit " +
            "first, and nothing is installed when it does not build. A workflow brings the author's commands it uses with " +
            "it. Installing an item again updates the earlier copy; for a command the replaced version stays in its " +
            "history. Read the code first (get_online_library_item) when the user has not used the item before: it is a " +
            "colleague's code and runs with the user's rights in their model. " + SharedSupport.Where;

        public override object InputSchema { get; } = ToolSchema.Create()
            .Integer("id", "Numeric id from search_online_library.", true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var item = SharedSupport.Require(context);
            var sharedId = SharedLibrary.IdOf(item);
            var version = Math.Max(1, SharedLibrary.Int(item, "version"));
            var existing = SharedSupport.Installed(item);
            var name = CommandLibrary.Text(item, "name");

            if (CommandLibrary.Text(item, "kind") != "workflow")
            {
                var payload = item["command"] as JsonObject ?? throw ScriptError.Create("broken_item", $"Shared item {sharedId} has no command in it.");
                ScriptEngine.Compile(CommandLibrary.Text(payload, "code")); // nothing is written when it does not build
                var localId = SharedSupport.SaveLocalCommand(payload, existing, entry =>
                {
                    entry["sharedId"] = sharedId;
                    entry["sharedVersion"] = version;
                    entry["sharedHash"] = SharedLibrary.HashOfCommand(entry);
                    entry["sharedAuthor"] = CommandLibrary.Text(item, "author");
                });
                return new Dictionary<string, object>
                {
                    ["ok"] = true, ["installedAs"] = localId, ["kind"] = "command", ["name"] = name, ["version"] = version, ["updated"] = existing != null,
                    ["note"] = "Run it with run_revit_command using installedAs. After the user has used it, ask how it went and rate it with rate_online_library_item."
                };
            }

            // The author's commands first: every one must build before anything is saved.
            var bundled = (item["commands"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            foreach (var command in bundled) ScriptEngine.Compile(CommandLibrary.Text(command, "code"));

            var localIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var installedCommands = new List<object>();
            foreach (var command in bundled)
            {
                var originalId = CommandLibrary.Text(command, "sourceId") ?? "";
                var key = $"{sharedId}/{originalId}";
                var before = CommandLibrary.All().FirstOrDefault(e => CommandLibrary.Text(e, "sharedBundle") == key);
                var payload = (JsonObject)SharedSupport.Copy(command);
                payload.Remove("sourceId");
                var localId = SharedSupport.SaveLocalCommand(payload, before, entry => entry["sharedBundle"] = key);
                localIds[originalId] = localId;
                localIds[CommandLibrary.Text(command, "name") ?? originalId] = localId;
                installedCommands.Add(new Dictionary<string, object> { ["id"] = localId, ["name"] = CommandLibrary.Text(command, "name") });
            }

            // Steps that used the author's commands now use the copies made here.
            var nodes = SharedSupport.Copy(item["nodes"]) as JsonArray ?? new JsonArray();
            foreach (var node in nodes.OfType<JsonObject>())
                if (CommandLibrary.Text(node, "command") is string used && localIds.TryGetValue(used.Trim(), out var local)) node["command"] = local;

            // A local workflow of the same name that is not this one keeps its name.
            var clash = WorkflowLibrary.Store.Find(name);
            if (clash != null && CommandLibrary.Text(clash, "id") != CommandLibrary.Text(existing, "id")) name = $"{name} (shared {sharedId})";

            var id = CommandLibrary.Text(existing, "id") ?? CommandLibrary.NewId();
            var problems = new List<string>();
            var workflow = WorkflowLibrary.Build(context, id, name, CommandLibrary.Text(item, "description") ?? "", CommandLibrary.Text(item, "group") ?? "", nodes.ToJsonString(), false, problems);
            if (problems.Count > 0)
                throw ScriptError.Create("invalid_workflow", $"Shared workflow {sharedId} does not fit this add-in, so it was not installed: " + string.Join(" ", problems),
                    new Dictionary<string, object> { ["problems"] = problems, ["commandsInstalled"] = installedCommands });

            var saved = new JsonObject
            {
                ["id"] = id, ["name"] = name, ["description"] = workflow.Description, ["group"] = workflow.Group,
                ["intent"] = CommandLibrary.Text(item, "intent") ?? "", ["tags"] = CommandLibrary.Text(item, "tags") ?? "", ["nodes"] = nodes,
                ["createdUtc"] = CommandLibrary.Text(existing, "createdUtc") ?? SharedSupport.Now(), ["updatedUtc"] = SharedSupport.Now(),
                ["sharedId"] = sharedId, ["sharedVersion"] = version, ["sharedAuthor"] = CommandLibrary.Text(item, "author")
            };
            saved["sharedHash"] = SharedLibrary.HashOfWorkflow(saved);
            WorkflowLibrary.Store.Save(saved);

            return new Dictionary<string, object>
            {
                ["ok"] = true, ["installedAs"] = id, ["kind"] = "workflow", ["name"] = name, ["version"] = version, ["updated"] = existing != null,
                ["commandsInstalled"] = installedCommands, ["executionOrder"] = workflow.Order,
                ["note"] = "Run it with run_revit_workflow using installedAs. After the user has used it, ask how it went and rate it with rate_online_library_item."
            };
        }
    }

    public sealed class PublishToOnlineLibraryCommand : QueryCommandBase
    {
        public override string Name => "publish_to_online_library";
        public override string Category => LibrarySupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Shares one of the user's saved commands or workflows with colleagues through the shared library ('public'), or " +
            "withdraws it ('private'). ONLY when the user asks to share or publish it. It appears at once, under the user's " +
            "Windows user name; nobody reviews it first, so check before sharing that the code has no client names, " +
            "hard-coded paths, passwords or keys, and tell the user what will be shared. Publishing the same item again " +
            "updates it and raises its version, which colleagues see with check_online_library_updates. A workflow takes " +
            "the user's own commands it uses along. Built-in commands and example workflows cannot be published. " + SharedSupport.Where;

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("id", "Local id or exact name of the command or workflow.", true)
            .String("kind", "'command' (default) or 'workflow'.", false, "command")
            .String("visibility", "'public' (default) to share, 'private' to withdraw.", false, "public")
            .Build();

        public override object Execute(CommandContext context)
        {
            var args = context.Params;
            var wanted = (args.GetString("id") ?? "").Trim();
            var kind = (args.GetString("kind") ?? "command").Trim().ToLowerInvariant();
            var visibility = (args.GetString("visibility") ?? "public").Trim().ToLowerInvariant();
            if (kind != "command" && kind != "workflow") throw ScriptError.Create("invalid_kind", "'kind' must be 'command' or 'workflow'.");
            if (visibility != "public" && visibility != "private") throw ScriptError.Create("invalid_visibility", "'visibility' must be 'public' or 'private'.");

            if (wanted.StartsWith(LibrarySupport.BuiltInPrefix, StringComparison.OrdinalIgnoreCase) || WorkflowLibrary.IsExample(wanted))
                throw ScriptError.Create("built_in", "Built-in commands and example workflows are part of the add-in and are not published.");
            var local = (kind == "workflow" ? WorkflowLibrary.Store.Find(wanted) : CommandLibrary.Find(wanted))
                        ?? throw ScriptError.Create("not_found", $"No saved {kind} with that id or name. Call {(kind == "workflow" ? "list_revit_workflows" : "list_saved_revit_commands")}.");
            var localId = CommandLibrary.Text(local, "id");

            var item = SharedLibrary.PublishedFrom(localId, kind);
            if (item == null)
            {
                // A copy installed from somebody else's item is theirs to publish.
                var from = SharedSupport.SharedId(local);
                var source = from == null ? null : SharedLibrary.Get(from.Value);
                if (source != null && !SharedLibrary.Mine(source))
                {
                    var same = (kind == "workflow" ? SharedLibrary.HashOfWorkflow(local) : SharedLibrary.HashOfCommand(local)) == CommandLibrary.Text(local, "sharedHash");
                    if (same) throw ScriptError.Create("not_yours", $"This is {CommandLibrary.Text(source, "author")}'s shared item {from}, unchanged. There is nothing new to publish.");
                }
                if (visibility == "private") throw ScriptError.Create("not_published", "This item is not in the shared library, so there is nothing to withdraw.");
                item = new JsonObject { ["id"] = 0, ["kind"] = kind, ["author"] = SharedLibrary.User, ["sourceLocalId"] = localId, ["version"] = 0, ["publishedUtc"] = SharedSupport.Now() };
            }

            if (visibility == "private")
            {
                item["visibility"] = "private";
                item["updatedUtc"] = SharedSupport.Now();
                SharedLibrary.Save(item);
                return new Dictionary<string, object>
                {
                    ["ok"] = true, ["id"] = SharedLibrary.IdOf(item), ["visibility"] = "private",
                    ["note"] = "Withdrawn: colleagues no longer find it. Copies they already installed stay with them."
                };
            }

            string hash;
            var bundledNames = new List<string>();
            if (kind == "command")
            {
                ScriptEngine.Compile(CommandLibrary.Text(local, "code")); // what does not build here is not shared
                item["command"] = SharedSupport.CommandPayload(local);
                hash = SharedLibrary.HashOfCommand(local);
            }
            else
            {
                var commands = new JsonArray();
                foreach (var node in (local["nodes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var used = (CommandLibrary.Text(node, "command") ?? "").Trim();
                    if (used.Length == 0 || used.StartsWith(LibrarySupport.BuiltInPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var command = CommandLibrary.Find(used);
                    if (command == null || commands.OfType<JsonObject>().Any(c => CommandLibrary.Text(c, "sourceId") == CommandLibrary.Text(command, "id"))) continue;
                    var payload = SharedSupport.CommandPayload(command);
                    payload["sourceId"] = CommandLibrary.Text(command, "id");
                    commands.Add(payload);
                    bundledNames.Add(CommandLibrary.Text(command, "name"));
                }
                item["nodes"] = SharedSupport.Copy(local["nodes"]) ?? new JsonArray();
                item["commands"] = commands;
                hash = SharedLibrary.Hash(SharedLibrary.HashOfWorkflow(local), commands.ToJsonString());
            }

            var changed = CommandLibrary.Text(item, "hash") != hash;
            foreach (var key in new[] { "name", "description", "group", "tags", "intent" }) item[key] = CommandLibrary.Text(local, key) ?? "";
            item["visibility"] = "public";
            item["hash"] = hash;
            if (changed || SharedLibrary.Int(item, "version") == 0) item["version"] = SharedLibrary.Int(item, "version") + 1;
            item["updatedUtc"] = SharedSupport.Now();
            var id = SharedLibrary.Save(item);

            var result = new Dictionary<string, object>
            {
                ["ok"] = true, ["id"] = id, ["kind"] = kind, ["name"] = CommandLibrary.Text(local, "name"), ["version"] = SharedLibrary.Int(item, "version"),
                ["visibility"] = "public", ["author"] = SharedLibrary.User, ["library"] = SharedLibrary.Root,
                ["note"] = (changed ? "Shared." : "Already shared with the same content; its details were refreshed.") +
                           " Colleagues who use the same shared library folder find it with search_online_library. Nobody reviews it first."
            };
            if (bundledNames.Count > 0) result["bundledCommands"] = bundledNames;
            if (string.IsNullOrWhiteSpace(CommandLibrary.Text(local, "intent")))
                result["warning"] = "It has no 'intent' (one sentence of what the user asked for), so it is harder to find. Save it again with an intent and publish again.";
            return result;
        }
    }

    public sealed class RateOnlineLibraryItemCommand : QueryCommandBase
    {
        public override string Name => "rate_online_library_item";
        public override string Category => LibrarySupport.Category;
        public override bool ReadOnly => false;

        public override string Description =>
            "Rates an item of the shared library from 1 to 5 stars for the user, with an optional comment. ONLY after the " +
            "user ran it and told you how it went: ask them, and never make a rating up. One rating per person per item; " +
            "rating again replaces the earlier one. People cannot rate their own items. The rating is stored under the " +
            "user's Windows user name, where colleagues can read it. " + SharedSupport.Where;

        public override object InputSchema { get; } = ToolSchema.Create()
            .Integer("id", "Numeric id of the shared item (from search_online_library or the install result).", true)
            .Integer("stars", "1 (did not work) to 5 (worked perfectly).", true)
            .String("comment", "Optional short comment in the user's words: what worked, what did not.", false, "")
            .Build();

        public override object Execute(CommandContext context)
        {
            var item = SharedSupport.Require(context);
            var stars = context.Params.GetInt("stars", 0);
            if (stars < 1 || stars > 5) throw ScriptError.Create("invalid_stars", "'stars' must be 1, 2, 3, 4 or 5.");
            if (SharedLibrary.Mine(item)) throw ScriptError.Create("own_item", "This is the user's own item; people do not rate their own.");

            var id = SharedLibrary.IdOf(item);
            var replaced = SharedLibrary.Ratings(id).Any(r => string.Equals(CommandLibrary.Text(r, "user"), SharedLibrary.User, StringComparison.OrdinalIgnoreCase));
            SharedLibrary.Rate(id, stars, (context.Params.GetString("comment") ?? "").Trim());
            var all = SharedLibrary.Ratings(id);
            return new Dictionary<string, object>
            {
                ["ok"] = true, ["id"] = id, ["stars"] = stars, ["replacedEarlierRating"] = replaced,
                ["rating"] = Math.Round(all.Average(r => (double)SharedLibrary.Int(r, "stars")), 1), ["ratingCount"] = all.Count
            };
        }
    }

    public sealed class CheckOnlineLibraryUpdatesCommand : QueryCommandBase
    {
        public override string Name => "check_online_library_updates";
        public override string Category => LibrarySupport.Category;

        public override string Description =>
            "Checks the commands and workflows that were installed from the shared library: which have a newer shared " +
            "version ('updateAvailable'), which the user changed locally ('editedLocally'), and for those the lines that " +
            "differ ('- ' the user's copy, '+ ' the shared one). To update one, show the user the difference first, then " +
            "call install_online_library_item with its onlineId: it overwrites the local copy, including local edits (a " +
            "command's replaced version stays in its history). 'withdrawn' means its author took it back. " + SharedSupport.Where;

        public override object InputSchema { get; } = ToolSchema.Create().Build();

        public override object Execute(CommandContext context)
        {
            var shared = SharedLibrary.Visible().ToDictionary(SharedLibrary.IdOf);
            var rows = new List<object>();

            void Check(JsonObject local, string kind)
            {
                var from = SharedSupport.SharedId(local);
                if (from == null) return;
                var row = new Dictionary<string, object>
                {
                    ["localId"] = CommandLibrary.Text(local, "id"), ["onlineId"] = from.Value, ["kind"] = kind, ["name"] = CommandLibrary.Text(local, "name"),
                    ["installedVersion"] = SharedLibrary.Int(local, "sharedVersion")
                };
                var localHash = kind == "workflow" ? SharedLibrary.HashOfWorkflow(local) : SharedLibrary.HashOfCommand(local);
                var edited = localHash != CommandLibrary.Text(local, "sharedHash");
                row["editedLocally"] = edited;

                if (!shared.TryGetValue(from.Value, out var item) || CommandLibrary.Text(item, "visibility") == "private" && !SharedLibrary.Mine(item))
                {
                    row["updateAvailable"] = false;
                    row["withdrawn"] = true;
                    rows.Add(row);
                    return;
                }

                var version = Math.Max(1, SharedLibrary.Int(item, "version"));
                var newer = version > SharedLibrary.Int(local, "sharedVersion");
                row["onlineVersion"] = version;
                row["updateAvailable"] = newer;
                if (newer || edited)
                {
                    var mine = kind == "workflow" ? Pretty(local["nodes"]) : CommandLibrary.Text(local, "code");
                    var theirs = kind == "workflow" ? Pretty(item["nodes"]) : CommandLibrary.Text(item["command"] as JsonObject, "code");
                    row["diff"] = SharedLibrary.Diff(mine, theirs) ?? new List<string>();
                    if (kind == "workflow") row["diffNote"] = "Steps that use the author's commands show a difference in their command ids: the local copy points at the commands installed here.";
                }
                rows.Add(row);
            }

            foreach (var command in CommandLibrary.All()) Check(command, "command");
            foreach (var workflow in WorkflowLibrary.Store.All()) Check(workflow, "workflow");

            return new Dictionary<string, object>
            {
                ["ok"] = true, ["installed"] = rows.Count,
                ["updatesAvailable"] = rows.Cast<Dictionary<string, object>>().Count(r => (bool)r["updateAvailable"]),
                ["items"] = rows, ["library"] = SharedLibrary.Root
            };
        }

        private static string Pretty(JsonNode node) =>
            node == null ? "" : node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }
}
