using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PlatformTools.App.Services;

namespace PlatformTools.App.Controls;

public partial class SystemServiceManagerControl : UserControl
{
    private SystemServiceProvider _service = SystemSshService.Current;
    private SystemServiceStatus? _status;
    private readonly Stopwatch _elapsed = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    public string Protocol => _service.Protocol;
    public int OriginPort => _status?.Port ?? (Protocol == "rdp" ? 3389 : 22);
    public bool IsBusy { get; private set; }
    public event EventHandler<string?>? CloseRequested;
    public SystemServiceManagerControl()
    {
        InitializeComponent(); UpdateDescription();
        _timer.Tick += (_, _) => ElapsedText.Text = LocalizationService.T($"系统操作已等待 {_elapsed.Elapsed:mm\\:ss}；进度条表示处理中，不代表完成百分比。", $"Waiting for the OS: {_elapsed.Elapsed:mm\\:ss}. The indicator shows activity, not percentage completed.");
    }

    private async void Service_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (DescriptionText is null || IsBusy) return;
        _service = ServiceBox.SelectedIndex == 1 ? SystemRdpService.Current : SystemSshService.Current;
        _status = null; MessageText.Text = ""; LogBox.Text = ""; ElapsedText.Text = "";
        UpdateDescription();
        await RefreshAsync();
    }
    private void UpdateDescription()
    {
        var rdp = Protocol == "rdp";
        DescriptionText.Text = rdp
            ? LocalizationService.T("Windows 管理系统 RDP；Home 版本不支持。Ubuntu/Debian 按需安装 xrdp，桌面环境需另行配置。", "Manage Windows RDP (Home is unsupported), or install xrdp on Ubuntu/Debian. Linux desktop setup is separate.")
            : LocalizationService.T("提供 SSH 终端与 SFTP。Windows 使用系统可选功能，Ubuntu/Debian 使用 APT；保留现有系统账号和配置。", "Provides SSH and SFTP. Uses Windows Optional Features or Ubuntu/Debian APT; existing accounts and configuration are retained.");
        ConnectionHintText.Text = rdp
            ? LocalizationService.T("Windows 启用时要求 NLA，停用仅禁止新连接、不注销现有会话。不会修改防火墙；已有规则决定局域网是否可达。服务状态不代表桌面登录成功。", "Windows enabling requires NLA; disabling denies new connections without logging off existing sessions. Firewall rules are preserved and determine LAN reachability. Service status does not verify desktop login.")
            : LocalizationService.T("使用系统 SSH 账号、密码或公钥认证。服务运行不代表认证成功；自定义端口请在映射中修改。", "Authenticate with OS SSH accounts, passwords or public keys. Service state does not verify login; edit custom ports in the mapping.");
        StartButton.Content = rdp && OperatingSystem.IsWindows() ? LocalizationService.T("允许远程连接（NLA）", "Allow remote connections (NLA)") : LocalizationService.T("启动系统服务", "Start OS service");
        StopButton.Content = rdp && OperatingSystem.IsWindows() ? LocalizationService.T("禁止新连接", "Deny new connections") : LocalizationService.T("停止系统服务", "Stop OS service");
    }

    public async Task RefreshAsync()
    {
        if (IsBusy) return;
        SetBusy(true);
        try { _status = await _service.InspectAsync(); RenderStatus(); }
        catch (Exception ex) { _status = null; StatusText.Text = ex.Message; }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        IsBusy = busy;
        RefreshButton.IsEnabled = CloseButton.IsEnabled = ServiceBox.IsEnabled = FtpButton.IsEnabled = !busy;
        BusyProgress.IsVisible = busy;
        InstallButton.IsEnabled = !busy && _status is { } install && _service.CanInstall(install);
        StartButton.IsEnabled = !busy && _status is { } start && _service.CanStart(start);
        StopButton.IsEnabled = !busy && _status is { } stop && _service.CanStop(stop);
        PublishButton.IsEnabled = !busy && _status is { Supported: true, Running: true };
    }

    private void RenderStatus()
    {
        if (_status is not { } status) return;
        StatusText.Text = (!status.Supported ? LocalizationService.T("此系统不支持", "Unsupported system") : status.Installed ? status.Running ? LocalizationService.T("服务运行中", "Service running") : LocalizationService.T("已安装，未运行", "Installed, stopped") :
            LocalizationService.T("服务端未安装或未注册", "Server not installed or registered")) + "\n" + status.Detail;
    }

    private async Task RunAsync(SystemServiceAction action)
    {
        if (IsBusy || TopLevel.GetTopLevel(this) is not Window owner) return;
        SetBusy(true); MessageText.Text = ""; LogBox.Text = ""; ElapsedText.Text = "";
        try
        {
            _status = await _service.InspectAsync();
            var plan = _service.Plan(action, _status);
            if (plan.Commands.Length == 0) { MessageText.Text = plan.Impact; RenderStatus(); return; }
            var text = plan.Source + "\n\n" + plan.Impact + "\n\n" + string.Join("\n", plan.Commands.Select(command => command.Display));
            if (!await ServiceDialogs.ConfirmAsync(owner, LocalizationService.T("系统服务操作", "System service operation"), text,
                    LocalizationService.T("执行", "Execute"))) return;
            MessageText.Text = LocalizationService.T("正在执行系统操作，请等待完成；安装开始后请勿强制退出。", "Running OS operation. Wait for completion; do not force quit during installation.");
            _elapsed.Restart(); _timer.Start();
            var result = await _service.ExecuteAsync(action, line => Dispatcher.UIThread.Post(() =>
            {
                var next = LogBox.Text + line + Environment.NewLine;
                LogBox.Text = next.Length > 32000 ? next[^32000..] : next;
            }));
            MessageText.Text = result;
        }
        catch (Exception ex) { MessageText.Text = ex.Message; }
        finally
        {
            _timer.Stop(); _elapsed.Stop();
            // Refresh even after partial install/failure; never infer success from an exit message.
            try { _status = await _service.InspectAsync(); RenderStatus(); }
            catch (Exception ex) { _status = null; StatusText.Text = ex.Message; }
            SetBusy(false);
        }
    }

    private async void Refresh_Click(object? sender, RoutedEventArgs e) => await RefreshAsync();
    private async void Ftp_Click(object? sender, RoutedEventArgs e)
    {
        if (IsBusy || TopLevel.GetTopLevel(this) is not Window owner) return;
        try
        {
            var content = new FtpServiceControl();
            var dialog = ServiceDialogs.Create(owner, "FTP", content, 680, 720);
            dialog.Closing += (_, args) => { if (content.IsBusy) args.Cancel = true; };
            content.CloseRequested += (_, _) => dialog.Close();
            dialog.Opened += async (_, _) => await content.RefreshAsync();
            await dialog.ShowDialog(owner);
        }
        catch (Exception ex) { MessageText.Text = ex.Message; }
    }
    private async void Install_Click(object? sender, RoutedEventArgs e) => await RunAsync(SystemServiceAction.Install);
    private async void Start_Click(object? sender, RoutedEventArgs e) => await RunAsync(SystemServiceAction.Start);
    private async void Stop_Click(object? sender, RoutedEventArgs e) => await RunAsync(SystemServiceAction.Stop);
    private void Publish_Click(object? sender, RoutedEventArgs e) { if (!IsBusy && _status is { Supported: true, Running: true }) CloseRequested?.Invoke(this, Protocol); }
    private void Close_Click(object? sender, RoutedEventArgs e) { if (!IsBusy) CloseRequested?.Invoke(this, null); }
}
