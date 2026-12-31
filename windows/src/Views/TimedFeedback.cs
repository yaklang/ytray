#nullable enable
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace YTray.Views
{
    internal sealed class TimedFeedback
    {
        private readonly DispatcherTimer _timer = new();
        private FrameworkElement? _container;

        internal TimedFeedback() => _timer.Tick += (_, __) => Hide();

        internal void Show(FrameworkElement container, TextBlock label, string text, int milliseconds,
            string? foreground = null, string? background = null)
        {
            Hide();
            if (string.IsNullOrWhiteSpace(text)) return;
            _container = container;
            label.Text = text;
            label.ToolTip = text;
            if (foreground != null) label.SetResourceReference(TextBlock.ForegroundProperty, foreground);
            if (background != null) container.SetResourceReference(Border.BackgroundProperty, background);
            container.Visibility = Visibility.Visible;
            container.Unloaded += Unloaded;
            if (milliseconds <= 0) return;
            _timer.Interval = TimeSpan.FromMilliseconds(milliseconds);
            _timer.Start();
        }

        private void Unloaded(object sender, RoutedEventArgs args) => Hide();

        internal void Hide()
        {
            _timer.Stop();
            if (_container == null) return;
            _container.Unloaded -= Unloaded;
            _container.Visibility = Visibility.Collapsed;
            _container = null;
        }
    }
}
