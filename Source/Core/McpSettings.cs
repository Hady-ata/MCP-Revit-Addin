using System;
using System.IO;
using System.Text.Json;
using MCP.Core.Compat;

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

        /// <summary>How long a client waits for Revit to process a request (Revit may be busy / modal).</summary>
        public int RequestTimeoutSeconds { get; set; } = 120;

        /// <summary>
        /// Seconds a call waits for Revit to pick it up. After that Revit is reported as busy (a dialog,
        /// an edit mode or another command is in the way) and the call is dropped unchanged.
        /// </summary>
        public int BusyWaitSeconds { get; set; } = 8;

        /// <summary>
        /// Seconds a call that Revit has started may run before it is handed back as a job
        /// (status "running" with a jobId, read later with get_job_result).
        /// </summary>
        public int JobWaitSeconds { get; set; } = 30;

        /// <summary>
        /// Preview AI changes: every model change is shown coloured in Revit and waits for the user's
        /// Commit or Roll back. Only the user switches this, in the console window.
        /// </summary>
        public bool PreviewChanges { get; set; }

        /// <summary>Default length unit when a request has no "units" parameter.</summary>
        public string DefaultUnits { get; set; } = "mm";

        /// <summary>Optional shared secret. When set, clients must send header "X-MCP-Token".</summary>
        public string AuthToken { get; set; }

        /// <summary>
        /// Register the bridge with Claude Desktop and Claude Code each time the add-in starts, when
        /// it is missing or out of date there. Switch off to manage those entries yourself.
        /// </summary>
        public bool RegisterWithClaude { get; set; } = true;

        /// <summary>
        /// Give clients the compact tool list: the everyday tools in full, and the rest through
        /// list_revit_tools and call_revit_tool. Switch off to list every tool, as AI Samurai does;
        /// that costs a client about 26,000 tokens in every conversation.
        /// </summary>
        public bool CompactToolList { get; set; } = true;

        /// <summary>
        /// Folder of the shared library (search_online_library and its companions). Point every user at
        /// the same network folder to share one library. Empty: %ProgramData%\MCP\SharedLibrary on this
        /// computer. The MCP_SHARED_LIBRARY environment variable wins over this.
        /// </summary>
        public string SharedLibraryPath { get; set; }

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
            if (BusyWaitSeconds < 2) BusyWaitSeconds = 2;
            if (JobWaitSeconds < 5) JobWaitSeconds = 5;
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
