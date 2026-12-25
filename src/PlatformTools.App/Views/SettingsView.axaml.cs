using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PlatformTools.App.Services;

namespace PlatformTools.App.Views;

public partial class SettingsView : UserControl
{
    private readonly CloudflaredManager _manager = new();
    private readonly CloudflareAccountService _account = CloudflareAccountService.Current;
    private bool _initializing = true;
    private CancellationTokenSource? _versionOperation;
    public event EventHandler<bool>? LanguageChanged;

    public SettingsView()
    {
        InitializeComponent();
        var settings = AppSettingsService.Current.Settings;
        LanguageBox.SelectedIndex = settings.Language switch { "zh-CN" => 1, "en" => 2, _ => 0 };
        AutoUpdateSwitch.IsChecked = settings.AutoUpdateCloudflared;
        LaunchAtStartupSwitch.IsChecked = settings.LaunchAtStartup || StartupRegistrationService.IsEnabled();
        StartMinimizedSwitch.IsChecked = settings.StartMinimizedToTray;
        _initializing = false;
        FileAssociationRow.IsVisible = OperatingSystem.IsWindows();
        RenderAccountState();
        AttachedToVisualTree += async (_, _) =>
        {
            _account.Changed += AccountChanged;
            _account.LogReceived += AccountLogReceived;
            RenderAccountState();
            await _account.RefreshAsync();
            if (VersionText.Text is "正在读取…" or "Reading…") await RefreshVersionAsync();
        };
        DetachedFromVisualTree += (_, _) => { _account.Changed -= AccountChanged; _account.LogReceived -= AccountLogReceived; _versionOperation?.Cancel(); };
    }

    private void Language_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing || LanguageBox is null) return;
        var english = LanguageBox.SelectedIndex == 2 || (LanguageBox.SelectedIndex == 0 && !System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
        AppSettingsService.Current.Settings.Language = LanguageBox.SelectedIndex switch { 1 => "zh-CN", 2 => "en", _ => "system" };
        AppSettingsService.Current.Save();
        LanguageChanged?.Invoke(this, english);
        RenderAccountState();
    }

    private void AccountChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(RenderAccountState);
    private void AccountLogReceived(object? sender, string line) => Dispatcher.UIThread.Post(() =>
    {
        LoginLogBox.Text = _account.LogText;
    });

    private void RenderAccountState()
    {
        AccountStatusText.Text = _account.StatusText;
        AccountDescription.Text = _account.Description;
        AccountDot.Fill = new SolidColorBrush(Color.Parse(_account.StatusColor));
        AccountIdText.IsVisible = _account.HasCredentials;
        AccountIdText.Text = "Account ID: " + _account.AccountId;
        LoginButton.Content = _account.HasCredentials ? LocalizationService.T("重新授权", "Reauthorize") : LocalizationService.T("登录 Cloudflare", "Sign in to Cloudflare");
        LoginButton.IsEnabled = !_account.IsBusy;
        RefreshAccountButton.IsEnabled = !_account.IsBusy;
        CancelLoginButton.IsVisible = _account.State == AccountState.SigningIn;
        AccountErrorText.IsVisible = _account.Error is not null;
        AccountErrorText.Text = _account.Error;
        LoginLogBox.Text = _account.LogText;
        LoginLogPanel.IsVisible = _account.State == AccountState.SigningIn || !string.IsNullOrEmpty(_account.LogText);
    }

    private async void Login_Click(object? sender, RoutedEventArgs e)
    {
        LoginLogBox.Text = string.Empty;
        LoginLogPanel.IsVisible = true;
        LoginLogPanel.IsExpanded = true;
        await _account.LoginAsync();
    }

    private async void RefreshAccount_Click(object? sender, RoutedEventArgs e) => await _account.RefreshAsync();
    private void CancelLogin_Click(object? sender, RoutedEventArgs e) => _account.Cancel();

    private void AutoUpdate_Click(object? sender, RoutedEventArgs e)
    {
        AppSettingsService.Current.Settings.AutoUpdateCloudflared = AutoUpdateSwitch.IsChecked == true;
        AppSettingsService.Current.Save();
    }

    private void LaunchAtStartup_Click(object? sender, RoutedEventArgs e)
    {
        var enabled = LaunchAtStartupSwitch.IsChecked == true;
        var minimized = StartMinimizedSwitch.IsChecked == true;
        try { StartupRegistrationService.SetEnabled(enabled, minimized); }
        catch { }
        AppSettingsService.Current.Settings.LaunchAtStartup = enabled;
        AppSettingsService.Current.Save();
    }

    private void StartMinimized_Click(object? sender, RoutedEventArgs e)
    {
        var minimized = StartMinimizedSwitch.IsChecked == true;
        AppSettingsService.Current.Settings.StartMinimizedToTray = minimized;
        AppSettingsService.Current.Save();
        if (LaunchAtStartupSwitch.IsChecked == true)
        {
            try { StartupRegistrationService.SetEnabled(true, minimized); }
            catch { }
        }
    }

    private void RegisterPtlink_Click(object? sender, RoutedEventArgs e)
    {
        if (!OperatingSystem.IsWindows() || Environment.ProcessPath is not { } exe) return;
        try
        {
            using var extKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\.ptlink");
            extKey.SetValue("", "PlatformTools.Share");
            using var progKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\PlatformTools.Share");
            progKey.SetValue("", "Platform Tools Share File");
            using var cmdKey = progKey.CreateSubKey(@"shell\open\command");
            cmdKey.SetValue("", $"\"{exe}\" \"%1\"");
            FileAssociationStatus.Text = LocalizationService.T("已注册 .ptlink 双击关联，可直接双击 .ptlink 文件解析连接。", "Registered .ptlink file association; double-click any .ptlink file to open.");
        }
        catch (Exception ex) { FileAssociationStatus.Text = ex.Message; }
    }

    private async void Update_Click(object? sender, RoutedEventArgs e)
    {
        if (_versionOperation is not null) return;
        using var operation = new CancellationTokenSource(TimeSpan.FromMinutes(15)); _versionOperation = operation;
        try
        {
            UpdateButton.IsEnabled = false; VersionText.Text = LocalizationService.T("正在检查最新版本…", "Checking for updates…");
            var latest = await _manager.GetLatestVersionAsync(operation.Token, ChannelProgress(operation)); var installed = await _manager.GetInstalledVersionAsync();
            if (installed.Contains(latest, StringComparison.OrdinalIgnoreCase)) VersionText.Text = LocalizationService.T($"{installed}（已是最新版本）", $"{installed} (up to date)");
            else { VersionText.Text = LocalizationService.T($"发现 {latest}，正在更新…", $"Found {latest}; updating…"); await _manager.UpdateAsync(operation.Token, ChannelProgress(operation)); VersionText.Text = await _manager.GetInstalledVersionAsync(); }
        }
        catch (Exception ex) { VersionText.Text = LocalizationService.T("更新失败：", "Update failed: ") + ex.Message; }
        finally { _versionOperation = null; UpdateButton.IsEnabled = true; }
    }

    private async Task RefreshVersionAsync()
    {
        if (_versionOperation is not null) return;
        using var operation = new CancellationTokenSource(TimeSpan.FromSeconds(60)); _versionOperation = operation;
        UpdateButton.IsEnabled = false;
        try
        {
            var installed = await _manager.GetInstalledVersionAsync(); VersionText.Text = installed;
            if (AutoUpdateSwitch.IsChecked == true)
            {
                var latest = await _manager.GetLatestVersionAsync(operation.Token, ChannelProgress(operation));
                if (!installed.Contains(latest, StringComparison.OrdinalIgnoreCase)) VersionText.Text = LocalizationService.T($"{installed}（可更新到 {latest}）", $"{installed} (update available: {latest})");
                else VersionText.Text = installed;
            }
        }
        catch (Exception ex) { VersionText.Text = LocalizationService.T("版本检查失败：", "Version check failed: ") + ex.Message; }
        finally { _versionOperation = null; UpdateButton.IsEnabled = true; }
    }
    private IProgress<string> ChannelProgress(CancellationTokenSource operation) => new Progress<string>(message =>
    {
        if (ReferenceEquals(_versionOperation, operation) && !operation.IsCancellationRequested) VersionText.Text = message;
    });
}
