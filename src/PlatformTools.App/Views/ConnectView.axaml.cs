using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PlatformTools.App.Controls;
using PlatformTools.App.Models;
using PlatformTools.App.Services;

namespace PlatformTools.App.Views;

public partial class ConnectView : UserControl
{
    private readonly ClientConnectionService _connection = new();
    private ShareProfile? _profile;
    private bool _busy;
    public event EventHandler<ShareProfile>? RemoteConnectRequested;
    public bool HasActive => _busy || _connection.IsActive;
    public ConnectView()
    {
        InitializeComponent();
        _connection.Changed += (_, _) => Dispatcher.UIThread.Post(Refresh);
    }
    private void Parse_Click(object? sender, RoutedEventArgs e) => ParseProfile(ShareCodeBox.Text);

    private async void Import_Click(object? sender, RoutedEventArgs e)
    {
        if (HasActive) return;
        try
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null) return;
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = LocalizationService.T("选择 Platform Tools 分享文件", "Choose a Platform Tools share file"), AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Platform Tools") { Patterns = ["*.ptlink"] }]
            });
            if (files.Count == 0) return;
            await using var stream = await files[0].OpenReadAsync();
            await LoadProfileBytesAsync(await ShareProfile.ReadFileBytesAsync(stream));
        }
        catch (Exception ex) { NoticeText.Text = ex.Message; }
    }

    public async Task LoadProfileFileAsync(string path)
    {
        if (HasActive) { NoticeText.Text = LocalizationService.T("请先断开当前连接，再导入其他资料。", "Disconnect the current session before importing another profile."); return; }
        try { await using var stream = File.OpenRead(path); await LoadProfileBytesAsync(await ShareProfile.ReadFileBytesAsync(stream)); }
        catch (Exception ex) { NoticeText.Text = ex.Message; }
    }

    private async Task LoadProfileBytesAsync(byte[] bytes)
    {
        if (HasActive) { NoticeText.Text = LocalizationService.T("请先断开当前连接，再导入其他资料。", "Disconnect the current session before importing another profile."); return; }
        string? password = null;
        if (ShareProfile.RequiresPassword(bytes))
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            var (confirmed, entered) = await ServiceDialogs.RequestPtlinkPasswordAsync(owner, creating: false);
            if (!confirmed) return;
            password = entered;
        }
        var profile = ShareProfile.ParseBytes(bytes, password);
        _profile = profile;
        ShareCodeBox.Text = ShareProfile.IsBinaryPtlink(bytes)
            ? LocalizationService.T("已导入二进制 .ptlink 文件", "Binary .ptlink file loaded")
            : System.Text.Encoding.UTF8.GetString(bytes);
        Details.Load(profile);
        ProfileCard.IsVisible = true;
        NoticeText.Text = LocalizationService.T("分享资料有效，可以连接。", "The share profile is valid. You can connect.");
        Refresh();
    }

    private async void Connect_Click(object? sender, RoutedEventArgs e)
    {
        if (_profile is null || HasActive) return;
        var profile = _profile;
        if (profile.IsRemoteControl)
        {
            RemoteConnectRequested?.Invoke(this, profile);
            return;
        }
        var port = Details.LocalPort;
        _busy = true; NoticeText.Text = ""; Refresh();
        try
        {
            await _connection.ConnectAsync(profile, port);
            if (ServiceProtocols.IsWeb(profile.Protocol)) NoticeText.Text = LocalizationService.T("已在浏览器中打开服务。", "Opened the service in your browser.");
            else if (profile.Protocol == "rdp" && OperatingSystem.IsWindows()) OpenRemoteDesktop();
            try { AppSettingsService.Current.AddRecent(new RecentService(profile.Name, profile.Protocol.ToUpperInvariant(), profile.Hostname, DateTimeOffset.UtcNow)); }
            catch (Exception ex) { NoticeText.Text = LocalizationService.T("无法保存最近记录：", "Could not save recent history: ") + ex.Message; }
        }
        catch (OperationCanceledException) { NoticeText.Text = LocalizationService.T("连接已取消。", "Connection cancelled."); }
        catch (Exception ex) { NoticeText.Text = ex.Message; }
        finally { _busy = false; Refresh(); }
    }

    private async void Disconnect_Click(object? sender, RoutedEventArgs e)
    {
        try { await StopAllAsync(); NoticeText.Text = ""; }
        catch (Exception ex) { NoticeText.Text = ex.Message; }
    }

    private void ParseProfile(string? value)
    {
        if (HasActive) { NoticeText.Text = LocalizationService.T("请先断开当前连接，再导入其他资料。", "Disconnect the current session before importing another profile."); return; }
        try
        {
            var profile = ShareProfile.Parse(value ?? "");
            _profile = profile; ShareCodeBox.Text = value;
            Details.Load(profile); ProfileCard.IsVisible = true;
            NoticeText.Text = LocalizationService.T("分享资料有效，可以连接。", "The share profile is valid. You can connect.");
            Refresh();
        }
        catch (Exception ex)
        {
            // Keep the previous profile and its disconnect controls intact.
            NoticeText.Text = LocalizationService.T("无法识别分享资料：", "Invalid share profile: ") + ex.Message;
        }
    }

    public void Refresh()
    {
        var active = HasActive;
        ImportPanel.IsEnabled = !active;
        ConnectButton.IsEnabled = _profile is not null && !active;
        DisconnectButton.IsEnabled = _connection.IsActive && _connection.State != ClientConnectionState.Stopping;
        Details.SetSession(active, _connection.IsActive ? _connection.LocalPort : Details.LocalPort);
        OpenRdpButton.IsVisible = _profile?.Protocol == "rdp" && OperatingSystem.IsWindows();
        OpenRdpButton.IsEnabled = _connection.State == ClientConnectionState.Ready;
        var sessionState = Equals(_profile, _connection.Profile) ? _connection.State : ClientConnectionState.Stopped;
        LogBox.Text = Equals(_profile, _connection.Profile) ? _connection.Log : "";
        StatusText.Text = sessionState switch
        {
            ClientConnectionState.Starting => LocalizationService.T("正在启动本地代理…", "Starting the local proxy…"),
            ClientConnectionState.Ready => LocalizationService.T("本地代理已就绪；请在业务客户端连接并完成认证。", "Local proxy ready. Connect and authenticate in your application."),
            ClientConnectionState.Stopping => LocalizationService.T("正在停止本地代理…", "Stopping the local proxy…"),
            ClientConnectionState.Failed => _connection.Error,
            _ => LocalizationService.T("未连接", "Disconnected")
        };
    }
    private void OpenRdp_Click(object? sender, RoutedEventArgs e) => OpenRemoteDesktop();
    private void OpenRemoteDesktop()
    {
        if (_connection.State != ClientConnectionState.Ready || !OperatingSystem.IsWindows()) return;
        try
        {
            var info = new ProcessStartInfo("mstsc.exe") { UseShellExecute = true };
            info.ArgumentList.Add($"/v:{ConnectionInstructions.Endpoint(_connection.LocalPort)}");
            Process.Start(info);
        }
        catch (Exception ex) { NoticeText.Text = LocalizationService.T("代理仍可使用，但无法打开远程桌面：", "The proxy is available, but Remote Desktop could not open: ") + ex.Message; }
    }
    public async Task StopAllAsync() { await _connection.StopAsync(); Refresh(); }
}
