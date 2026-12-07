using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MCP.UI;

namespace MCP.ViewModels
{
    public enum ChatRole
    {
        User,
        Assistant,
        Tool,
        Info,
        Error
    }

    /// <summary>One bubble in the chat transcript.</summary>
    public sealed class ChatItemViewModel : ObservableObject
    {
        private string _text;
        private string _detail;
        private bool _isError;

        public ChatItemViewModel(ChatRole role, string header, string text)
        {
            Role = role;
            Header = header;
            _text = text;
        }

        public ChatRole Role { get; }

        /// <summary>Small caption above the bubble ("You", "Claude", "create_wall").</summary>
        public string Header { get; }

        public string Text { get => _text; set => SetProperty(ref _text, value); }

        /// <summary>Tool arguments / result shown under a tool bubble.</summary>
        public string Detail { get => _detail; set => SetProperty(ref _detail, value); }

        public bool IsError { get => _isError; set => SetProperty(ref _isError, value); }
    }
}
