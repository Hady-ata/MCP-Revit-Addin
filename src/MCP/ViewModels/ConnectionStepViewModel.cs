using MCP.Services;

namespace MCP.ViewModels
{
    /// <summary>Row of the connection test in the Assistant tab.</summary>
    public sealed class ConnectionStepViewModel
    {
        public ConnectionStepViewModel(ConnectionStep step)
        {
            Name = step.Name;
            Ok = step.Ok;
            Detail = step.Detail;
            Duration = step.Ms > 0 ? $"{step.Ms} ms" : string.Empty;
        }

        public string Name { get; }
        public bool Ok { get; }
        public string Detail { get; }
        public string Duration { get; }
    }
}
