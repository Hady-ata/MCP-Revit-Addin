using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using MCP.Core;

namespace MCP.Services
{
    /// <summary>
    /// Registers this add-in's bridge with Claude Desktop and Claude Code, so nobody has to do it by
    /// hand. Runs each time the add-in starts and only writes when something is missing or out of date.
    /// </summary>
    public interface IClaudeSetupService
    {
        /// <summary>Full path of MCP.Companion.exe (stdio bridge + chat companion), next to MCP.dll.</summary>
        string CompanionPath { get; }

        bool CompanionExists { get; }

        /// <summary>One line per Claude app saying how the last registration went.</summary>
        string Status { get; }

        /// <summary>Raised when <see cref="Status"/> changes. May come from a background thread.</summary>
        event EventHandler StatusChanged;

        /// <summary>Checks both Claude apps and registers the bridge where needed. Never throws.</summary>
        void EnsureRegistered();
    }

    public sealed class ClaudeSetupService : IClaudeSetupService
    {
        /// <summary>Name of the server in the Claude apps.</summary>
        public const string ServerName = "revit";

        /// <summary>Name used in Claude Code when "revit" already belongs to another product there.</summary>
        public const string FallbackName = "revit-mcp-addin";

        private const string CompanionFile = "MCP.Companion.exe";

        private readonly Func<string> _token;
        private string _status = "Claude setup has not run yet.";

        /// <param name="token">Returns the optional endpoint token (X-MCP-Token), or null.</param>
        public ClaudeSetupService(Func<string> token = null)
        {
            _token = token ?? (() => null);
            CompanionPath = Path.Combine(
                Path.GetDirectoryName(typeof(ClaudeSetupService).Assembly.Location) ?? string.Empty, "Companion", CompanionFile);
            DesktopConfigPaths = FindDesktopConfigPaths;
            ClaudeCodeConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json");
            RunClaudeCli = RunCli;
        }

        /// <summary>The companion lives in a "Companion" sub-folder so its own dependencies never mix with the add-in's.</summary>
        public string CompanionPath { get; set; }

        public bool CompanionExists => File.Exists(CompanionPath);

        /// <summary>Claude Desktop config files to look at. Replaceable for tests.</summary>
        public Func<IReadOnlyList<string>> DesktopConfigPaths { get; set; }

        /// <summary>Claude Code's settings file, read only to see what is registered. Replaceable for tests.</summary>
        public string ClaudeCodeConfigPath { get; set; }

        /// <summary>Runs the Claude Code command line with the given arguments; returns null on success, else the reason.</summary>
        public Func<string, string> RunClaudeCli { get; set; }

        public string Status
        {
            get => _status;
            private set
            {
                _status = value;
                StatusChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public event EventHandler StatusChanged;

        public void EnsureRegistered()
        {
            var lines = new List<string>();
            try
            {
                if (!CompanionExists)
                {
                    lines.Add("Not set up: Companion\\" + CompanionFile + " is missing next to MCP.dll. Build the add-in again.");
                }
                else
                {
                    lines.Add("Claude Desktop: " + Safe(RegisterDesktop));
                    lines.Add("Claude Code: " + Safe(RegisterClaudeCode));
                }
            }
            catch (Exception ex)
            {
                lines.Add("Claude setup failed: " + ex.Message);
            }
            foreach (var line in lines) Logger.Info(line);
            Status = string.Join(Environment.NewLine, lines);
        }

        private static string Safe(Func<string> step)
        {
            try { return step(); }
            catch (Exception ex)
            {
                Logger.Error("Claude setup step failed.", ex);
                return "not set up (" + ex.Message + ")";
            }
        }

        // ───────────────────────────── Claude Desktop ─────────────────────────────

        private string RegisterDesktop()
        {
            var found = 0;
            var written = 0;
            foreach (var path in DesktopConfigPaths())
            {
                // A missing folder means that kind of Claude Desktop install is not on this computer.
                var dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                found++;

                JsonObject root = null;
                if (File.Exists(path))
                {
                    var text = File.ReadAllText(path);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        root = JsonNode.Parse(text) as JsonObject;
                        if (root == null) return "not set up (" + path + " is not a JSON object; fix or delete it).";
                    }
                }

                root = root ?? new JsonObject();
                var servers = root["mcpServers"] as JsonObject;
                if (servers != null && IsCurrent(servers[ServerName])) continue;

                if (servers == null)
                {
                    servers = new JsonObject();
                    root["mcpServers"] = servers;
                }
                servers[ServerName] = ServerEntry();

                if (File.Exists(path)) File.Copy(path, path + ".bak", overwrite: true);
                File.WriteAllText(path, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                written++;
                Logger.Info("Claude Desktop config updated: " + path);
            }

            if (found == 0) return "not installed on this computer.";
            return written > 0
                ? "set up as \"" + ServerName + "\". Quit Claude Desktop completely (also from the system tray) and start it again."
                : "registered as \"" + ServerName + "\".";
        }

        private static IReadOnlyList<string> FindDesktopConfigPaths()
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

        // ───────────────────────────── Claude Code ─────────────────────────────

        private string RegisterClaudeCode()
        {
            if (!File.Exists(ClaudeCodeConfigPath)) return "not installed on this computer.";

            // The settings file is only read here. Claude Code rewrites it while it runs, so changes
            // go through its own command line.
            var root = JsonNode.Parse(File.ReadAllText(ClaudeCodeConfigPath)) as JsonObject;
            var servers = root?["mcpServers"] as JsonObject;

            // "revit" may already be another product's server on this computer: leave that one alone.
            var name = ServerName;
            var existing = servers?[name];
            if (existing != null && !IsOurs(existing))
            {
                name = FallbackName;
                existing = servers[name];
            }

            if (IsCurrent(existing)) return "registered as \"" + name + "\".";

            if (existing != null)
            {
                var removed = RunClaudeCli("mcp remove --scope user " + name);
                if (removed != null) return "not set up (could not replace the old entry: " + removed + ")";
            }

            var args = "mcp add --scope user";
            var token = _token();
            if (!string.IsNullOrEmpty(token)) args += " --env " + Quote("MCP_TOKEN=" + token);
            args += " " + name + " -- " + Quote(CompanionPath) + " bridge";

            var problem = RunClaudeCli(args);
            return problem == null
                ? "set up as \"" + name + "\". It shows in new Claude Code sessions."
                : "not set up (" + problem + ")";
        }

        private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";

        private static string RunCli(string arguments)
        {
            var cli = FindCli();
            if (cli == null) return "the claude command was not found";

            var info = new ProcessStartInfo
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true
            };
            if (cli.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                info.FileName = cli;
                info.Arguments = arguments;
            }
            else
            {
                // npm installs a .cmd shim, which only the command interpreter can start.
                info.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
                info.Arguments = "/c \"\"" + cli + "\" " + arguments + "\"";
            }

            using (var process = Process.Start(info))
            {
                process.StandardInput.Close();
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(30000))
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    return "the claude command did not answer in 30 s";
                }
                if (process.ExitCode == 0) return null;
                var text = (error.Result + " " + output.Result).Trim();
                return text.Length == 0 ? "the claude command failed with code " + process.ExitCode : text;
            }
        }

        private static string FindCli()
        {
            var candidates = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe")
            };
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    candidates.Add(Path.Combine(dir.Trim(), "claude.exe"));
                    candidates.Add(Path.Combine(dir.Trim(), "claude.cmd"));
                }
                catch (ArgumentException)
                {
                    // a PATH entry with characters a path cannot hold
                }
            }
            return candidates.FirstOrDefault(File.Exists);
        }

        // ───────────────────────────── entries ─────────────────────────────

        private JsonObject ServerEntry()
        {
            var entry = new JsonObject
            {
                ["command"] = CompanionPath,
                // No --url: the bridge finds the running Revit sessions itself, so the entry stays valid
                // when a session ends up on another port.
                ["args"] = new JsonArray("bridge")
            };
            var token = _token();
            if (!string.IsNullOrEmpty(token)) entry["env"] = new JsonObject { ["MCP_TOKEN"] = token };
            return entry;
        }

        /// <summary>True when the entry was made by this add-in, in any of the forms it has used.</summary>
        private static bool IsOurs(JsonNode node)
        {
            var entry = node as JsonObject;
            if (entry == null) return false;

            var command = Text(entry["command"]);
            if (command != null && string.Equals(Path.GetFileName(command), CompanionFile, StringComparison.OrdinalIgnoreCase))
                return true;

            // The older setup registered the endpoint itself: http://localhost:<port>/mcp/
            var url = Text(entry["url"]);
            return url != null
                   && url.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase)
                   && url.TrimEnd('/').EndsWith("/mcp", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when the entry already starts a working bridge that finds the sessions by itself.
        /// A bridge deployed for another Revit year counts, as long as it is not older than this one,
        /// so two Revit versions do not keep rewriting each other's entry.
        /// </summary>
        private bool IsCurrent(JsonNode node)
        {
            var entry = node as JsonObject;
            if (entry == null) return false;

            var command = Text(entry["command"]);
            if (command == null || !string.Equals(Path.GetFileName(command), CompanionFile, StringComparison.OrdinalIgnoreCase)) return false;
            if (!File.Exists(command)) return false;

            var args = entry["args"] as JsonArray;
            if (args == null || args.Count != 1 || Text(args[0]) != "bridge") return false;

            var token = _token() ?? string.Empty;
            var theirs = Text((entry["env"] as JsonObject)?["MCP_TOKEN"]) ?? string.Empty;
            if (token != theirs) return false;

            if (string.Equals(Path.GetFullPath(command), Path.GetFullPath(CompanionPath), StringComparison.OrdinalIgnoreCase)) return true;
            return File.GetLastWriteTimeUtc(command) >= File.GetLastWriteTimeUtc(CompanionPath);
        }

        private static string Text(JsonNode node)
        {
            var value = node as JsonValue;
            return value != null && value.TryGetValue<string>(out var text) ? text : null;
        }
    }
}
