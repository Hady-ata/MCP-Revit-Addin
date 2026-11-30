using System;
using System.Windows;
using MCP.ViewModels;

namespace MCP.Views
{
    /// <summary>
    /// View for <see cref="McpConsoleViewModel"/>. Code-behind is intentionally limited to wiring the
    /// DataContext (MVVM): all behaviour is in the ViewModel and exposed through bindings/commands.
    /// </summary>
    public partial class McpConsoleWindow : Window
    {
        public McpConsoleWindow(McpConsoleViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        }
    }
}
