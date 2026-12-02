using System;
using System.IO;
using System.Text.Json;
using MCP.Compat;

namespace MCP.Core
{
    /// <summary>
    /// User-editable settings persisted at %AppData%\MCP\settings.json.
    /// A default file is written on first run so users can discover the options.
    /// </summary>
    public sealed class McpSettings : IAssistantSettings
    {
        /// <summary>TCP port of the local HTTP endpoint (http://localhost:PORT/mcp/).</summary>
        public int Port { get; set; } = 48884;

        /// <summary>Start listening as soon as Revit starts.</summary>
        public bool AutoStart { get; set; } = true;

        /// <summary>
        /// How long a request may wait for Revit (busy / modal dialog). Kept below Claude Desktop's own
        /// ~60 s tool timeout so Claude receives Revit's explanation instead of a generic timeout.
        /// </summary>
        public int RequestTimeoutSeconds { get; set; } = 50;

        /// <summary>Default length unit when a request has no "units" parameter.</summary>
        public string DefaultUnits { get; set; } = "mm";

        /// <summary>Optional shared secret. When set, clients must send header "X-MCP-Token".</summary>
        public string AuthToken { get; set; }

        /// <summary>Maximum number of queued requests before the transport answers "busy".</summary>
        public int MaxQueueLength { get; set; } = 500;

        /// <summary>Maximum requests processed per ExternalEvent callback (keeps Revit's UI responsive).</summary>
        public int MaxRequestsPerCycle { get; set; } = 25;

        // ───────────────────────────── LLM assistant ─────────────────────────────

        /// <summary>Selected LLM provider id ("claude", "deepseek", "chatgpt").</summary>
        public string SelectedLlm { get; set; } = "claude";

        /// <summary>How Claude is used: "mcp" (Claude Desktop / Claude Code) or "chat" (type in Revit, API key).</summary>
        public string ClaudeMode { get; set; } = "mcp";

        /// <summary>Model used by the in-Revit chat.</summary>
        public string ClaudeModel { get; set; } = "claude-opus-5-5";

        /// <summary>Anthropic API key, DPAPI-encrypted for the current Windows user (base64). Never plain text.</summary>
        public string ClaudeApiKeyProtected { get; set; }

        public static string SettingsPath { get; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MCP", "settings.json");

        public static McpSettings Load()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    var loaded = JsonSerializer.Deserialize<McpSettings>(File.ReadAllText(SettingsPath), JsonCompat.Options);
                    if (loaded != null) return loaded.Normalize();
                }

                var defaults = new McpSettings();
                defaults.Save();
                return defaults;
            }
            catch (Exception ex)
            {
                Logger.Error("Could not read settings – using defaults.", ex);
                return new McpSettings();
            }
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath));
                File.WriteAllText(SettingsPath, JsonCompat.Serialize(this, indented: true));
            }
            catch (Exception ex)
            {
                Logger.Error("Could not save settings.", ex);
            }
        }

        private McpSettings Normalize()
        {
            if (Port < 1024 || Port > 65535) Port = 48884;
            if (RequestTimeoutSeconds < 5) RequestTimeoutSeconds = 5;
            // Migrate the old default (120 s), which outlived Claude Desktop's own tool timeout.
            if (RequestTimeoutSeconds == 120) RequestTimeoutSeconds = 50;
            if (MaxQueueLength < 1) MaxQueueLength = 500;
            if (MaxRequestsPerCycle < 1) MaxRequestsPerCycle = 25;
            if (string.IsNullOrWhiteSpace(DefaultUnits)) DefaultUnits = "mm";
            if (string.IsNullOrWhiteSpace(SelectedLlm)) SelectedLlm = "claude";
            if (ClaudeMode != "mcp" && ClaudeMode != "chat") ClaudeMode = "mcp";
            if (string.IsNullOrWhiteSpace(ClaudeModel)) ClaudeModel = "claude-opus-5-5";
            return this;
        }
    }

    /// <summary>The subset of settings the Assistant ViewModel reads and writes (keeps it testable).</summary>
    public interface IAssistantSettings
    {
        string SelectedLlm { get; set; }
        string ClaudeMode { get; set; }
        string ClaudeModel { get; set; }
        string AuthToken { get; }
        void Save();
    }
}
