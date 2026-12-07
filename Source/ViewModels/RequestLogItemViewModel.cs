using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MCP.UI;
using MCP.Services;

namespace MCP.ViewModels
{
    /// <summary>Row in the Activity grid.</summary>
    public sealed class RequestLogItemViewModel : ObservableObject
    {
        public RequestLogItemViewModel(RequestLogEntry entry)
        {
            Time = entry.Timestamp.ToString("HH:mm:ss");
            Method = entry.Method;
            Source = entry.Source;
            Success = entry.Success;
            Duration = $"{entry.DurationMs:0.#} ms";
            Detail = entry.Success
                ? (entry.WarningCount > 0 ? $"{entry.WarningCount} warning(s)" : "OK")
                : entry.ErrorMessage;
        }

        public string Time { get; }
        public string Method { get; }
        public string Source { get; }
        public bool Success { get; }
        public string Duration { get; }
        public string Detail { get; }
    }
}
