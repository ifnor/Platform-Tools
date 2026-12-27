using System.Linq;
using Avalonia;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;
using PlatformTools.App.Views;
using PlatformTools.App.Services;

namespace PlatformTools.App;

public partial class MainWindow : Window
{
    private readonly HomeView _home = new();
    private readonly PublishView _publish = new();
    private readonly ConnectView _connect = new();
    private readonly RemoteControlView _remote = new();
    private readonly SettingsView _settings = new();
    private bool _allowClose;
    private bool _confirmingClose;
    private bool _forceExit;
    private bool _autoStarted;
    private TrayIcon? _trayIcon;

    public MainWindow() : this(false) { }

    public MainWindow(bool startMinimized)
    {
        InitializeComponent();
        var ver = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0.3.22";
        SidebarVersionText.Text = $"v{ver}";
        _ = new Controls.AdaptiveWindowLayout(this, AdaptiveContent);
        PageHost.Content = _home;
        _home.PublishRequested += (_, _) => Navigate(_publish, PublishButton);
        _home.ConnectRequested += (_, _) => Navigate(_connect, ConnectButton);
        _home.RemoteRequested += (_, _) => Navigate(_remote, RemoteButton);
        _connect.RemoteConnectRequested += async (_, profile) => { Navigate(_remote, RemoteButton); await _remote.ConnectWithProfileAsync(profile); };
        _publish.SettingsRequested += (_, _) => Navigate(_settings, SettingsButton);
        _settings.LanguageChanged += (_, english) => { LocalizationService.SetLanguage(english, this, _home, _publish, _connect, _remote, _settings); PublishedServiceManager.Current.RefreshLabels(); _connect.Refresh(); RenderAccountState(); };
        var saved = AppSettingsService.Current.Settings;
        var useEnglish = saved.Language == "en" || (saved.Language == "system" && !System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", System.StringComparison.OrdinalIgnoreCase));
        LocalizationService.SetLanguage(useEnglish, this, _home, _publish, _connect, _remote, _settings);
        if (Application.Current is { } app && saved.Theme != "system") app.RequestedThemeVariant = saved.Theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        CloudflareAccountService.Current.Changed += AccountChanged;
        Closing += ConfirmClosing;
        AddHandler(DragDrop.DropEvent, OnFileDrop);
        RenderAccountState();
        Closed += (_, _) =>
        {
            _trayIcon?.Dispose();
            _trayIcon = null;
            CloudflareAccountService.Current.Changed -= AccountChanged;
            CloudflareAccountService.Current.Cancel();
        };
        Opened += async (_, _) =>
        {
            await CloudflareAccountService.Current.RefreshAsync();
            if (!_autoStarted)
            {
                _autoStarted = true;
                foreach (var svc in PublishedServiceManager.Current.Items.Where(s => s.Definition.AutoStart && !s.Definition.ProtectedAccess && s.CanStart).ToArray())
                    _ = PublishedServiceManager.Current.StartAsync(svc);
                if (startMinimized && _trayIcon is not null)
                    Hide();
            }
        };
        InitializeTrayIcon();
    }

    private void InitializeTrayIcon()
    {
        try
        {
            var menu = new NativeMenu();
            var showItem = new NativeMenuItem(LocalizationService.T("显示主窗口", "Show Platform Tools"));
            showItem.Click += (_, _) => RestoreFromTray();
            var exitItem = new NativeMenuItem(LocalizationService.T("退出并停止服务", "Stop services & exit"));
            exitItem.Click += (_, _) => { _forceExit = true; RestoreFromTray(); Close(); };
            menu.Items.Add(showItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(exitItem);

            _trayIcon = new TrayIcon
            {
                Icon = Icon,
                ToolTipText = "Platform Tools",
                Menu = menu,
                IsVisible = true
            };
            _trayIcon.Clicked += (_, _) => RestoreFromTray();
        }
        catch { _trayIcon = null; }
    }

    private void RestoreFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private async void ConfirmClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_confirmingClose) return;
        var hasActive = PublishedServiceManager.Current.HasActive || _connect.HasActive || LocalFtpManager.Current.HasActive || _remote.HasActive;
        if (hasActive && _trayIcon is not null && !_forceExit)
        {
            Hide();
            return;
        }
        _confirmingClose = true;
        try
        {
            if (hasActive && !await Controls.ServiceDialogs.ConfirmAsync(this, LocalizationService.T("退出程序", "Exit application"),
                LocalizationService.T("仍有发布服务或客户端连接正在运行。退出会停止这些连接，是否继续？", "Published services or client connections are active. Exiting will stop them. Continue?"),
                LocalizationService.T("退出并停止", "Stop and exit")))
            {
                _forceExit = false;
                return;
            }
            IsEnabled = false;
            await _publish.StopAllAsync();
            await _connect.StopAllAsync();
            await LocalFtpManager.Current.StopAsync();
            await _remote.StopAllAsync();
            _allowClose = true;
            Close();
        }
        catch (System.Exception ex)
        {
            _forceExit = false;
            PublishedServiceManager.Current.CancelShutdown();
            IsEnabled = true;
            await Controls.ServiceDialogs.ConfirmAsync(this, LocalizationService.T("停止失败", "Could not stop services"), ex.Message, LocalizationService.T("确定", "OK"));
        }
        finally { _confirmingClose = false; }
    }

    internal async System.Threading.Tasks.Task InstallApplicationUpdateAsync(string planPath)
    {
        IsEnabled = false;
        _confirmingClose = true;
        try
        {
            CloudflareAccountService.Current.Cancel();
            await _publish.StopAllAsync();
            await _connect.StopAllAsync();
            await LocalFtpManager.Current.StopAsync();
            await _remote.StopAllAsync();
            AppUpdateInstaller.Launch(planPath);
            _allowClose = true;
            Close();
        }
        catch
        {
            PublishedServiceManager.Current.CancelShutdown();
            IsEnabled = true;
            throw;
        }
        finally { _confirmingClose = false; }
    }

    private void AccountChanged(object? sender, System.EventArgs e) => Avalonia.Threading.Dispatcher.UIThread.Post(RenderAccountState);
    private void RenderAccountState()
    {
        var account = CloudflareAccountService.Current;
        CloudflareStatusText.Text = "Cloudflare · " + account.StatusText;
        AccountStatusDot.Fill = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(account.StatusColor));
    }
    private void Home_Click(object? sender, RoutedEventArgs e) => Navigate(_home, HomeButton);
    private void Publish_Click(object? sender, RoutedEventArgs e) => Navigate(_publish, PublishButton);
    private void Connect_Click(object? sender, RoutedEventArgs e) => Navigate(_connect, ConnectButton);
    private void Remote_Click(object? sender, RoutedEventArgs e) => Navigate(_remote, RemoteButton);
    private void Settings_Click(object? sender, RoutedEventArgs e) => Navigate(_settings, SettingsButton);

    private void Navigate(Control page, Button active)
    {
        PageHost.Content = page;
        LocalizationService.Apply(page);
        if (ReferenceEquals(page, _connect)) _connect.Refresh();
        foreach (var button in new[] { HomeButton, PublishButton, ConnectButton, RemoteButton, SettingsButton }) button.Classes.Remove("active");
        active.Classes.Add("active");
    }

    public async System.Threading.Tasks.Task OpenShareFileAsync(string path)
    {
        RestoreFromTray();
        Navigate(_connect, ConnectButton);
        await _connect.LoadProfileFileAsync(path);
    }

    private async void OnFileDrop(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        var ptlink = files?.FirstOrDefault(f => string.Equals(System.IO.Path.GetExtension(f.Name), ".ptlink", System.StringComparison.OrdinalIgnoreCase));
        if (ptlink?.TryGetLocalPath() is { } localPath)
            await OpenShareFileAsync(localPath);
    }

    private void Theme_Click(object? sender, RoutedEventArgs e)
    {
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = app.ActualThemeVariant == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Dark;
            AppSettingsService.Current.Settings.Theme = app.RequestedThemeVariant == ThemeVariant.Dark ? "dark" : "light";
            AppSettingsService.Current.Save();
        }
    }
}
