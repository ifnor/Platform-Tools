using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PlatformTools.App.Models;
using PlatformTools.App.Services;

namespace PlatformTools.App.Controls;

public partial class LocalServiceEditor : UserControl
{
    public event EventHandler? SourceChanged;
    public string Kind => SourceBox.SelectedIndex switch { 1 => "http", 2 => "https", _ => "existing" };
    public bool IsBuiltIn => Kind != "existing";
    public LocalServiceEditor() => InitializeComponent();

    public void Load(PublishedServiceDefinition definition)
    {
        SourceBox.SelectedIndex = definition.LocalServiceKind switch { "http" or "test-page" or "files" => 1, "https" => 2, _ => 0 };
        FolderBox.Text = definition.SharedDirectory;
        CertificateBox.Text = definition.CertificatePath;
        PrivateKeyBox.Text = definition.PrivateKeyPath;
        if (definition.HasBuiltInService) PortBox.Value = new Uri(definition.LocalAddress).Port;
        else ChoosePort();
        Refresh();
    }

    public PublishedServiceDefinition Apply(PublishedServiceDefinition definition) => definition with
    {
        LocalServiceKind = Kind,
        SharedDirectory = IsBuiltIn ? (FolderBox.Text ?? "").Trim() : "",
        CertificatePath = Kind == "https" ? (CertificateBox.Text ?? "").Trim() : "",
        PrivateKeyPath = Kind == "https" ? (PrivateKeyBox.Text ?? "").Trim() : "",
        AllowFileUploads = false,
        Protocol = IsBuiltIn ? Kind : definition.Protocol,
        LocalAddress = IsBuiltIn ? $"{Kind}://127.0.0.1:{(int)(PortBox.Value ?? 8787)}" : definition.LocalAddress,
        ClientPreset = IsBuiltIn ? null : definition.ClientPreset
    };

    private void Source_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (BuiltInOptions is null) return;
        Refresh(); SourceChanged?.Invoke(this, EventArgs.Empty);
    }
    private void Refresh() { BuiltInOptions.IsVisible = IsBuiltIn; TlsOptions.IsVisible = Kind == "https"; }
    private void ChoosePort_Click(object? sender, RoutedEventArgs e) => ChoosePort();
    private void ChoosePort()
    {
        try { PortBox.Value = ClientConnectionService.SuggestAvailablePort(); NoticeText.Text = ""; }
        catch (Exception ex) { NoticeText.Text = ex.Message; }
    }
    private async void ChooseFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } owner) return;
        try
        {
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            { Title = LocalizationService.T("选择目录", "Choose folder"), AllowMultiple = false });
            if (folders.FirstOrDefault() is { } folder)
            {
                var path = folder.TryGetLocalPath();
                if (path is null) throw new InvalidOperationException(LocalizationService.T("请选择本地文件夹。", "Choose a local folder."));
                FolderBox.Text = path;
            }
            NoticeText.Text = "";
        }
        catch (Exception ex) { NoticeText.Text = ex.Message; }
    }
}
