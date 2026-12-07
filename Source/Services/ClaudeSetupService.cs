using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

        private JsonObject ServerEntry()
        {
            var entry = new JsonObject
            {
                ["command"] = CompanionPath,
                // No --url: the bridge finds the running Revit sessions itself, so the entry stays valid
                // when a session ends up on another port.
                ["args"] = new JsonArray("bridge")
            };
            if (!string.IsNullOrEmpty(Token)) entry["env"] = new JsonObject { ["MCP_TOKEN"] = Token };
            return entry;
        }
    }
}
