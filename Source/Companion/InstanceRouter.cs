using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace MCP.Companion
{
    /// <summary>
    /// Finds the Revit sessions that have the MCP connection started and decides which one a call goes to.
    ///
    /// Each session listens on its own port and writes %AppData%\MCP\instances\&lt;pid&gt;.json while it does.
    /// With one session every call goes there. With several, the client picks one with
    /// select_revit_instance; until it does, calls are refused with an instruction to choose.
    /// </summary>
    internal sealed class InstanceRouter : IDisposable
    {
        internal sealed class Instance
        {
            public int Pid { get; set; }
            public int Port { get; set; }
            public string RevitVersion { get; set; }
            public string AddinVersion { get; set; }

            public string Url => $"http://localhost:{Port}/mcp/";
        }

        public const string NotReachable =
            "Could not reach Revit. Make sure Revit is open and the MCP connection is started " +
            "(BIM Tools tab → AI → MCP Start / Stop).";

        private static readonly string Folder =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MCP", "instances");

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        private readonly HttpClient _health = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        private readonly string _token = Environment.GetEnvironmentVariable("MCP_TOKEN");
        private readonly object _gate = new object();
        private readonly Dictionary<int, McpHttpClient> _clients = new Dictionary<int, McpHttpClient>();
        private readonly HashSet<int> _greeted = new HashSet<int>();
        private int? _selectedPid;

        /// <summary>The client's own initialize message, replayed to each session the first time it is used.</summary>
        public string InitializeMessage { get; set; }

        /// <summary>The sessions running now, lowest port first.</summary>
        public List<Instance> Read()
        {
            var list = new List<Instance>();
            if (!Directory.Exists(Folder)) return list;

            foreach (var file in Directory.GetFiles(Folder, "*.json"))
            {
                try
                {
                    var instance = JsonSerializer.Deserialize<Instance>(File.ReadAllText(file), Json);
                    if (instance != null && instance.Port > 0 && IsAlive(instance.Pid)) list.Add(instance);
                }
                catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
                {
                    // half-written by a session that is starting: it will be there on the next read
                }
            }
            return list.OrderBy(i => i.Port).ToList();
        }

        /// <summary>The session a call goes to, or the reason there is none.</summary>
        public Instance Resolve(out string error)
        {
            error = null;
            var instances = Read();
            if (instances.Count == 0)
            {
                error = NotReachable;
                return null;
            }

            lock (_gate)
            {
                if (_selectedPid.HasValue)
                {
                    var selected = instances.FirstOrDefault(i => i.Pid == _selectedPid.Value);
                    if (selected != null) return selected;
                    _selectedPid = null; // that Revit was closed
                }
            }

            if (instances.Count == 1) return instances[0];

            error = $"{instances.Count} Revit sessions have the MCP connection started and none is selected. " +
                    "Call list_revit_instances, then select_revit_instance with the pid of the one to work in.";
            return null;
        }

        /// <summary>Any running session: for questions every session answers the same way (tools/list, initialize).</summary>
        public Instance Any()
        {
            var instance = Resolve(out _);
            return instance ?? Read().FirstOrDefault();
        }

        public bool Select(int pid, out Instance instance)
        {
            instance = Read().FirstOrDefault(i => i.Pid == pid);
            if (instance == null) return false;
            lock (_gate) _selectedPid = pid;
            return true;
        }

        /// <summary>The HTTP client for a session, introduced to it with the client's initialize on first use.</summary>
        public async Task<McpHttpClient> ClientForAsync(Instance instance, bool greet)
        {
            McpHttpClient client;
            bool first;
            lock (_gate)
            {
                if (!_clients.TryGetValue(instance.Port, out client))
                    _clients[instance.Port] = client = new McpHttpClient(instance.Url);
                first = greet && !_greeted.Contains(instance.Port) && InitializeMessage != null;
                if (first) _greeted.Add(instance.Port);
            }

            if (first)
            {
                try
                {
                    await client.SendRawAsync(InitializeMessage).ConfigureAwait(false);
                    await client.NotifyAsync("notifications/initialized").ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
                {
                    lock (_gate) _greeted.Remove(instance.Port);
                }
            }
            return client;
        }

        public void MarkGreeted(Instance instance)
        {
            lock (_gate) _greeted.Add(instance.Port);
        }

        /// <summary>The list_revit_instances answer: each session's live state from its /health.</summary>
        public async Task<JsonObject> DescribeAllAsync()
        {
            var instances = Read();
            int? selected;
            lock (_gate) selected = _selectedPid;
            if (!selected.HasValue && instances.Count == 1) selected = instances[0].Pid;

            var array = new JsonArray();
            foreach (var instance in instances)
            {
                var entry = await HealthAsync(instance).ConfigureAwait(false) ?? new JsonObject
                {
                    ["pid"] = instance.Pid,
                    ["revitVersion"] = instance.RevitVersion,
                    ["port"] = instance.Port,
                    ["selected"] = false,
                    ["busy"] = true,
                    ["addinVersion"] = instance.AddinVersion
                };
                entry["selected"] = selected == instance.Pid;
                array.Add(entry);
            }
            return new JsonObject { ["instances"] = array };
        }

        private async Task<JsonObject> HealthAsync(Instance instance)
        {
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, instance.Url + "health"))
                {
                    if (!string.IsNullOrEmpty(_token)) request.Headers.TryAddWithoutValidation("X-MCP-Token", _token);
                    using (var response = await _health.SendAsync(request).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode) return null;
                        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        return (JsonNode.Parse(body) as JsonObject)?["instance"]?.DeepClone() as JsonObject;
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

        public void Dispose()
        {
            _health.Dispose();
            lock (_gate)
            {
                foreach (var client in _clients.Values) client.Dispose();
                _clients.Clear();
            }
        }
    }
}
