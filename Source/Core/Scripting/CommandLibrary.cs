using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MCP.Core.Scripting
{
    /// <summary>
    /// The user's saved commands, as files: %AppData%\MCP\Library\Commands\&lt;id&gt;.json.
    /// Overwriting keeps the earlier version (History\&lt;id&gt;\, newest 20). Deleting moves the file to
    /// Deleted\, where it stays 30 days. No Revit API here.
    /// </summary>
    public static class CommandLibrary
    {
        private const int KeptVersions = 20;
        private const int BinDays = 30;
        private static readonly JsonSerializerOptions Indented = new JsonSerializerOptions { WriteIndented = true };

        public static string Folder
        {
            get
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MCP", "Library", "Commands");
                Directory.CreateDirectory(folder);
                return folder;
            }
        }

        private static string BinFolder => Directory.CreateDirectory(Path.Combine(Folder, "Deleted")).FullName;

        private static string HistoryFolder(string id) => Path.Combine(Folder, "History", id);

        private static string FileOf(string folder, string id) => Path.Combine(folder, id + ".json");

        public static List<JsonObject> All() => ReadFolder(Folder);

        public static List<JsonObject> Deleted()
        {
            // Entries past their 30 days leave the bin when it is looked at.
            foreach (var file in Directory.GetFiles(BinFolder, "*.json"))
                if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-BinDays)) TryDelete(file);
            return ReadFolder(BinFolder);
        }

        private static List<JsonObject> ReadFolder(string folder) =>
            Directory.GetFiles(folder, "*.json").Select(Read).Where(e => e != null)
                .OrderBy(e => Text(e, "name"), StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>A saved command by id, else by exact name (case does not matter).</summary>
        public static JsonObject Find(string idOrName)
        {
            if (string.IsNullOrWhiteSpace(idOrName)) return null;
            var wanted = idOrName.Trim();
            if (IsId(wanted) && File.Exists(FileOf(Folder, wanted))) return Read(FileOf(Folder, wanted));
            return All().FirstOrDefault(e => string.Equals(Text(e, "name"), wanted, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Writes a command. An existing one is first copied to its history.</summary>
        public static void Save(JsonObject entry)
        {
            var id = Text(entry, "id");
            var file = FileOf(Folder, id);
            if (File.Exists(file))
            {
                var history = Directory.CreateDirectory(HistoryFolder(id)).FullName;
                File.Copy(file, Path.Combine(history, DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".json"), true);
                foreach (var old in Directory.GetFiles(history, "*.json").OrderByDescending(f => f).Skip(KeptVersions)) TryDelete(old);
            }
            Write(file, entry);
        }

        /// <summary>Earlier versions, newest first: version 1 is the one before the current.</summary>
        public static List<JsonObject> History(string id)
        {
            var folder = HistoryFolder(id);
            if (!Directory.Exists(folder)) return new List<JsonObject>();
            return Directory.GetFiles(folder, "*.json").OrderByDescending(f => f).Select(f =>
            {
                var entry = Read(f);
                if (entry != null) entry["savedUtc"] = File.GetLastWriteTimeUtc(f).ToString("o");
                return entry;
            }).Where(e => e != null).ToList();
        }

        public static bool MoveToBin(string id)
        {
            var file = FileOf(Folder, id);
            if (!File.Exists(file)) return false;
            var target = FileOf(BinFolder, id);
            TryDelete(target);
            File.Move(file, target);
            File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
            return true;
        }

        public static JsonObject RestoreFromBin(string id)
        {
            var file = FileOf(BinFolder, id);
            if (!IsId(id) || !File.Exists(file)) return null;
            var target = FileOf(Folder, id);
            if (File.Exists(target)) return null;
            File.Move(file, target);
            return Read(target);
        }

        public static string NewId() => Guid.NewGuid().ToString("N");

        /// <summary>Ids are 32 hex characters; anything else never becomes part of a path.</summary>
        public static bool IsId(string text) =>
            text != null && text.Length == 32 && text.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

        public static string Text(JsonObject entry, string key) =>
            entry != null && entry[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

        public static bool Flag(JsonObject entry, string key) =>
            entry != null && entry[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

        private static JsonObject Read(string file)
        {
            try
            {
                return JsonNode.Parse(File.ReadAllText(file, Encoding.UTF8)) as JsonObject;
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                Logger.Warn($"Library file '{file}' could not be read: {ex.Message}");
                return null;
            }
        }

        private static void Write(string file, JsonObject entry) =>
            File.WriteAllText(file, entry.ToJsonString(Indented), new UTF8Encoding(false));

        private static void TryDelete(string file)
        {
            try
            {
                if (File.Exists(file)) File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Logger.Warn($"Could not remove '{file}': {ex.Message}");
            }
        }
    }
}
