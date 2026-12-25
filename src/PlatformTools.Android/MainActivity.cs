using System;
using System.IO;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Avalonia;
using Avalonia.Android;
using Avalonia.Threading;

namespace PlatformTools.Android;

[Activity(
    Label = "Platform Tools",
    Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode | ConfigChanges.KeyboardHidden)]
[IntentFilter(
    new[] { Intent.ActionView },
    Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
    DataScheme = "file",
    DataMimeType = "*/*",
    DataPathPattern = ".*\\.ptlink")]
[IntentFilter(
    new[] { Intent.ActionView },
    Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
    DataScheme = "content",
    DataMimeType = "*/*",
    DataPathPattern = ".*\\.ptlink")]
public sealed class MainActivity : AvaloniaMainActivity<AndroidApp>
{
    public static event EventHandler<byte[]>? PtlinkBytesReceived;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        if (FilesDir?.AbsolutePath is { Length: > 0 } filesDir)
            Environment.SetEnvironmentVariable("PLATFORMTOOLS_DATA_HOME", filesDir);
        base.OnCreate(savedInstanceState);
        TryDispatchIntent(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        TryDispatchIntent(intent);
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) =>
        base.CustomizeAppBuilder(builder).WithInterFont();

    private void TryDispatchIntent(Intent? intent)
    {
        if (intent?.Action != Intent.ActionView || intent.Data is null) return;
        try
        {
            using var stream = ContentResolver?.OpenInputStream(intent.Data);
            if (stream is null) return;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            if (bytes.Length > 0)
                Dispatcher.UIThread.Post(() => PtlinkBytesReceived?.Invoke(this, bytes));
        }
        catch { }
    }
}
