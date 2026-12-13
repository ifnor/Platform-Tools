using System;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using PlatformTools.App.Models;
using PlatformTools.App.Services;

namespace PlatformTools.App.Controls;

public partial class ConnectionDetails : UserControl
{
    private ShareProfile? _profile;
    private bool _active;
    private int? _activePort;
    public int LocalPort => _activePort ?? (int)(LocalPortBox.Value ?? _profile?.SuggestedLocalPort ?? 8080);
    public ConnectionDetails() { InitializeComponent(); }
    public void Load(ShareProfile profile)
    {
        _profile = profile;
        UsernameBox.Text = ""; ShareNameBox.Text = "";
        LocalPortBox.Value = profile.Protocol == "smb" && OperatingSystem.IsWindows() ? 445 : profile.SuggestedLocalPort;
        Refresh();
    }
    public void SetSession(bool active, int port)
    {
        _active = active; _activePort = active ? port : null;
        LocalPortBox.IsEnabled = !active; SuggestPortButton.IsEnabled = !active;
        Refresh();
    }
    public void Refresh()
    {
        if (_profile is null || ConnectionHintText is null) return;
        ProfileNameText.Text = _profile.Name;
        ProfileDetailsText.Text = $"{_profile.Protocol.ToUpperInvariant()} · {_profile.Hostname}";
        if (_profile.IsRemoteControl)
        {
            ProxyOptions.IsVisible = false;
            SshOptions.IsVisible = false;
            SmbOptions.IsVisible = false;
            GuidanceText.Text = LocalizationService.T("点击“开始连接”将自动跳转至远程控制并向被控端发起配对。", "Click Connect to open Remote Control and request pairing with the host.");
            ConnectionHintText.Text = LocalizationService.T($"配对码: {_profile.PairingCode}", $"Pairing code: {_profile.PairingCode}");
            CopyButton.IsEnabled = false;
            LocalizationService.Apply(this);
            return;
        }
        ProxyOptions.IsVisible = !ServiceProtocols.IsWeb(_profile.Protocol);
        SshOptions.IsVisible = _profile.Protocol == "ssh";
        SmbOptions.IsVisible = _profile.Protocol == "smb";
        GuidanceText.Text = ProxyOptions.IsVisible ? ConnectionInstructions.Guidance(_profile, OperatingSystem.IsWindows()) : "";
        try
        {
            ConnectionHintText.Text = ConnectionInstructions.Build(_profile, LocalPort, UsernameBox.Text, ShareNameBox.Text, OperatingSystem.IsWindows());
            CopyButton.IsEnabled = !((_profile.Protocol == "ssh" && string.IsNullOrWhiteSpace(UsernameBox.Text))
                || (_profile.Protocol == "smb" && (string.IsNullOrWhiteSpace(ShareNameBox.Text) || (OperatingSystem.IsWindows() && LocalPort != 445))));
        }
        catch (ArgumentException ex) { ConnectionHintText.Text = ex.Message; CopyButton.IsEnabled = false; }
        LocalizationService.Apply(this);
    }
    private void Port_Changed(object? sender, NumericUpDownValueChangedEventArgs e) => Refresh();
    private void Input_Changed(object? sender, TextChangedEventArgs e) => Refresh();
    private void SuggestPort_Click(object? sender, RoutedEventArgs e)
    {
        if (_active) return;
        try { LocalPortBox.Value = ClientConnectionService.SuggestAvailablePort(); }
        catch (Exception ex) { ConnectionHintText.Text = ex.Message; }
    }
    private async void Copy_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_profile is not null && CopyButton.IsEnabled && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(ConnectionInstructions.Build(_profile, LocalPort, UsernameBox.Text, ShareNameBox.Text, OperatingSystem.IsWindows()));
        }
        catch (Exception ex) { ConnectionHintText.Text = ex.Message; }
    }
}
