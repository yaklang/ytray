#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using YTray.Core;
using YTray.Models;
using YTray.Views;

namespace YTray.Tests
{
    // WPF permits one Application per AppDomain. Share its STA, never the store,
    // window, temporary directory, or theme selection of an individual test.
    [TestClass]
    public sealed class WpfTestHost
    {
        private static readonly Lazy<Dispatcher> Ui = new(StartDispatcher);

        private static Dispatcher StartDispatcher()
        {
            var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    var application = new App(initializeServices: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    application.InitializeComponent();
                    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(application.Dispatcher));
                    ThemeManager.Initialize(AppThemePreference.Light);
                    ready.SetResult(application.Dispatcher);
                    Dispatcher.Run();
                }
                catch (Exception error) { ready.TrySetException(error); }
            }) { IsBackground = true, Name = "YTray WPF tests" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return ready.Task.GetAwaiter().GetResult();
        }

        internal static void Run(Action<string> verify) =>
            RunAsync(directory => { verify(directory); return Task.CompletedTask; }).GetAwaiter().GetResult();

        internal static async Task RunAsync(Func<string, Task> verify)
        {
            var operation = Ui.Value.InvokeAsync(async () =>
            {
                var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytray-ui-" + Guid.NewGuid())).FullName;
                ThemeManager.SetPreference(AppThemePreference.Light);
                try { await verify(directory); }
                finally
                {
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    ThemeManager.SetPreference(AppThemePreference.Light);
                    Directory.Delete(directory, true);
                }
            }).Task.Unwrap();
            Assert.AreSame(operation, await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(90))), "WPF test timed out");
            await operation;
        }

        [AssemblyCleanup]
        public static void Shutdown()
        {
            if (!Ui.IsValueCreated) return;
            Ui.Value.Invoke(() =>
            {
                ThemeManager.Shutdown();
                Application.Current.Shutdown();
            });
        }
    }
}
