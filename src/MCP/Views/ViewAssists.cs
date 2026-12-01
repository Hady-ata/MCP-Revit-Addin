using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;

namespace MCP.Views
{
    /// <summary>
    /// PasswordBox.Password is not a dependency property, so it can't be bound directly. This attached
    /// property mirrors it into the ViewModel (MVVM) and clears the box when the ViewModel clears the value.
    ///   &lt;PasswordBox views:PasswordBoxAssist.BoundPassword="{Binding ApiKeyInput, Mode=TwoWay}" /&gt;
    /// </summary>
    public static class PasswordBoxAssist
    {
        public static readonly DependencyProperty BoundPasswordProperty = DependencyProperty.RegisterAttached(
            "BoundPassword", typeof(string), typeof(PasswordBoxAssist),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnBoundPasswordChanged));

        private static readonly DependencyProperty IsUpdatingProperty =
            DependencyProperty.RegisterAttached("IsUpdating", typeof(bool), typeof(PasswordBoxAssist));

        private static readonly DependencyProperty IsHookedProperty =
            DependencyProperty.RegisterAttached("IsHooked", typeof(bool), typeof(PasswordBoxAssist));

        public static string GetBoundPassword(DependencyObject d) => (string)d.GetValue(BoundPasswordProperty);

        public static void SetBoundPassword(DependencyObject d, string value) => d.SetValue(BoundPasswordProperty, value);

        private static void OnBoundPasswordChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (!(d is PasswordBox box)) return;

            if (!(bool)box.GetValue(IsHookedProperty))
            {
                box.PasswordChanged += OnPasswordChanged;
                box.SetValue(IsHookedProperty, true);
            }

            if ((bool)box.GetValue(IsUpdatingProperty)) return;
            var value = (string)e.NewValue ?? string.Empty;
            if (box.Password != value) box.Password = value;
        }

        private static void OnPasswordChanged(object sender, RoutedEventArgs e)
        {
            var box = (PasswordBox)sender;
            box.SetValue(IsUpdatingProperty, true);
            SetBoundPassword(box, box.Password);
            box.SetValue(IsUpdatingProperty, false);
        }
    }

    /// <summary>
    /// Keeps a ScrollViewer scrolled to the bottom whenever the bound collection grows (chat transcript).
    ///   &lt;ScrollViewer views:ScrollAssist.FollowItems="{Binding ChatItems}"&gt;
    /// </summary>
    public static class ScrollAssist
    {
        public static readonly DependencyProperty FollowItemsProperty = DependencyProperty.RegisterAttached(
            "FollowItems", typeof(INotifyCollectionChanged), typeof(ScrollAssist), new PropertyMetadata(null, OnFollowItemsChanged));

        public static INotifyCollectionChanged GetFollowItems(DependencyObject d) => (INotifyCollectionChanged)d.GetValue(FollowItemsProperty);

        public static void SetFollowItems(DependencyObject d, INotifyCollectionChanged value) => d.SetValue(FollowItemsProperty, value);

        private static void OnFollowItemsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (!(d is ScrollViewer viewer)) return;

            void Handler(object s, NotifyCollectionChangedEventArgs args) =>
                viewer.Dispatcher.BeginInvoke(new System.Action(viewer.ScrollToEnd), System.Windows.Threading.DispatcherPriority.Background);

            if (e.OldValue is INotifyCollectionChanged oldItems) oldItems.CollectionChanged -= Handler;
            if (e.NewValue is INotifyCollectionChanged newItems) newItems.CollectionChanged += Handler;
        }
    }
}
