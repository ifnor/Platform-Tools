using System;
using System.Collections.Generic;

namespace PlatformTools.App.Models;

public sealed class AppSettings
{
    public string Language { get; set; } = "system";
    public string Theme { get; set; } = "system";
    public bool AutoUpdateCloudflared { get; set; } = true;
    public bool LaunchAtStartup { get; set; }
    public bool StartMinimizedToTray { get; set; }
    public bool UnattendedAccessEnabled { get; set; }
    public string UnattendedPasscodeSalt { get; set; } = "";
    public string UnattendedPasscodeHash { get; set; } = "";
    public bool PermanentPairingEnabled { get; set; }
    public string PermanentPairingCode { get; set; } = "";
    public bool UseSelfHostedSignaling { get; set; }
    public string CustomSignalingUrl { get; set; } = "";
    public string CustomStunServer { get; set; } = "";
    public List<string> TrustedRemoteDeviceIds { get; set; } = [];
    public List<SavedRemotePeer> SavedRemotePeers { get; set; } = [];
    public List<RecentService> RecentServices { get; set; } = [];
}

public sealed record SavedRemotePeer(string Label, string SignalingUrl, string PairingCode, DateTimeOffset LastUsedUtc);

public sealed record RecentService(string Name, string Protocol, string Address, DateTimeOffset LastUsedUtc)
{
    public string LastUsedDisplay => LastUsedUtc.ToLocalTime().ToString("g");
}
