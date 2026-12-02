using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using MCP.Core;

namespace MCP.Services
{
    /// <summary>Connection instructions / configuration for Claude Desktop and Claude Code.</summary>
    public interface IClaudeSetupService
    {
        /// <summary>Full path of MCP.Companion.exe (stdio bridge + chat companion), next to MCP.dll.</summary>
        string CompanionPath { get; }

        bool CompanionExists { get; }

        /// <summary>Command to register the endpoint in Claude Code (HTTP transport, no bridge needed).</summary>
        string ClaudeCodeCommand { get; }

        /// <summary>The "mcpServers" JSON block for claude_desktop_config.json.</summary>
        string ClaudeDesktopSnippet { get; }

        /// <summary>Config files that will be updated by <see cref="AddToClaudeDesktop"/>.</summary>
        IReadOnlyList<string> ClaudeDesktopConfigPaths { get; }

        /// <summary>Adds/updates the "revit" server in Claude Desktop's config (backup kept). Returns the files written.</summary>
        IReadOnlyList<string> AddToClaudeDesktop();

        /// <summary>
        /// Runs the same path Claude Desktop uses (MCP.Companion.exe → endpoint → Revit main thread) and checks
        /// Claude Desktop's configuration. Never throws; failures are reported as steps.
        /// </summary>
        Task<IReadOnlyList<ConnectionStep>> TestConnectionAsync();
    }

    /// <summary>One line of the connection test.</summary>
    public sealed class ConnectionStep
    {
        public string Name { get; set; }
        public bool Ok { get; set; }
        public long Ms { get; set; }
        public string Detail { get; set; }
    }

    public sealed class ClaudeSetupService : IClaudeSetupService
    {
        public const string ServerName = "revit";

        private readonly Func<string> _endpoint;

        public ClaudeSetupService(Func<string> endpoint) => _endpoint = endpoint;

        /// <summary>The companion lives in a "Companion" sub-folder so its own dependencies never mix with the add-in's.</summary>
        public string CompanionPath =>
            Path.Combine(Path.GetDirectoryName(typeof(ClaudeSetupService).Assembly.Location) ?? string.Empty, "Companion", "MCP.Companion.exe");

        public bool CompanionExists => File.Exists(CompanionPath);

        private static string Token => McpHost.IsInitialised ? McpHost.Current.Settings.AuthToken : null;

        public string ClaudeCodeCommand
        {
            get
            {
                var cmd = $"claude mcp add --transport http {ServerName} {_endpoint()}";
                if (!string.IsNullOrEmpty(Token)) cmd += $" --header \"X-MCP-Token: {Token}\"";
                return cmd;
            }
        }

        public string ClaudeDesktopSnippet
        {
            get
            {
                var root = new JsonObject { ["mcpServers"] = new JsonObject { [ServerName] = ServerEntry() } };
                return root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            }
        }

        public IReadOnlyList<string> ClaudeDesktopConfigPaths
        {
            get
            {
                var paths = new List<string>
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude", "claude_desktop_config.json")
                };

                // Microsoft Store (MSIX) installs of Claude Desktop keep their config in the package's virtualised AppData.
                var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
                try
                {
                    if (Directory.Exists(packages))
                        paths.AddRange(Directory.GetDirectories(packages, "Claude_*")
                            .Select(d => Path.Combine(d, "LocalCache", "Roaming", "Claude", "claude_desktop_config.json")));
                }
                catch (Exception ex)
                {
                    Logger.Warn("Could not scan for Microsoft Store Claude installs: " + ex.Message);
                }
                return paths;
            }
        }

        public IReadOnlyList<string> AddToClaudeDesktop()
        {
            if (!CompanionExists)
                throw new FileNotFoundException("Companion\\MCP.Companion.exe was not found next to MCP.dll. Rebuild the solution.", CompanionPath);

            var written = new List<string>();
            foreach (var path in ClaudeDesktopConfigPaths)
            {
                // Only touch Store-install folders that exist; always create the classic one.
                var dir = Path.GetDirectoryName(path);
                if (written.Count > 0 && !Directory.Exists(dir)) continue;
                Directory.CreateDirectory(dir);

                JsonObject root = null;
                if (File.Exists(path))
                {
                    var text = File.ReadAllText(path);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        root = JsonNode.Parse(text) as JsonObject
                               ?? throw new InvalidDataException($"{path} is not a JSON object; fix or delete it first.");
                    }
                    File.Copy(path, path + ".bak", overwrite: true);
                }

                root = root ?? new JsonObject();
                if (!(root["mcpServers"] is JsonObject servers))
                {
                    servers = new JsonObject();
                    root["mcpServers"] = servers;
                }
                servers[ServerName] = ServerEntry();

                File.WriteAllText(path, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                written.Add(path);
                Logger.Info("Claude Desktop config updated: " + path);
            }
            return written;
        }

        public async Task<IReadOnlyList<ConnectionStep>> TestConnectionAsync()
        {
            var steps = new List<ConnectionStep> { CheckDesktopConfig() };

            if (!CompanionExists)
            {
                steps.Add(new ConnectionStep { Name = "Companion", Ok = false, Detail = "Not found: " + CompanionPath + ". Rebuild the solution." });
                return steps;
            }

            try
            {
                var start = new ProcessStartInfo
                {
                    FileName = CompanionPath,
                    Arguments = $"diagnose --url \"{_endpoint()}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    WorkingDirectory = Path.GetDirectoryName(CompanionPath)
                };
                if (!string.IsNullOrEmpty(Token)) start.EnvironmentVariables["MCP_TOKEN"] = Token;

                using (var process = Process.Start(start))
                {
                    // Read on a worker thread: the Revit main thread must stay free to run the tools/call step.
                    var output = await Task.Run(() => process.StandardOutput.ReadToEnd()).ConfigureAwait(true);
                    await Task.Run(() => process.WaitForExit(5000)).ConfigureAwait(true);

                    foreach (var line in output.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        try
                        {
                            using (var doc = JsonDocument.Parse(line))
                            {
                                var r = doc.RootElement;
                                steps.Add(new ConnectionStep
                                {
                                    Name = Describe(r.GetProperty("step").GetString()),
                                    Ok = r.GetProperty("ok").GetBoolean(),
                                    Ms = r.GetProperty("ms").GetInt64(),
                                    Detail = r.GetProperty("detail").GetString()
                                });
                            }
                        }
                        catch (JsonException)
                        {
                            // ignore non-JSON output
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                steps.Add(new ConnectionStep { Name = "Companion", Ok = false, Detail = "Could not start MCP.Companion.exe: " + ex.Message });
            }

            foreach (var step in steps) Logger.Info($"Connection test – {step.Name}: {(step.Ok ? "OK" : "FAILED")} ({step.Ms} ms) {step.Detail}");
            return steps;
        }

        private static string Describe(string step)
        {
            switch (step)
            {
                case "initialize": return "Connect to endpoint";
                case "tools/list": return "List Revit tools";
                case "tools/call": return "Run a tool in Revit";
                default: return step;
            }
        }

        /// <summary>Does Claude Desktop's config launch the companion of THIS add-in build?</summary>
        private ConnectionStep CheckDesktopConfig()
        {
            var step = new ConnectionStep { Name = "Claude Desktop config" };
            try
            {
                foreach (var path in ClaudeDesktopConfigPaths.Where(File.Exists))
                {
                    var command = (JsonNode.Parse(File.ReadAllText(path)) as JsonObject)?["mcpServers"]?[ServerName]?["command"]?.GetValue<string>();
                    if (command == null) continue;

                    if (!File.Exists(command))
                    {
                        step.Detail = $"\"revit\" points at a missing file: {command}. Click Add to Claude Desktop.";
                        return step;
                    }
                    if (!string.Equals(Path.GetFullPath(command), Path.GetFullPath(CompanionPath), StringComparison.OrdinalIgnoreCase))
                    {
                        step.Ok = true;
                        step.Detail = $"Uses {command} (another build than this Revit session; it still works while it exists). Click Add to Claude Desktop to switch.";
                        return step;
                    }
                    step.Ok = true;
                    step.Detail = "\"revit\" server configured in " + path + ". Restart Claude Desktop after changes.";
                    return step;
                }
                step.Detail = "No \"revit\" server in Claude Desktop's config. Click Add to Claude Desktop.";
            }
            catch (Exception ex)
            {
                step.Detail = "Could not read Claude Desktop's config: " + ex.Message;
            }
            return step;
        }

        private JsonObject ServerEntry()
        {
            var entry = new JsonObject
            {
                ["command"] = CompanionPath,
                ["args"] = new JsonArray("bridge", "--url", _endpoint())
            };
            if (!string.IsNullOrEmpty(Token)) entry["env"] = new JsonObject { ["MCP_TOKEN"] = Token };
            return entry;
        }
    }
}
