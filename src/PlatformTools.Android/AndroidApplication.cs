using System;
using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;

namespace PlatformTools.Android;

[Application]
public sealed class AndroidApplication : AvaloniaAndroidApplication<AndroidApp>
{
    public AndroidApplication(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) =>
        base.CustomizeAppBuilder(builder).WithInterFont();
}
