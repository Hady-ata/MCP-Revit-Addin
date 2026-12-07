using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MCP.Core.Scripting
{
    /// <summary>
    /// The shared library: commands and workflows that people in the office publish for each other. It
    /// is a folder, not a service. Point everybody at the same folder (a network share) and they share
    /// one library; left alone it is a folder on this computer, shared by its users. No Revit API here.
    ///
    ///   items\&lt;n&gt;.json              one published command or workflow, n counting up from 1
    ///   ratings\&lt;n&gt;\&lt;user&gt;.json    one rating per person per item
    ///   runs\&lt;n&gt;\&lt;user&gt;.json       how often that person ran it, and how often it worked
    ///
    /// Each person writes only files of their own under ratings and runs, so two people never write the
    /// same file; a new item takes the next free number and tries again when somebody else got there first.
    /// </summary>
    public static class SharedLibrary
    {
        public const string EnvironmentVariable = "MCP_SHARED_LIBRARY";
        private static readonly JsonSerializerOptions Indented = new JsonSerializerOptions { WriteIndented = true };

        /// <summary>Set by the add-in: the folder from settings.json, or null.</summary>
        public static Func<string> ConfiguredFolder { get; set; }

        public static string DefaultFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MCP", "SharedLibrary");

        /// <summary>MCP_SHARED_LIBRARY, else SharedLibraryPath in settings.json, else %ProgramData%\MCP\SharedLibrary.</summary>
        public static string Root
        {
            get
            {
                var fromEnvironment = Environment.GetEnvironmentVariable(EnvironmentVariable);
                if (!string.IsNullOrWhiteSpace(fromEnvironment)) return Environment.ExpandEnvironmentVariables(fromEnvironment.Trim());
                var configured = ConfiguredFolder?.Invoke();
                return string.IsNullOrWhiteSpace(configured) ? DefaultFolder : Environment.ExpandEnvironmentVariables(configured.Trim());
            }
        }

        public static string User => Environment.UserName ?? "unknown";

        private static string SafeUser => string.Concat(User.Split(Path.GetInvalidFileNameChars())).ToLowerInvariant();

        /// <summary>A folder of the library, made when missing. Fails with 'shared_library_offline' when it cannot be reached.</summary>
        private static string Folder(params string[] parts)
        {
            // A folder somebody configured is never made here: a mistyped path would quietly start a new,
            // empty library somewhere on a network drive. Only the default folder on this computer is.
            var root = Root;
            if (!string.Equals(root, DefaultFolder, StringComparison.OrdinalIgnoreCase) && !Directory.Exists(root))
                throw Offline(new DirectoryNotFoundException("the folder does not exist; create it, or correct the setting"));

            var path = parts.Aggregate(root, Path.Combine);
            try
            {
                return Directory.CreateDirectory(path).FullName;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException || ex is ArgumentException)
            {
                throw Offline(ex);
            }
        }

        public static McpException Offline(Exception ex) => ScriptError.Create("shared_library_offline",
            $"The shared library folder '{Root}' cannot be reached ({ex.Message}). Carry on with the local library. The folder is set by SharedLibraryPath in %AppData%\\MCP\\settings.json or by the {EnvironmentVariable} environment variable.");

        private static JsonObject Read(string file)
        {
            try
            {
                return JsonNode.Parse(File.ReadAllText(file, Encoding.UTF8)) as JsonObject;
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                Logger.Warn($"Shared library file '{file}' could not be read: {ex.Message}");
                return null;
            }
        }

        private static void Write(string file, JsonObject entry) => File.WriteAllText(file, entry.ToJsonString(Indented), new UTF8Encoding(false));

        public static long IdOf(JsonObject item) => item?["id"] is JsonValue value && value.TryGetValue<long>(out var id) ? id : 0;

        public static int Int(JsonObject o, string key) => o?[key] is JsonValue value && value.TryGetValue<int>(out var n) ? n : 0;

        // ───────────────────────────── items ─────────────────────────────

        /// <summary>Every item this person may see: the public ones and their own.</summary>
        public static List<JsonObject> Visible()
        {
            try
            {
                return Directory.GetFiles(Folder("items"), "*.json").Select(Read)
                    .Where(i => i != null && IdOf(i) > 0 && (CommandLibrary.Text(i, "visibility") != "private" || Mine(i))).OrderBy(IdOf).ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw Offline(ex);
            }
        }

        public static bool Mine(JsonObject item) => string.Equals(CommandLibrary.Text(item, "author"), User, StringComparison.OrdinalIgnoreCase);

        public static JsonObject Get(long id) => Visible().FirstOrDefault(i => IdOf(i) == id);

        /// <summary>The item this person published from a local command or workflow, if any (also when withdrawn).</summary>
        public static JsonObject PublishedFrom(string localId, string kind) =>
            Visible().FirstOrDefault(i => Mine(i) && CommandLibrary.Text(i, "kind") == kind && CommandLibrary.Text(i, "sourceLocalId") == localId);

        /// <summary>Writes an item. A new one (id 0) takes the next free number.</summary>
        public static long Save(JsonObject item)
        {
            var folder = Folder("items");
            try
            {
                var id = IdOf(item);
                if (id > 0)
                {
                    Write(Path.Combine(folder, id.ToString(CultureInfo.InvariantCulture) + ".json"), item);
                    return id;
                }

                for (var attempt = 0; attempt < 25; attempt++)
                {
                    var next = Directory.GetFiles(folder, "*.json").Select(f => long.TryParse(Path.GetFileNameWithoutExtension(f), out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
                    item["id"] = next;
                    try
                    {
                        // CreateNew fails when somebody else took this number in the meantime.
                        using (var stream = new FileStream(Path.Combine(folder, next.ToString(CultureInfo.InvariantCulture) + ".json"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                            writer.Write(item.ToJsonString(Indented));
                        return next;
                    }
                    catch (IOException) when (File.Exists(Path.Combine(folder, next.ToString(CultureInfo.InvariantCulture) + ".json")))
                    {
                        // taken: count again
                    }
                }
                throw ScriptError.Create("shared_library_busy", "The shared library is being written by others. Try again.");
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is DirectoryNotFoundException)
            {
                throw Offline(ex);
            }
        }

        /// <summary>What an item is made of, as one short text: it changes when the code, inputs or steps change.</summary>
        public static string Hash(params string[] parts)
        {
            using (var sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n\u0001\n", parts.Select(p => (p ?? "").Replace("\r\n", "\n").Trim())))).Take(8).Select(b => b.ToString("x2")));
        }

        public static string HashOfCommand(JsonObject entry) => Hash(CommandLibrary.Text(entry, "code"), entry?["parameters"]?.ToJsonString());

        public static string HashOfWorkflow(JsonObject entry) => Hash(entry?["nodes"]?.ToJsonString());

        // ───────────────────────────── ratings and runs ─────────────────────────────

        public static List<JsonObject> Ratings(long id)
        {
            var folder = Path.Combine(Root, "ratings", id.ToString(CultureInfo.InvariantCulture));
            try
            {
                return Directory.Exists(folder) ? Directory.GetFiles(folder, "*.json").Select(Read).Where(r => r != null).ToList() : new List<JsonObject>();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return new List<JsonObject>();
            }
        }

        public static void Rate(long id, int stars, string comment)
        {
            var folder = Folder("ratings", id.ToString(CultureInfo.InvariantCulture));
            try
            {
                Write(Path.Combine(folder, SafeUser + ".json"), new JsonObject
                {
                    ["user"] = User, ["stars"] = stars, ["comment"] = comment ?? "", ["utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
                });
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw Offline(ex);
            }
        }

        /// <summary>Runs and successes of an item, summed over everybody.</summary>
        public static void Runs(long id, out int runs, out int worked)
        {
            runs = worked = 0;
            var folder = Path.Combine(Root, "runs", id.ToString(CultureInfo.InvariantCulture));
            try
            {
                if (!Directory.Exists(folder)) return;
                foreach (var entry in Directory.GetFiles(folder, "*.json").Select(Read).Where(r => r != null))
                {
                    runs += Int(entry, "runs");
                    worked += Int(entry, "worked");
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // counted as none
            }
        }

        /// <summary>
        /// Counts one run of a local command or workflow that came from the shared library. Never fails
        /// the run it counts: an unreachable folder is only logged.
        /// </summary>
        public static void CountRun(JsonObject localEntry, bool worked)
        {
            if (!(localEntry?["sharedId"] is JsonValue value) || !value.TryGetValue<long>(out var id) || id <= 0) return;
            try
            {
                if (!string.Equals(Root, DefaultFolder, StringComparison.OrdinalIgnoreCase) && !Directory.Exists(Root)) return;
                var file = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "runs", id.ToString(CultureInfo.InvariantCulture))).FullName, SafeUser + ".json");
                var mine = (File.Exists(file) ? Read(file) : null) ?? new JsonObject { ["user"] = User };
                mine["runs"] = Int(mine, "runs") + 1;
                mine["worked"] = Int(mine, "worked") + (worked ? 1 : 0);
                mine["lastUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                Write(file, mine);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException || ex is ArgumentException)
            {
                Logger.Warn($"A run of shared item {id} was not counted: {ex.Message}");
            }
        }

        /// <summary>An item as a search hit: what it is, who made it, how it is rated and how it runs.</summary>
        public static Dictionary<string, object> Summary(JsonObject item, string installedAs)
        {
            var id = IdOf(item);
            var ratings = Ratings(id);
            Runs(id, out var runs, out var worked);
            var row = new Dictionary<string, object>
            {
                ["id"] = id,
                ["kind"] = CommandLibrary.Text(item, "kind"),
                ["name"] = CommandLibrary.Text(item, "name"),
                ["intent"] = CommandLibrary.Text(item, "intent") ?? "",
                ["description"] = CommandLibrary.Text(item, "description") ?? "",
                ["group"] = CommandLibrary.Text(item, "group") ?? "",
                ["author"] = CommandLibrary.Text(item, "author"),
                ["version"] = Math.Max(1, Int(item, "version")),
                ["updatedUtc"] = CommandLibrary.Text(item, "updatedUtc"),
                ["rating"] = ratings.Count == 0 ? (object)null : Math.Round(ratings.Average(r => (double)Int(r, "stars")), 1),
                ["ratingCount"] = ratings.Count,
                ["runs"] = runs,
                ["successRate"] = runs == 0 ? (object)null : Math.Round((double)worked / runs, 2)
            };
            if (CommandLibrary.Text(item, "visibility") == "private") row["visibility"] = "private";
            if (installedAs != null) row["installedAs"] = installedAs;
            return row;
        }

        // ───────────────────────────── search ─────────────────────────────

        private static readonly HashSet<string> Small = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "a", "an", "the", "to", "of", "in", "on", "by", "for", "and", "or", "with", "from", "all", "my", "me", "is", "it", "that", "this", "as", "at", "be"
        };

        public static List<string> Words(string text) =>
            new string((text ?? "").ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
                .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1 && !Small.Contains(w)).Distinct().ToList();

        /// <summary>How well an item answers the words asked for: the name counts most, then intent and tags, then the rest.</summary>
        public static int Score(JsonObject item, List<string> words)
        {
            if (words.Count == 0) return 1;
            int In(string key, int weight) =>
                words.Count(w => Words(CommandLibrary.Text(item, key)).Any(have => have == w || (w.Length > 3 && (have.StartsWith(w) || w.StartsWith(have) && have.Length > 3)))) * weight;
            return In("name", 3) + In("intent", 2) + In("tags", 2) + In("description", 1) + In("group", 1);
        }

        // ───────────────────────────── differences ─────────────────────────────

        /// <summary>The lines that differ between two texts: '- ' only in the first, '+ ' only in the second. Null when they are the same.</summary>
        public static List<string> Diff(string first, string second, int most = 120)
        {
            var a = (first ?? "").Replace("\r\n", "\n").Split('\n');
            var b = (second ?? "").Replace("\r\n", "\n").Split('\n');
            if (a.SequenceEqual(b)) return null;
            if ((long)a.Length * b.Length > 4000000) return new List<string> { $"(too long to compare line by line: {a.Length} and {b.Length} lines)" };

            // Longest common run of lines, then walk it.
            var common = new int[a.Length + 1, b.Length + 1];
            for (var i = a.Length - 1; i >= 0; i--)
                for (var j = b.Length - 1; j >= 0; j--)
                    common[i, j] = a[i] == b[j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);

            var lines = new List<string>();
            int x = 0, y = 0;
            while (x < a.Length || y < b.Length)
            {
                if (x < a.Length && y < b.Length && a[x] == b[y])
                {
                    x++;
                    y++;
                }
                else if (y < b.Length && (x == a.Length || common[x, y + 1] > common[x + 1, y])) lines.Add($"+ {y + 1}: {b[y++]}");
                else lines.Add($"- {x + 1}: {a[x++]}");
            }
            if (lines.Count > most)
            {
                var more = lines.Count - most;
                lines = lines.Take(most).ToList();
                lines.Add($"... and {more} more changed lines");
            }
            return lines;
        }
    }
}
