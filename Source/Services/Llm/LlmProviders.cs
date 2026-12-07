using System.Collections.Generic;
using System.Linq;

namespace MCP.Services.Llm
{
    /// <summary>One entry of the LLM combo box.</summary>
    public sealed class LlmProviderInfo
    {
        public LlmProviderInfo(string id, string displayName, bool isAvailable, string note)
        {
            Id = id;
            DisplayName = displayName;
            IsAvailable = isAvailable;
            Note = note;
        }

        public string Id { get; }
        public string DisplayName { get; }

        /// <summary>False for providers planned for a later sprint (shown greyed out).</summary>
        public bool IsAvailable { get; }

        public string Note { get; }

        public override string ToString() => DisplayName;
    }

    /// <summary>
    /// Registry of LLM providers. To add DeepSeek / ChatGPT in a later sprint:
    ///   1. implement <see cref="IChatAssistant"/> for the provider (chat in Revit), and/or document how its
    ///      desktop client connects to the MCP endpoint (it is client-agnostic);
    ///   2. set IsAvailable = true here and create the assistant in AssistantViewModel.CreateAssistant.
    /// </summary>
    public static class LlmProviders
    {
        public const string Claude = "claude";
        public const string DeepSeek = "deepseek";
        public const string ChatGpt = "chatgpt";

        public static IReadOnlyList<LlmProviderInfo> All { get; } = new[]
        {
            new LlmProviderInfo(Claude, "Claude", true, "Anthropic Claude via MCP (Claude Desktop / Claude Code) or chat in Revit."),
            new LlmProviderInfo(DeepSeek, "DeepSeek", false, "Coming in a future sprint."),
            new LlmProviderInfo(ChatGpt, "ChatGPT", false, "Coming in a future sprint.")
        };

        public static LlmProviderInfo Find(string id) =>
            All.FirstOrDefault(p => p.Id == id && p.IsAvailable) ?? All[0];
    }
}
