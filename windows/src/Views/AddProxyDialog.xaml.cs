#nullable enable
using System;
using System.Windows;
using YTray.Core;
using YTray.Models;

namespace YTray.Views
{
    internal partial class AddProxyDialog : Window
    {
        private readonly InstanceStore _store;
        private ProxyPreset? _saved;

        private AddProxyDialog(InstanceStore store)
        {
            _store = store;
            InitializeComponent();
            Loaded += (_, __) => Address.Focus();
        }

        internal static ProxyPreset? ShowFor(FrameworkElement source, InstanceStore store)
        {
            var dialog = new AddProxyDialog(store) { Owner = GetWindow(source) };
            var saved = dialog.Owner is ManagerView manager ? manager.ShowConfirmation(dialog) : dialog.ShowDialog() == true;
            return saved ? dialog._saved : null;
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            var auth = Auth.IsChecked == true;
            if (auth && (string.IsNullOrWhiteSpace(Username.Text) || Secret.Password.Length == 0))
            {
                Error.Text = "请填写用户名和密码。";
                return;
            }
            try
            {
                var address = Address.Text.Trim();
                if (!Uri.TryCreate(address.Contains("://") ? address : "http://" + address, UriKind.Absolute, out var uri)
                    || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0 || address.EndsWith(":"))
                {
                    Error.Text = "请输入代理服务器地址和端口，不要包含路径或查询参数。";
                    return;
                }
                var server = HTTPProxyAddress.Normalize(address);
                var proxy = new ProxyPreset(server, Remark.Text.Trim(), auth ? Username.Text.Trim() : "", auth ? Secret.Password : "");
                _store.SaveProxyPreset(proxy, _store.Settings.PresetProxyCheckTarget);
                _saved = proxy;
                DialogResult = true;
            }
            catch (InvalidOperationException error) { Error.Text = error.Message; }
            catch (Exception error) when (error is YTrayException || error is UriFormatException)
            {
                Error.Text = "请检查代理地址和端口，认证信息请单独填写。";
            }
        }
    }
}
