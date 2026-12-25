using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PlatformTools.App.Models;
using PlatformTools.App.Services;

namespace PlatformTools.App.Controls;

public partial class FtpServiceControl : UserControl
{
    private readonly LocalFtpManager _manager = LocalFtpManager.Current;
    private readonly RcloneDependency _dependency = new();
    private bool _installed;
    public bool IsBusy { get; private set; }
    public event EventHandler? CloseRequested;

    public void SetEmbeddedMode(bool embedded)
    {
        HeaderBar.IsVisible = !embedded;
        FooterBar.IsVisible = !embedded;
        BodyScroller.Padding = embedded ? new Avalonia.Thickness(0) : new Avalonia.Thickness(24, 18);
    }
    public FtpServiceControl()
    {
        InitializeComponent();
        DescriptionText.Text = LocalizationService.T("仅监听 127.0.0.1，使用独立 FTP 账号。密码至少 12 个字符。关闭此窗口后继续运行，退出应用会停止。FTP 是明文协议；当前不支持 FTPS、局域网监听或单端口 CF 发布。请只选择专用共享目录。", "Loopback only, with a separate FTP account and a password of at least 12 characters. Keeps running when this window closes; app exit stops it. FTP is unencrypted. FTPS, LAN listening and single-port CF publishing are not supported. Select a dedicated sharing directory.");
        if (_manager.Options is { } o)
        {
            EngineBox.SelectedIndex = _manager.UsingManagedEngine ? 0 : 1;
            RootBox.Text = o.Root; UserBox.Text = o.User; PortBox.Value = o.Port; PassiveStartBox.Value = o.PassiveStart;
            PassiveEndBox.Value = o.PassiveEnd; WritableBox.IsChecked = o.Writable;
            MaxConnectionsBox.Value = o.MaxConnections; QuotaBox.Value = o.UploadQuotaMiB;
            EnableFtpsBox.IsChecked = o.EnableFtps; FtpsCertBox.Text = o.CertificatePath; FtpsKeyBox.Text = o.PrivateKeyPath;
        }
        AttachedToVisualTree += (_, _) => _manager.Changed += ManagerChanged;
        DetachedFromVisualTree += (_, _) => _manager.Changed -= ManagerChanged;
        Render();
    }
    private bool UseManaged => EngineBox?.SelectedIndex == 0;
    private void Engine_Changed(object? sender, SelectionChangedEventArgs e) => Render();
    private void Ftps_Changed(object? sender, RoutedEventArgs e) => Render();
    private void ManagerChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(Render);
    private void Render()
    {
        if (Fields is null) return;
        var managed = UseManaged;
        EngineBox.IsEnabled = !IsBusy && !_manager.Running;
        RcloneDependencyPanel.IsVisible = !managed;
        ManagedOptionsPanel.IsVisible = managed;
        FtpsCertPanel.IsVisible = managed && EnableFtpsBox.IsChecked == true;
        Fields.IsEnabled = !IsBusy && !_manager.Running;
        InstallButton.IsEnabled = !IsBusy && !managed && !_installed && !_manager.Running;
        StartButton.IsEnabled = !IsBusy && (managed || _installed) && !_manager.Running;
        StopButton.IsEnabled = !IsBusy && _manager.Running;
        CloseButton.IsEnabled = !IsBusy; BusyProgress.IsVisible = IsBusy;
        StateText.Text = _manager.Running && _manager.Options is { } o
            ? $"{(o.EnableFtps && _manager.UsingManagedEngine ? "FTPS" : "FTP")} · 127.0.0.1:{o.Port} · {(o.IsAnonymous ? LocalizationService.T("匿名", "Anonymous") : o.User)} · " + (o.Writable ? LocalizationService.T("读写", "Read/write") : LocalizationService.T("只读", "Read-only"))
            : _manager.Error.Length > 0 ? _manager.Error : LocalizationService.T("FTP 未运行", "FTP stopped");
    }
    public async Task RefreshAsync()
    {
        IsBusy = true; Render();
        try
        {
            _installed = await _dependency.IsInstalledAsync();
            DependencyText.Text = "rclone " + RcloneDependency.Version + " · " + (_installed ? LocalizationService.T("已校验", "Verified") : LocalizationService.T("未安装或校验失败", "Missing or invalid"));
        }
        catch (Exception ex) { MessageText.Text = ex.Message; }
        finally { IsBusy = false; Render(); }
    }
    private async void Install_Click(object? sender, RoutedEventArgs e)
    {
        if (IsBusy || TopLevel.GetTopLevel(this) is not Window owner) return;
        IsBusy = true; Render();
        try
        {
            var asset = _dependency.Asset;
            if (!await ServiceDialogs.ConfirmAsync(owner, LocalizationService.T("安装 FTP 依赖", "Install FTP dependency"),
                $"rclone {RcloneDependency.Version} · MIT\n{asset.Url}\nSHA256: {asset.Sha256}\n\n" + LocalizationService.T("下载到应用数据目录；无需管理员权限，不创建系统服务或防火墙规则。", "Download into app data; no administrator rights, OS service or firewall changes."), LocalizationService.T("安装", "Install"))) return;
            await _dependency.InstallAsync(status: new Progress<string>(message => MessageText.Text = message));
        }
        catch (Exception ex) { MessageText.Text = ex.Message; }
        finally { IsBusy = false; await RefreshAsync(); }
    }
    private async void Start_Click(object? sender, RoutedEventArgs e)
    {
        if (IsBusy) return;
        IsBusy = true; MessageText.Text = ""; Render();
        try
        {
            var options = new LocalFtpOptions(
                Path.GetFullPath(RootBox.Text ?? ""),
                UserBox.Text ?? "",
                (int)(PortBox.Value ?? 2121),
                (int)(PassiveStartBox.Value ?? 30000),
                (int)(PassiveEndBox.Value ?? 30009),
                WritableBox.IsChecked == true,
                (int)(MaxConnectionsBox.Value ?? 32),
                (int)(QuotaBox.Value ?? 0),
                UseManaged && EnableFtpsBox.IsChecked == true,
                FtpsCertBox.Text ?? "",
                FtpsKeyBox.Text ?? "").Validate();
            if (UseManaged) await _manager.StartManagedAsync(options, PasswordBox.Text ?? "");
            else await _manager.StartAsync(options, PasswordBox.Text ?? "", _dependency);
        }
        catch (Exception ex) { MessageText.Text = ex.Message; }
        finally { PasswordBox.Text = ""; IsBusy = false; Render(); }
    }
    private async void Stop_Click(object? sender, RoutedEventArgs e)
    {
        if (IsBusy) return;
        IsBusy = true; Render();
        try { await _manager.StopAsync(); }
        catch (Exception ex) { MessageText.Text = ex.Message; }
        finally { IsBusy = false; Render(); }
    }
    private async void ChooseRoot_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } owner) return;
        try
        {
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            { Title = LocalizationService.T("选择 FTP 根目录", "Choose FTP root directory"), AllowMultiple = false });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
                RootBox.Text = path;
        }
        catch (Exception ex) { MessageText.Text = ex.Message; }
    }

    private async void ChooseCert_Click(object? sender, RoutedEventArgs e) => await PickFileAsync(FtpsCertBox, LocalizationService.T("选择 PEM 证书", "Choose PEM certificate"));
    private async void ChooseKey_Click(object? sender, RoutedEventArgs e) => await PickFileAsync(FtpsKeyBox, LocalizationService.T("选择 PEM 私钥", "Choose PEM private key"));

    private async Task PickFileAsync(TextBox target, string title)
    {
        if (TopLevel.GetTopLevel(this) is not { } owner) return;
        try
        {
            var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = title, AllowMultiple = false });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
                target.Text = path;
        }
        catch (Exception ex) { MessageText.Text = ex.Message; }
    }

    private void Close_Click(object? sender, RoutedEventArgs e) { if (!IsBusy) CloseRequested?.Invoke(this, EventArgs.Empty); }
}
