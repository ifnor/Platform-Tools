using System;
using System.IO;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using AndroidX.Core.View;
using Avalonia;
using Avalonia.Android;
using Avalonia.Threading;

namespace PlatformTools.Android;

[Activity(
    Label = "Platform Tools",
    Icon = "@mipmap/ic_launcher",
    Theme = "@style/PlatformToolsTheme",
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
public sealed class MainActivity : AvaloniaMainActivity
{
    public static event EventHandler<byte[]>? PtlinkBytesReceived;
    public static event EventHandler? AppResumed;
    private static MainActivity? _current;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        _current = this;
        if (FilesDir?.AbsolutePath is { Length: > 0 } filesDir)
            System.Environment.SetEnvironmentVariable("PLATFORMTOOLS_DATA_HOME", filesDir);
        base.OnCreate(savedInstanceState);
        if (Window is { } win)
            WindowCompat.SetDecorFitsSystemWindows(win, false);
        TryDispatchIntent(Intent);
    }

    protected override void OnResume()
    {
        base.OnResume();
        AppResumed?.Invoke(this, EventArgs.Empty);
    }

    public static void SetImmersiveFullscreen(bool enabled)
    {
        var act = _current;
        if (act?.Window is not { } win) return;
        act.RunOnUiThread(() =>
        {
            try
            {
                WindowCompat.SetDecorFitsSystemWindows(win, !enabled);
                var bg = enabled
                    ? global::Android.Graphics.Color.ParseColor("#070A0F")
                    : global::Android.Graphics.Color.Transparent;
                win.DecorView.SetBackgroundColor(bg);
                var content = act.FindViewById(global::Android.Resource.Id.Content);
                if (content is not null)
                {
                    content.SetBackgroundColor(bg);
                    if (enabled) content.SetPadding(0, 0, 0, 0);
                }
#pragma warning disable CA1422
                win.SetStatusBarColor(global::Android.Graphics.Color.Transparent);
                win.SetNavigationBarColor(global::Android.Graphics.Color.Transparent);
                if (enabled)
                    win.AddFlags(WindowManagerFlags.Fullscreen | WindowManagerFlags.LayoutNoLimits);
                else
                    win.ClearFlags(WindowManagerFlags.Fullscreen | WindowManagerFlags.LayoutNoLimits);
#pragma warning restore CA1422
                if (OperatingSystem.IsAndroidVersionAtLeast(28) && win.Attributes is { } attrs)
                {
                    attrs.LayoutInDisplayCutoutMode = enabled
                        ? (OperatingSystem.IsAndroidVersionAtLeast(30) ? LayoutInDisplayCutoutMode.Always : LayoutInDisplayCutoutMode.ShortEdges)
                        : LayoutInDisplayCutoutMode.Default;
                    win.Attributes = attrs;
                }
                var controller = WindowCompat.GetInsetsController(win, win.DecorView);
                if (controller is not null)
                {
                    controller.SystemBarsBehavior = WindowInsetsControllerCompat.BehaviorShowTransientBarsBySwipe;
                    var types = WindowInsetsCompat.Type.StatusBars() | WindowInsetsCompat.Type.NavigationBars();
                    if (enabled) controller.Hide(types);
                    else controller.Show(types);
                }
            }
            catch { }
        });
    }

    public static void SetLandscape(bool landscape)
    {
        var act = _current;
        if (act is null) return;
        act.RunOnUiThread(() =>
        {
            try
            {
                act.RequestedOrientation = landscape
                    ? ScreenOrientation.SensorLandscape
                    : ScreenOrientation.Unspecified;
            }
            catch { }
        });
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        TryDispatchIntent(intent);
    }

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
