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
    /// A folder of JSON entries under %AppData%\MCP\Library\&lt;name&gt;\, one file per id. Workflows, apps
    /// and recordings are kept this way. No Revit API here.
    /// </summary>
    public sealed class JsonStore
    {
        private static readonly JsonSerializerOptions Indented = new JsonSerializerOptions { WriteIndented = true };
        private readonly string _name;

        public JsonStore(string name)
        {
            _name = name;
        }

        public string Folder =>
            Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MCP", "Library", _name)).FullName;

        private string FileOf(string id) => Path.Combine(Folder, id + ".json");

        /// <summary>Every entry, by name.</summary>
        public List<JsonObject> All() =>
            Directory.GetFiles(Folder, "*.json").Select(Read).Where(e => e != null)
                .OrderBy(e => CommandLibrary.Text(e, "name"), StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>An entry by id, else by exact name (case does not matter).</summary>
        public JsonObject Find(string idOrName)
        {
            if (string.IsNullOrWhiteSpace(idOrName)) return null;
            var wanted = idOrName.Trim();
            if (CommandLibrary.IsId(wanted) && File.Exists(FileOf(wanted))) return Read(FileOf(wanted));
            return All().FirstOrDefault(e => string.Equals(CommandLibrary.Text(e, "name"), wanted, StringComparison.OrdinalIgnoreCase));
        }

        public void Save(JsonObject entry)
        {
            var id = CommandLibrary.Text(entry, "id");
            if (!CommandLibrary.IsId(id)) throw new InvalidOperationException("An entry needs a 32-character id.");
            File.WriteAllText(FileOf(id), entry.ToJsonString(Indented), new UTF8Encoding(false));
        }

        public bool Delete(string id)
        {
            if (!CommandLibrary.IsId(id) || !File.Exists(FileOf(id))) return false;
            File.Delete(FileOf(id));
            return true;
        }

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
    }
}
