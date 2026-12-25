using System;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using UnityRelay.UI.ViewModels;
using UnityRelay.UI.Views;

namespace UnityRelay.UI;

/// <summary>
/// Application entry point and lifecycle manager.
/// </summary>
public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainViewModel();
            var control = new CancellationTokenSource();
            var background = desktop.Args is ["--background"];
            var window = new MainWindow
            {
                DataContext = vm,
            };
            if (!background)
                desktop.MainWindow = window;
            var show = new NativeMenuItem("Show Relay");
            var exit = new NativeMenuItem("Exit");
            var tray = new TrayIcon
            {
                Icon = window.Icon,
                ToolTipText = "UnityRelay",
                Menu = new NativeMenu { Items = { show, exit } },
                IsVisible = true
            };
            void ShowHub(object? sender, EventArgs args)
            {
                desktop.MainWindow ??= window;
                window.WindowState = WindowState.Normal;
                window.Show();
                window.Activate();
            }

            window.PropertyChanged += (_, args) =>
            {
                if (args.Property == Window.WindowStateProperty &&
                    window.WindowState == WindowState.Minimized && vm.MinimizeToTray)
                    window.Hide();
            };
            tray.Clicked += ShowHub;
            show.Click += ShowHub;
            exit.Click += (_, _) => desktop.TryShutdown();
            var exiting = false;
            var restored = false;
            window.Closing += (_, args) =>
            {
                if (restored)
                    return;
                args.Cancel = true;
                if (exiting)
                    return;
                if (vm.CloseToTray && args.CloseReason == WindowCloseReason.WindowClosing)
                    window.Hide();
                else
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => desktop.TryShutdown());
            };
            desktop.ShutdownRequested += OnShutdownRequested;

            async void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs args)
            {
                args.Cancel = true;
                if (exiting)
                    return;
                exiting = true;
                window.IsEnabled = false;
                control.Cancel();
                try { await vm.ShutdownAsync(); }
                finally
                {
                    desktop.ShutdownRequested -= OnShutdownRequested;
                    restored = true;
                    control.Dispose();
                    tray.Dispose();
                    desktop.Shutdown();
                }
            }

            vm.CloseToTray = background;
            Avalonia.Threading.Dispatcher.UIThread.Post(StartRelay);

            async void StartRelay()
            {
                try
                {
                    var startup = vm.StartAsync();
                    var listener = HubControl.ListenAsync(vm, () => desktop.TryShutdown(), control.Token);
                    await startup;
                    await listener;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[App] Start failed: " + ex);
                }
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
