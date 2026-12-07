using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using MCP.Core.Compat;

namespace MCP.Core.Server
{
    /// <summary>
    /// Several Revit sessions can run the add-in at once, each on its own port. Every session writes
    ///     %AppData%\MCP\instances\&lt;pid&gt;.json   { pid, port, revitVersion, addinVersion }
    /// while its endpoint is listening. The bridge (MCP.Companion.exe) and the other sessions read
    /// that folder to find each other, then ask each one's /health for its live state.
    /// A file whose process no longer exists is a leftover from a crash and is deleted on sight.
    /// </summary>
    internal static class InstanceRegistry
    {
        internal sealed class Entry
        {
            public int Pid { get; set; }
            public int Port { get; set; }
            public string RevitVersion { get; set; }
            public string AddinVersion { get; set; }
        }

        public static string Folder { get; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MCP", "instances");

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };

        public static void Register(int port)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                var entry = new Entry
                {
                    Pid = SessionState.ProcessId,
                    Port = port,
                    RevitVersion = SessionState.RevitVersion,
                    AddinVersion = SessionState.AddinVersion
                };
                File.WriteAllText(PathOf(entry.Pid), JsonCompat.Serialize(entry, indented: true));
            }
            catch (Exception ex)
            {
                Logger.Error("Could not write the instance file; other sessions and the bridge will not see this one.", ex);
            }
        }

        public static void Unregister()
        {
            try
            {
                var path = PathOf(SessionState.ProcessId);
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                Logger.Warn("Could not delete the instance file: " + ex.Message);
            }
        }

        /// <summary>The sessions that are running now, lowest port first.</summary>
        public static List<Entry> Read()
        {
            var entries = new List<Entry>();
            if (!Directory.Exists(Folder)) return entries;

            foreach (var file in Directory.GetFiles(Folder, "*.json"))
            {
                try
                {
                    var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(file), JsonCompat.Options);
                    if (entry == null || entry.Port <= 0) continue;
                    if (IsAlive(entry.Pid)) entries.Add(entry);
                    else File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
                {
                    // Being written by a session that is starting, or not ours to delete: skip it this time.
                }
            }
            return entries.OrderBy(e => e.Port).ToList();
        }

        /// <summary>
        /// One entry per running session for list_revit_instances. This session answers from memory;
        /// the others are asked over HTTP and reported as busy when they do not answer in time.
        /// </summary>
        public static async Task<List<Dictionary<string, object>>> DescribeAllAsync(int ownPort, string token)
        {
            var result = new List<Dictionary<string, object>>();
            var entries = Read();
            if (entries.All(e => e.Pid != SessionState.ProcessId))
                entries.Add(new Entry { Pid = SessionState.ProcessId, Port = ownPort });

            foreach (var entry in entries.OrderBy(e => e.Port))
            {
                if (entry.Pid == SessionState.ProcessId)
                {
                    result.Add(SessionState.Describe(ownPort, selected: true));
                    continue;
                }

                var described = await AskAsync(entry, token).ConfigureAwait(false);
                result.Add(described ?? new Dictionary<string, object>
                {
                    ["pid"] = entry.Pid,
                    ["revitVersion"] = entry.RevitVersion,
                    ["port"] = entry.Port,
                    ["selected"] = false,
                    ["busy"] = true,
                    ["addinVersion"] = entry.AddinVersion
                });
            }
            return result;
        }

        private static async Task<Dictionary<string, object>> AskAsync(Entry entry, string token)
        {
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, $"http://localhost:{entry.Port}/mcp/health"))
                {
                    if (!string.IsNullOrEmpty(token)) request.Headers.TryAddWithoutValidation("X-MCP-Token", token);
                    using (var response = await Http.SendAsync(request).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode) return null;
                        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        var root = JsonCompat.Parse(body);
                        if (!root.TryGetProperty("instance", out var instance) || instance.ValueKind != JsonValueKind.Object) return null;

                        var dict = new Dictionary<string, object>();
                        foreach (var property in instance.EnumerateObject())
                            dict[property.Name] = property.Name == "selected" ? (object)false : property.Value.Clone();
                        return dict;
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException || ex is JsonException)
            {
                return null;
            }
        }

        private static bool IsAlive(int pid)
        {
            try
            {
                using (var process = Process.GetProcessById(pid))
                    return !process.HasExited;
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return true; // exists, but belongs to another user
            }
        }

        private static string PathOf(int pid) => Path.Combine(Folder, pid + ".json");
    }
}
