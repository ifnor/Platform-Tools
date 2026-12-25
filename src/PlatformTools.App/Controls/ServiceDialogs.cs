using System;
using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using PlatformTools.App.Models;
using PlatformTools.App.Services;

namespace PlatformTools.App.Controls;

internal static class ServiceDialogs
{
    internal sealed record EditResult(PublishedService Service, bool Start);

    private const string IconShield = "M12,2 L4,5.5 V11.5 C4,16.8 7.4,21.6 12,23 C16.6,21.6 20,16.8 20,11.5 V5.5 Z";
    private const string IconKey = "M14,3 A6,6 0 1,0 19.6,11.2 L12,18.8 V21 H9 V18 H6 V15 H8.2 L10.8,12.4 A6,6 0 0,0 14,3 Z M15,7 A1.5,1.5 0 1,1 15,10 A1.5,1.5 0 1,1 15,7 Z";
    private const string IconLog = "M4,4 H20 A2,2 0 0,1 22,6 V18 A2,2 0 0,1 20,20 H4 A2,2 0 0,1 2,18 V6 A2,2 0 0,1 4,4 Z M6,9 L10,12 L6,15 M11,15 H17";

    public static Window Create(Window owner, string title, Control content, double width = 600, double height = 400, bool canResize = true)
    {
        var screen = owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary;
        var layout = screen is null ? new WindowLayout(width, height, width, height, 300, 200) : WindowLayoutPolicy.ForScreen(screen.WorkingArea.Width, screen.WorkingArea.Height, screen.Scaling);
        var dialog = new Window
        {
            Title = title,
            Content = content,
            Width = Math.Min(width, layout.MaxWidth),
            Height = Math.Min(height, layout.MaxHeight),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = owner.FontFamily,
            Icon = owner.Icon,
            Background = owner.Background,
            CanResize = canResize,
            CanMinimize = false,
            CanMaximize = false,
            ShowInTaskbar = false,
            MinWidth = Math.Min(380, layout.MaxWidth),
            MinHeight = Math.Min(240, layout.MaxHeight)
        };
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                dialog.Close();
                e.Handled = true;
            }
        };
        dialog.Opened += (_, _) => LocalizationService.Apply(dialog);
        return dialog;
    }

    private static Control BuildModernShell(string title, string? subtitle, string iconData, Control body, Control? footer = null, string accentHex = "#1677FF")
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };

        // Seamless Header blending with extended title bar
        var header = new Border
        {
            Padding = new Thickness(24, 16),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        header[!Border.BackgroundProperty] = Application.Current!.GetResourceObservable("SurfaceBrush").ToBinding();
        header[!Border.BorderBrushProperty] = Application.Current!.GetResourceObservable("LineBrush").ToBinding();

        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var iconBg = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(12),
            Margin = new Thickness(0, 0, 14, 0),
            Child = new Avalonia.Controls.Shapes.Path
            {
                Width = 19,
                Height = 19,
                Stretch = Stretch.Uniform,
                Data = Geometry.Parse(iconData),
                Fill = new SolidColorBrush(Color.Parse(accentHex)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        iconBg[!Border.BackgroundProperty] = Application.Current!.GetResourceObservable("AccentSoftBrush").ToBinding();
        headerGrid.Children.Add(iconBg);

        var titleStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.Bold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var sub = new TextBlock { Text = subtitle, FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
            sub.Classes.Add("muted");
            titleStack.Children.Add(sub);
        }
        Grid.SetColumn(titleStack, 1);
        headerGrid.Children.Add(titleStack);
        header.Child = headerGrid;
        root.Children.Add(header);

        // Body
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        // Footer
        if (footer is not null)
        {
            var footerBar = new Border
            {
                Padding = new Thickness(24, 14),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Child = footer
            };
            footerBar[!Border.BackgroundProperty] = Application.Current!.GetResourceObservable("SurfaceBrush").ToBinding();
            footerBar[!Border.BorderBrushProperty] = Application.Current!.GetResourceObservable("LineBrush").ToBinding();
            Grid.SetRow(footerBar, 2);
            root.Children.Add(footerBar);
        }

        return root;
    }

    public static async Task<EditResult?> EditAsync(Window owner, PublishedServiceManager manager, PublishedService? service = null, PublishedServiceDefinition? template = null)
    {
        var editor = new ServiceEditor(); editor.Load(service?.Definition ?? template);
        var dialog = Create(owner, LocalizationService.T("服务配置", "Service configuration"), editor, 680, 660);
        editor.CancelRequested += (_, _) => dialog.Close();
        editor.SaveRequested += (_, start) =>
        {
            try { dialog.Close(new EditResult(manager.Save(editor.Read()), start)); }
            catch (Exception ex) { editor.ShowError(ex.Message); }
        };
        return await dialog.ShowDialog<EditResult?>(owner);
    }

    public static Task<bool> ConfirmAsync(Window owner, string title, string message, string accept)
    {
        var bodyCard = new Border { Margin = new Thickness(24, 18), Padding = new Thickness(18) };
        bodyCard.Classes.Add("surface");
        bodyCard.Child = new ScrollViewer
        {
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 22, FontSize = 13 },
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = LocalizationService.T("取消", "Cancel") };
        var confirm = new Button { Content = accept };
        cancel.Classes.Add("secondary"); confirm.Classes.Add("primary");
        buttons.Children.Add(cancel); buttons.Children.Add(confirm);

        var shell = BuildModernShell(title, LocalizationService.T("请确认以下操作", "Please confirm this action"), IconShield, bodyCard, buttons);
        var dialog = Create(owner, title, shell, 520, 340, canResize: false);
        cancel.Click += (_, _) => dialog.Close(false);
        confirm.Click += (_, _) => dialog.Close(true);
        return dialog.ShowDialog<bool>(owner);
    }

    public static async Task<string?> RequestTokenAsync(Window owner, bool forDeletion = false)
    {
        var bodyCard = new Border { Margin = new Thickness(24, 18), Padding = new Thickness(18) };
        bodyCard.Classes.Add("surface");
        var body = new StackPanel { Spacing = 12 };
        var prompt = new TextBlock
        {
            Text = forDeletion
                ? LocalizationService.T("登录凭据没有清理权限。请输入具有 Cloudflare Tunnel 编辑及此域名 DNS 编辑、Zone 读取权限的 API Token，仅用于本次删除，不会保存。", "Enter an API token with Cloudflare Tunnel Edit and DNS Edit and Zone Read permissions for this zone. It is used only for this deletion and will not be saved.")
                : LocalizationService.T("请输入 Access API Token，仅用于本次启动，不会保存。", "Enter an Access API token for this start. It will not be saved."),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5
        };
        prompt.Classes.Add("muted");
        var input = new TextBox { PasswordChar = '●', PlaceholderText = "API Token" };
        body.Children.Add(prompt);
        body.Children.Add(input);
        bodyCard.Child = body;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = LocalizationService.T("取消", "Cancel") };
        var start = new Button { Content = forDeletion ? LocalizationService.T("继续删除", "Continue deletion") : LocalizationService.T("启动", "Start") };
        cancel.Classes.Add("secondary"); start.Classes.Add("primary");
        buttons.Children.Add(cancel); buttons.Children.Add(start);

        var title = forDeletion ? "Cloudflare · " + LocalizationService.T("删除服务", "Delete service") : "Cloudflare Access";
        var shell = BuildModernShell(title, LocalizationService.T("仅在当前操作内存中使用，不会保存", "Used in memory only; never saved"), IconKey, bodyCard, buttons);
        var dialog = Create(owner, title, shell, 520, forDeletion ? 360 : 320, canResize: false);
        void Submit()
        {
            if (!string.IsNullOrWhiteSpace(input.Text)) { var token = input.Text.Trim(); input.Text = ""; dialog.Close(token); }
        }
        cancel.Click += (_, _) => dialog.Close();
        start.Click += (_, _) => Submit();
        input.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Submit(); e.Handled = true; } };
        try { return await dialog.ShowDialog<string?>(owner); }
        finally { input.Text = ""; }
    }

    public static async Task<(bool Confirmed, string? Password)> RequestPtlinkPasswordAsync(Window owner, bool creating)
    {
        var bodyCard = new Border { Margin = new Thickness(24, 18), Padding = new Thickness(18) };
        bodyCard.Classes.Add("surface");
        var body = new StackPanel { Spacing = 12 };
        var prompt = new TextBlock
        {
            Text = creating
                ? LocalizationService.T("可为导出的 .ptlink 二进制文件设置密码（留空则不加密，仅保留完整性校验）。", "Optionally set a password to encrypt the exported binary .ptlink file (leave empty for integrity check only).")
                : LocalizationService.T("此 .ptlink 文件已加密，请输入密码以解锁。", "This .ptlink file is password-protected. Enter the password to unlock it."),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5
        };
        prompt.Classes.Add("muted");
        var input = new TextBox { PasswordChar = '●', PlaceholderText = creating ? LocalizationService.T("密码（可选）", "Password (optional)") : LocalizationService.T("密码", "Password") };
        body.Children.Add(prompt);
        body.Children.Add(input);
        bodyCard.Child = body;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = LocalizationService.T("取消", "Cancel") };
        var ok = new Button { Content = creating ? LocalizationService.T("导出", "Export") : LocalizationService.T("解锁", "Unlock") };
        cancel.Classes.Add("secondary"); ok.Classes.Add("primary");
        buttons.Children.Add(cancel); buttons.Children.Add(ok);

        var title = creating ? LocalizationService.T("保护 .ptlink 文件", "Protect .ptlink file") : LocalizationService.T("解锁 .ptlink 文件", "Unlock .ptlink file");
        var shell = BuildModernShell(title, "AES-256-GCM · SHA-256", IconKey, bodyCard, buttons);
        var dialog = Create(owner, title, shell, 500, 320, canResize: false);
        void Submit()
        {
            var pwd = string.IsNullOrEmpty(input.Text) ? null : input.Text;
            if (!creating && string.IsNullOrEmpty(pwd)) return;
            input.Text = "";
            dialog.Close((true, pwd));
        }
        cancel.Click += (_, _) => dialog.Close((false, (string?)null));
        ok.Click += (_, _) => Submit();
        input.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Submit(); e.Handled = true; } };
        try { return await dialog.ShowDialog<(bool, string?)>(owner); }
        finally { input.Text = ""; }
    }

    public static async Task<(bool Confirmed, string? Password, TimeSpan? Ttl)> RequestPtlinkExportAsync(Window owner)
    {
        var bodyCard = new Border { Margin = new Thickness(24, 18), Padding = new Thickness(18) };
        bodyCard.Classes.Add("surface");
        var body = new StackPanel { Spacing = 12 };
        var prompt = new TextBlock
        {
            Text = LocalizationService.T("可为导出的 .ptlink 二进制文件设置密码与有效期（密码留空仅保留完整性校验）。", "Optionally set a password and expiration for the exported binary .ptlink file."),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5
        };
        prompt.Classes.Add("muted");
        var input = new TextBox { PasswordChar = '●', PlaceholderText = LocalizationService.T("密码（可选）", "Password (optional)") };
        var ttlBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        ttlBox.Items.Add(LocalizationService.T("有效期：永不过期", "Expiration: Never"));
        ttlBox.Items.Add(LocalizationService.T("有效期：1 小时", "Expiration: 1 hour"));
        ttlBox.Items.Add(LocalizationService.T("有效期：24 小时", "Expiration: 24 hours"));
        ttlBox.Items.Add(LocalizationService.T("有效期：7 天", "Expiration: 7 days"));
        body.Children.Add(prompt);
        body.Children.Add(input);
        body.Children.Add(ttlBox);
        bodyCard.Child = body;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = LocalizationService.T("取消", "Cancel") };
        var ok = new Button { Content = LocalizationService.T("导出", "Export") };
        cancel.Classes.Add("secondary"); ok.Classes.Add("primary");
        buttons.Children.Add(cancel); buttons.Children.Add(ok);

        var title = LocalizationService.T("保护 .ptlink 文件", "Protect .ptlink file");
        var shell = BuildModernShell(title, "AES-256-GCM · SHA-256", IconKey, bodyCard, buttons);
        var dialog = Create(owner, title, shell, 500, 360, canResize: false);
        void Submit()
        {
            var pwd = string.IsNullOrEmpty(input.Text) ? null : input.Text;
            TimeSpan? ttl = ttlBox.SelectedIndex switch
            {
                1 => TimeSpan.FromHours(1),
                2 => TimeSpan.FromHours(24),
                3 => TimeSpan.FromDays(7),
                _ => null
            };
            input.Text = "";
            dialog.Close((true, pwd, ttl));
        }
        cancel.Click += (_, _) => dialog.Close((false, (string?)null, (TimeSpan?)null));
        ok.Click += (_, _) => Submit();
        input.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Submit(); e.Handled = true; } };
        try { return await dialog.ShowDialog<(bool, string?, TimeSpan?)>(owner); }
        finally { input.Text = ""; }
    }

    public static async Task ShowLogAsync(Window owner, PublishedService service)
    {
        var text = new TextBox
        {
            Text = service.Log,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, monospace"),
            FontSize = 12,
            Background = new SolidColorBrush(Color.Parse("#0F172A")),
            Foreground = new SolidColorBrush(Color.Parse("#E2E8F0")),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(14, 12)
        };
        var body = new Border
        {
            Margin = new Thickness(24, 18),
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.Parse("#0F172A")),
            BorderBrush = new SolidColorBrush(Color.Parse("#1E293B")),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = text
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var copy = new Button { Content = LocalizationService.T("复制日志", "Copy log") };
        var close = new Button { Content = LocalizationService.T("关闭", "Close") };
        copy.Classes.Add("secondary"); close.Classes.Add("primary");
        buttons.Children.Add(copy); buttons.Children.Add(close);

        var title = service.Name + " · " + LocalizationService.T("运行日志", "Runtime log");
        var shell = BuildModernShell(title, service.LocalAddress, IconLog, body, buttons);
        var dialog = Create(owner, title, shell, 800, 560);
        copy.Click += async (_, _) =>
        {
            if (dialog.Clipboard is { } clipboard && !string.IsNullOrEmpty(text.Text))
                await clipboard.SetTextAsync(text.Text);
        };
        close.Click += (_, _) => dialog.Close();

        void Changed(object? sender, PropertyChangedEventArgs e) { text.Text = service.Log; }
        service.PropertyChanged += Changed;
        try { await dialog.ShowDialog(owner); }
        finally { service.PropertyChanged -= Changed; }
    }
}
