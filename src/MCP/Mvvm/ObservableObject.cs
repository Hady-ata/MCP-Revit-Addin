using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MCP.Mvvm
{
    /// <summary>
    /// Minimal INotifyPropertyChanged base for ViewModels. Hand-rolled on purpose: third-party MVVM
    /// libraries loaded by several add-ins at different versions are a classic cause of
    /// FileLoadException in Revit.
    /// </summary>
    public abstract class ObservableObject : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        protected void OnPropertyChanged([CallerMemberName] string propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
