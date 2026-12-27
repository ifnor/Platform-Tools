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
        ApplyEdgeToEdgeChrome(immersive: false);
        TryDispatchIntent(Intent);
    }

    protected override void OnResume()
    {
        base.OnResume();
        AppResumed?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyEdgeToEdgeChrome(bool immersive)
    {
        if (Window is not { } win) return;
        try
        {
            WindowCompat.SetDecorFitsSystemWindows(win, false);
            var isNight = (Resources?.Configuration?.UiMode & global::Android.Content.Res.UiMode.NightMask) == global::Android.Content.Res.UiMode.NightYes;
            var bg = immersive
                ? global::Android.Graphics.Color.ParseColor("#070A0F")
                : global::Android.Graphics.Color.Transparent;
            win.DecorView.SetBackgroundColor(bg);
            var content = FindViewById(global::Android.Resource.Id.Content);
            if (content is not null)
            {
                content.SetBackgroundColor(bg);
                content.SetPadding(0, 0, 0, 0);
            }
#pragma warning disable CA1422
            win.SetStatusBarColor(global::Android.Graphics.Color.Transparent);
            win.SetNavigationBarColor(global::Android.Graphics.Color.Transparent);
            if (immersive)
                win.AddFlags(WindowManagerFlags.Fullscreen | WindowManagerFlags.LayoutNoLimits);
            else
                win.ClearFlags(WindowManagerFlags.Fullscreen | WindowManagerFlags.LayoutNoLimits);
#pragma warning restore CA1422
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                win.NavigationBarContrastEnforced = false;
            if (OperatingSystem.IsAndroidVersionAtLeast(28) && win.Attributes is { } attrs)
            {
                attrs.LayoutInDisplayCutoutMode = OperatingSystem.IsAndroidVersionAtLeast(30)
                    ? LayoutInDisplayCutoutMode.Always
                    : LayoutInDisplayCutoutMode.ShortEdges;
                win.Attributes = attrs;
            }
            var controller = WindowCompat.GetInsetsController(win, win.DecorView);
            if (controller is not null)
            {
                controller.AppearanceLightStatusBars = !immersive && !isNight;
                controller.AppearanceLightNavigationBars = !immersive && !isNight;
                controller.SystemBarsBehavior = WindowInsetsControllerCompat.BehaviorShowTransientBarsBySwipe;
                var types = WindowInsetsCompat.Type.StatusBars() | WindowInsetsCompat.Type.NavigationBars();
                if (immersive) controller.Hide(types);
                else controller.Show(types);
            }
        }
        catch { }
    }

    public static void SetImmersiveFullscreen(bool enabled)
    {
        var act = _current;
        if (act is null) return;
        act.RunOnUiThread(() => act.ApplyEdgeToEdgeChrome(enabled));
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

    public static void PerformHapticTick()
    {
        var act = _current;
        if (act?.Window?.DecorView is not { } view) return;
        act.RunOnUiThread(() =>
        {
            try { view.PerformHapticFeedback(FeedbackConstants.ClockTick); } catch { }
        });
    }

    public static void TryApplyMaterialYouDynamicColors(Avalonia.Application app)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(31)) return;
        var ctx = _current ?? global::Android.App.Application.Context;
        if (ctx is null) return;
        try
        {
            static Avalonia.Media.Color ReadColor(Context c, int resId)
            {
                var argb = c.GetColor(resId);
                return Avalonia.Media.Color.FromArgb(
                    (byte)((argb >> 24) & 0xFF),
                    (byte)((argb >> 16) & 0xFF),
                    (byte)((argb >> 8) & 0xFF),
                    (byte)(argb & 0xFF));
            }

            if (app.Resources.ThemeDictionaries.TryGetValue(Avalonia.Styling.ThemeVariant.Light, out var lightObj) &&
                lightObj is Avalonia.Controls.ResourceDictionary light)
            {
                light["M3Primary"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemAccent1600));
                light["M3PrimaryContainer"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemAccent1100));
                light["M3OnPrimaryContainer"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemAccent1900));
                light["M3SecondaryContainer"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemAccent2100));
                light["M3OnSecondaryContainer"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemAccent2900));
                light["M3Surface"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemNeutral110));
                light["M3SurfaceContainerLow"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemNeutral10));
                light["M3SurfaceContainer"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemNeutral150));
                light["M3SurfaceContainerHigh"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemNeutral1100));
            }

            if (app.Resources.ThemeDictionaries.TryGetValue(Avalonia.Styling.ThemeVariant.Dark, out var darkObj) &&
                darkObj is Avalonia.Controls.ResourceDictionary dark)
            {
                dark["M3Primary"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemAccent1200));
                dark["M3OnPrimary"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemAccent1800));
                dark["M3PrimaryContainer"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemAccent1700));
                dark["M3OnPrimaryContainer"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemAccent1100));
                dark["M3SecondaryContainer"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemAccent2700));
                dark["M3OnSecondaryContainer"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemAccent2100));
                dark["M3Surface"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemNeutral1900));
                dark["M3SurfaceContainerLow"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemNeutral1800));
                dark["M3SurfaceContainer"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemNeutral1800));
                dark["M3SurfaceContainerHigh"] = new Avalonia.Media.SolidColorBrush(ReadColor(ctx, global::Android.Resource.Color.SystemNeutral1700));
            }
        }
        catch { /* Fallback to static MD3 palette on OEM ROMs without dynamic color resources. */ }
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
