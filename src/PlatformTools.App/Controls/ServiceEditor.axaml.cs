using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using System.Linq;
using PlatformTools.App.Models;
using PlatformTools.App.Services;

namespace PlatformTools.App.Controls;

public partial class ServiceEditor : UserControl
{
    private PublishedServiceDefinition _definition = new();
    private bool _loading;
    public event EventHandler<bool>? SaveRequested;
    public event EventHandler? CancelRequested;
    public ServiceEditor() { InitializeComponent(); TcpPresetBox.ItemsSource = ServiceProtocols.TcpPresets.Select(p => p.Name).ToArray(); }
    public void Load(PublishedServiceDefinition? definition)
    {
        _loading = true;
        _definition = definition ?? new PublishedServiceDefinition();
        LocalSourceEditor.Load(_definition);
        NameBox.Text = _definition.Name;
        ProtocolBox.SelectedIndex = _definition.Protocol switch { "ssh" => 1, "rdp" => 2, "tcp" => 3, "smb" => 4, _ => 0 };
        LocalUrlBox.Text = _definition.LocalAddress;
        QuickMode.IsChecked = _definition.IsQuick; NamedMode.IsChecked = !_definition.IsQuick;
        TunnelNameBox.Text = string.IsNullOrWhiteSpace(_definition.TunnelName) ? "pt-" + _definition.Id.ToString("N") : _definition.TunnelName;
        HostnameBox.Text = _definition.Hostname;
        AccessModeBox.SelectedIndex = _definition.ProtectedAccess ? 1 : 0;
        AutoStartBox.IsChecked = _definition.AutoStart;
        AccountIdBox.Text = _definition.AccountId;
        AllowedEmailsBox.Text = string.Join(", ", _definition.AllowedEmails);
        SuggestedPortBox.Value = _definition.SuggestedPort;
        TcpPresetBox.SelectedIndex = Math.Max(0, ServiceProtocols.TcpPresets.ToList().FindIndex(p => p.Id == (_definition.ClientPreset ?? "")));
        _loading = false;
        UpdateVisibility();
    }
    public PublishedServiceDefinition Read() => LocalSourceEditor.Apply(_definition with
    {
        Name = NameBox.Text ?? "", LocalAddress = LocalUrlBox.Text ?? "",
        Protocol = ProtocolBox.SelectedIndex switch { 1 => "ssh", 2 => "rdp", 3 => "tcp", 4 => "smb", _ => LocalUrlBox.Text?.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true ? "https" : "http" },
        IsQuick = QuickMode.IsChecked == true, TunnelName = TunnelNameBox.Text ?? "", Hostname = HostnameBox.Text ?? "",
        ProtectedAccess = AccessModeBox.SelectedIndex == 1, AutoStart = AutoStartBox.IsChecked == true, AccountId = AccountIdBox.Text ?? "",
        AllowedEmails = (AllowedEmailsBox.Text ?? "").Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        SuggestedPort = (int)(SuggestedPortBox.Value ?? 8080),
        ClientPreset = ProtocolBox.SelectedIndex == 3 && TcpPresetBox.SelectedIndex > 0 ? ServiceProtocols.TcpPresets[TcpPresetBox.SelectedIndex].Id : null
    });
    public void ShowError(string message) => ErrorText.Text = message;
    private void Save_Click(object? sender, RoutedEventArgs e) => SaveRequested?.Invoke(this, false);
    private void SaveStart_Click(object? sender, RoutedEventArgs e) => SaveRequested?.Invoke(this, true);
    private void Cancel_Click(object? sender, RoutedEventArgs e) => CancelRequested?.Invoke(this, EventArgs.Empty);
    private void Mode_Changed(object? sender, RoutedEventArgs e) => UpdateVisibility();
    private void LocalSource_Changed(object? sender, EventArgs e)
    {
        if (_loading || ProtocolBox is null) return;
        if (LocalSourceEditor.IsBuiltIn) ProtocolBox.SelectedIndex = 0;
        OriginStatusText.Text = "";
        UpdateVisibility();
    }
    private void AccessMode_Changed(object? sender, SelectionChangedEventArgs e) => UpdateVisibility();
    private void Protocol_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || LocalUrlBox is null || SuggestedPortBox is null) return;
        var protocol = ServiceProtocols.Find(ProtocolBox.SelectedIndex switch { 1 => "ssh", 2 => "rdp", 3 => "tcp", 4 => "smb", _ => "http" })!;
        LocalUrlBox.Text = protocol.DefaultAddress; SuggestedPortBox.Value = protocol.ClientPort;
        TcpPresetBox.SelectedIndex = 0;
        OriginStatusText.Text = "";
        if (ProtocolBox.SelectedIndex > 0) NamedMode.IsChecked = true;
        UpdateVisibility();
    }
    private void UpdateVisibility()
    {
        if (_loading || NamedOptions is null || AccessOptions is null || QuickMode is null) return;
        ProtocolBox.IsEnabled = !LocalSourceEditor.IsBuiltIn;
        ExistingAddressPanel.IsVisible = !LocalSourceEditor.IsBuiltIn;
        CheckOriginButton.IsVisible = !LocalSourceEditor.IsBuiltIn;
        SaveStartButton.Content = LocalSourceEditor.IsBuiltIn ? LocalizationService.T("保存并启动本地", "Save and start locally") : LocalizationService.T("保存并启动", "Save and start");
        QuickMode.IsEnabled = ProtocolBox.SelectedIndex == 0;
        NamedOptions.IsVisible = NamedMode.IsChecked == true;
        QuickHint.IsVisible = !NamedOptions.IsVisible;
        AccessOptions.IsVisible = AccessModeBox.SelectedIndex == 1;
        TcpOptions.IsVisible = ProtocolBox.SelectedIndex == 3;
        ProtocolHintText.Text = ProtocolBox.SelectedIndex > 0 ? LocalizationService.T("连接端需要 Platform Tools 或 cloudflared；此域名不是可直连的公网端口。建议连接端口与源站端口相互独立。", "The connecting computer needs Platform Tools or cloudflared; this hostname is not a directly exposed public port. Client and origin ports are independent.") : "";
    }
    private void Preset_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || ProtocolBox.SelectedIndex != 3 || TcpPresetBox.SelectedIndex < 0) return;
        var preset = ServiceProtocols.TcpPresets[TcpPresetBox.SelectedIndex];
        LocalUrlBox.Text = $"tcp://localhost:{preset.OriginPort}"; SuggestedPortBox.Value = preset.ClientPort;
    }
    private async void CheckOrigin_Click(object? sender, RoutedEventArgs e)
    {
        var definition = Read();
        CheckOriginButton.IsEnabled = false;
        OriginStatusText.Text = LocalizationService.T("正在检测源站 TCP 端口…", "Checking the origin TCP port…");
        try { OriginStatusText.Text = definition.LocalAddress + " · " + await OriginProbe.CheckAsync(definition.LocalAddress, definition.Protocol); }
        catch (Exception ex) { OriginStatusText.Text = ex.Message; }
        finally { CheckOriginButton.IsEnabled = true; }
    }
}
