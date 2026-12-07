namespace MCP.Services
{
    /// <summary>
    /// Confirmation / information dialogs, abstracted so ViewModels never create windows themselves
    /// (implemented by <see cref="WpfDialogService"/>).
    /// </summary>
    public interface IDialogService
    {
        bool Confirm(string title, string message);

        void Info(string title, string message);

        void Error(string title, string message);
    }
}
