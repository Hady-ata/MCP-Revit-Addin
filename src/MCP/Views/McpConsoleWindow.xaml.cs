using System;
using System.Windows;
using System.Windows.Input;
using MCP.ViewModels;

namespace MCP.Views
{
    /// <summary>
    /// View for <see cref="McpConsoleViewModel"/>. Code-behind is limited to window chrome, which is a
    /// pure view concern for a borderless window (drag, minimise) and to honouring the ViewModel's
    /// close request. All other behaviour is exposed through bindings and commands.
    /// </summary>
    public partial class McpConsoleWindow : Window
    {
        private readonly McpConsoleViewModel _viewModel;

        public McpConsoleWindow(McpConsoleViewModel viewModel)
        {
            InitializeComponent();
            _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
            DataContext = _viewModel;
            _viewModel.CloseRequested += OnCloseRequested;
            Closed += (s, e) => _viewModel.CloseRequested -= OnCloseRequested;
        }

        private void OnCloseRequested(object sender, EventArgs e) => Close();

        /// <summary>Borderless window: dragging the header moves it.</summary>
        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void Minimise_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    }
}
