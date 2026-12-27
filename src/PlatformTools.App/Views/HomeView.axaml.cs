using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using PlatformTools.App.Services;

namespace PlatformTools.App.Views;

public partial class HomeView : UserControl
{
    public event EventHandler? PublishRequested;
    public event EventHandler? ConnectRequested;
    public event EventHandler? RemoteRequested;

    public HomeView()
    {
        InitializeComponent();
        RefreshRecents();
        AppSettingsService.Current.Changed += (_, _) => RefreshRecents();
        PublishedServiceManager.Current.Changed += (_, _) => ServiceSummary.Text = PublishedServiceManager.Current.Summary;
        ServiceSummary.Text = PublishedServiceManager.Current.Summary;
    }

    private void Publish_Click(object? sender, RoutedEventArgs e) => PublishRequested?.Invoke(this, EventArgs.Empty);
    private void Connect_Click(object? sender, RoutedEventArgs e) => ConnectRequested?.Invoke(this, EventArgs.Empty);
    private void Remote_Click(object? sender, RoutedEventArgs e) => RemoteRequested?.Invoke(this, EventArgs.Empty);

    private async void CopyRecent_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string address || string.IsNullOrWhiteSpace(address)) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(address);
            var orig = btn.Content;
            btn.Content = "已复制";
            await Task.Delay(1200);
            btn.Content = orig;
        }
    }

    public void RefreshRecents()
    {
        var items = AppSettingsService.Current.Settings.RecentServices.ToArray();
        RecentItems.ItemsSource = items;
        RecentItems.IsVisible = items.Length > 0;
        EmptyState.IsVisible = items.Length == 0;
    }
}
