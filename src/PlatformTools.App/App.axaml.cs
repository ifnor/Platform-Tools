using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using PlatformTools.App.Services;

namespace PlatformTools.App;

public partial class App : Application
{
    private SingleInstanceIpc? _ipc;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var shareFile = (desktop.Args ?? []).FirstOrDefault(a => string.Equals(Path.GetExtension(a), ".ptlink", StringComparison.OrdinalIgnoreCase));
            var ipc = new SingleInstanceIpc();
            if (ipc.TryForwardToExisting(shareFile))
            {
                ipc.Dispose();
                desktop.Shutdown();
                return;
            }

            _ipc = ipc;
            var startMinimized = (desktop.Args ?? []).Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase))
                || AppSettingsService.Current.Settings.StartMinimizedToTray;
            var window = new MainWindow(startMinimized);
            desktop.MainWindow = window;
            if (shareFile is not null) window.Opened += async (_, _) => await window.OpenShareFileAsync(shareFile);

            _ipc.StartListening(path => Dispatcher.UIThread.Post(async () =>
            {
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Activate();
                if (!string.IsNullOrWhiteSpace(path)) await window.OpenShareFileAsync(path);
            }));
            desktop.Exit += (_, _) => _ipc?.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
