#nullable enable
using System.Linq;
using System.Windows;
using System.Windows.Input;

namespace YTray.Views
{
    internal partial class WorkspaceDialog : Window
    {
        private WorkspaceDialog() { InitializeComponent(); }

        internal static bool ConfirmDisableStartup(Window? owner = null) =>
            Confirm(owner, "关闭后，下次登录 Windows 时需要手动启动 YTray。正在运行的浏览器不受影响。",
                "关闭开机启动？", "关闭开机启动", "\uE7E8");

        internal static void Alert(Window? owner, string message, string title, bool warning = true) =>
            Present(owner, message, title, null, warning ? "\uE7BA" : "\uE946");

        internal static bool Confirm(Window? owner, string message, string title, string action, string icon = "\uE7BA") =>
            Present(owner, message, title, action, icon);

        private static bool Present(Window? owner, string message, string title, string? action, string icon)
        {
            var app = Application.Current;
            if (app == null || app.Dispatcher.HasShutdownStarted || !app.Dispatcher.CheckAccess()) return false;
            if (owner != null && (!owner.CheckAccess() || !owner.IsVisible)) return false;
            owner ??= app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible);
            // The tray application can legitimately have no visible windows.
            if (owner == null && app is not App) return false;
            var dialog = new WorkspaceDialog { Title = title };
            if (owner?.IsVisible == true) dialog.Owner = owner;
            else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Symbol.Text = icon;
            dialog.Message.Text = message;
            dialog.Accept.Content = action ?? "知道了";
            if (action == null) dialog.Cancel.Visibility = Visibility.Collapsed;
            dialog.Loaded += (_, __) => (action == null ? dialog.Accept : dialog.Cancel).Focus();
            return dialog.Owner is ManagerView manager ? manager.ShowConfirmation(dialog) : dialog.ShowDialog() == true;
        }

        private void OnKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        }

        private void Dismiss(object sender, RoutedEventArgs e) => Close();
        private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    }
}
