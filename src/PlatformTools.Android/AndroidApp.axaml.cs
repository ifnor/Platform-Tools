using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace PlatformTools.Android;

public partial class AndroidApp : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        MainActivity.TryApplyMaterialYouDynamicColors(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
            singleView.MainView = new MobileShellView();
        base.OnFrameworkInitializationCompleted();
    }
}
