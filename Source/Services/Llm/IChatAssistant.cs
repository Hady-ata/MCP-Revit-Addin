using System;
using System.Threading.Tasks;

namespace MCP.Services.Llm
{
    public enum ChatEventKind
    {
        Ready,
        AssistantText,
        ToolCall,
        ToolResult,
        Done,
        Error,
        Reset
    }

    /// <summary>Something that happened during a chat turn (UI-friendly, no SDK types).</summary>
    public sealed class ChatEvent
    {
        public ChatEventKind Kind { get; set; }
        public string Text { get; set; }
        public string ToolName { get; set; }
        public bool IsError { get; set; }
    }

    /// <summary>
    /// "Type in Revit" chat with an LLM that drives the Revit tools. Provider-neutral so DeepSeek /
    /// ChatGPT can be added later with the same ViewModel.
    /// </summary>
    public interface IChatAssistant : IDisposable
    {
        /// <summary>Raised on a background thread for every event of the conversation.</summary>
        event EventHandler<ChatEvent> EventReceived;

        /// <summary>Sends a user message; completes when the assistant's turn ends (Done or Error).</summary>
        Task SendAsync(string text);

        /// <summary>Stops the current turn (the tool call in progress still finishes in Revit).</summary>
        void Cancel();

        /// <summary>Starts a new conversation.</summary>
        void Reset();
    }
}
