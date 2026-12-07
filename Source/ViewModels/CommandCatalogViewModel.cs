using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MCP.UI;
using MCP.Services;

namespace MCP.ViewModels
{
    /// <summary>Browsable list of registered commands with search.</summary>
    public sealed class CommandCatalogViewModel : ObservableObject
    {
        private CommandInfo _selected;
        private string _search;

        public CommandCatalogViewModel(ICommandCatalogService catalog)
        {
            Commands = new ObservableCollection<CommandInfo>(catalog.GetCommands());
            View = CollectionViewSource.GetDefaultView(Commands);
            View.GroupDescriptions.Add(new PropertyGroupDescription(nameof(CommandInfo.Category)));
            View.Filter = o => Matches(o as CommandInfo);
            Selected = Commands.FirstOrDefault();
        }

        public ObservableCollection<CommandInfo> Commands { get; }

        public ICollectionView View { get; }

        public int Count => Commands.Count;

        public CommandInfo Selected
        {
            get => _selected;
            set => SetProperty(ref _selected, value);
        }

        public string Search
        {
            get => _search;
            set
            {
                if (SetProperty(ref _search, value)) View.Refresh();
            }
        }

        private bool Matches(CommandInfo c)
        {
            if (c == null) return false;
            if (string.IsNullOrWhiteSpace(_search)) return true;
            return c.Name.IndexOf(_search, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   (c.Description ?? string.Empty).IndexOf(_search, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
