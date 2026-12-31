#nullable enable
using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using YTray.Core;
using YTray.Models;

namespace YTray.Views
{
    public sealed class IdentityNetworkPicker : ComboBox
    {
        private readonly ComboBoxItem _add = new() { Content = "＋ 添加代理…" };
        private InstanceStore _store = null!;
        private object? Choice => (SelectedItem as ComboBoxItem)?.Tag;
        internal Guid? ProxyId => Choice as Guid?;
        internal IdentityNetwork Mode => ProxyId.HasValue ? IdentityNetwork.Proxy
            : Choice is IdentityNetwork mode ? mode : IdentityNetwork.Ask;

        public IdentityNetworkPicker()
        {
            SetResourceReference(StyleProperty, typeof(ComboBox));
            SelectionChanged += OnChoiceChanged;
        }

        internal void Configure(InstanceStore store, IdentityNetwork mode, Guid? proxyId)
        {
            _store = store;
            Items.Clear();
            var direct = new ComboBoxItem { Content = "直连", Tag = IdentityNetwork.Direct };
            Items.Add(direct);
            ComboBoxItem? selected = mode == IdentityNetwork.Direct ? direct : null;
            foreach (var proxy in store.Settings.RecentProxyPresets)
            {
                var item = new ComboBoxItem { Content = proxy.MenuTitle, Tag = proxy.Id };
                Items.Add(item);
                if (mode == IdentityNetwork.Proxy && proxy.Id == proxyId) selected = item;
            }
            Items.Add(_add);
            if (selected == null)
            {
                selected = new ComboBoxItem { Content = "请选择本次网络", IsEnabled = false };
                Items.Insert(0, selected);
            }
            SelectedItem = selected;
        }

        private void OnChoiceChanged(object sender, SelectionChangedEventArgs args)
        {
            if (SelectedItem != _add) return;
            SelectedItem = args.RemovedItems.Count > 0 ? args.RemovedItems[0] : null;
            IsDropDownOpen = false;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsVisible) return;
                var proxy = AddProxyDialog.ShowFor(this, _store);
                if (proxy != null) Configure(_store, IdentityNetwork.Proxy, proxy.Id);
                Focus();
            }));
        }

        internal ProxyPreset? Resolve()
        {
            if (Mode == IdentityNetwork.Direct) return null;
            if (Mode == IdentityNetwork.Ask) throw new InvalidOperationException("请选择本次启动的网络。");
            return _store.Settings.RecentProxyPresets.FirstOrDefault(p => p.Id == ProxyId)
                ?? throw new InvalidOperationException("代理已移除，请重新选择。");
        }
    }
}
