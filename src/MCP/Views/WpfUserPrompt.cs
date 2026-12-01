using System;
using System.Windows;
using MCP.Services;

namespace MCP.Views
{
    /// <summary>MessageBox-based <see cref="IUserPrompt"/>, owned by the console window.</summary>
    public sealed class WpfUserPrompt : IUserPrompt
    {
        private readonly Func<Window> _owner;

        public WpfUserPrompt(Func<Window> owner) => _owner = owner;

        public bool Confirm(string title, string message) =>
            Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

        public void Info(string title, string message) =>
            Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);

        public void Error(string title, string message) =>
            Show(message, title, MessageBoxButton.OK, MessageBoxImage.Warning);

        private MessageBoxResult Show(string message, string title, MessageBoxButton buttons, MessageBoxImage image)
        {
            var owner = _owner?.Invoke();
            return owner != null && owner.IsVisible
                ? MessageBox.Show(owner, message, title, buttons, image)
                : MessageBox.Show(message, title, buttons, image);
        }
    }
}
