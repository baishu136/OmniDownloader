using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// 添加自定义组件弹窗，用于配置并预留后续扩展组件的接入名称、说明、类型与入口
/// </summary>
public sealed partial class AddCustomComponentDialog : ContentDialog
{
    private readonly AppServices _services;

    public AddCustomComponentDialog(AppServices services)
    {
        _services = services;
        InitializeComponent();
    }

    private string _pickedFilePath = string.Empty;

    private async void BrowseLocalBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var window = _services.MainWindow;
            if (window is null) return;
            var path = await Helpers.NativeShellHelper.PickComponentFileAsync(window);
            if (string.IsNullOrWhiteSpace(path)) return;
            _pickedFilePath = path;
            PickedFileText.Text = System.IO.Path.GetFileName(path);

            if (string.Equals(System.IO.Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
            {
                // zip 包：复制并解压到本地组件目录，自动填充名称与入口路径
                var id = "local-" + System.IO.Path.GetFileNameWithoutExtension(path).ToLowerInvariant().Replace(' ', '-');
                var service = new ComponentRegistryService();
                var (directory, entryPoint) = await service.ImportLocalPackageAsync(path, id);
                EntryPointBox.Text = entryPoint;
                if (string.IsNullOrWhiteSpace(NameBox.Text)) NameBox.Text = System.IO.Path.GetFileNameWithoutExtension(path);
                if (string.IsNullOrWhiteSpace(DescriptionBox.Text))
                {
                    DescriptionBox.Text = _services.Loc.T("从本地压缩包导入，已解压至 %s", directory);
                }
            }
            else
            {
                EntryPointBox.Text = path;
                if (string.IsNullOrWhiteSpace(NameBox.Text)) NameBox.Text = System.IO.Path.GetFileNameWithoutExtension(path);
            }
            ErrorBar.IsOpen = false;
        }
        catch (Exception ex)
        {
            ErrorBar.Message = OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.ComponentImportFailed), ex.Message);
            ErrorBar.IsOpen = true;
        }
    }

    private void AddCustomComponentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var name = NameBox.Text.Trim();
        var desc = DescriptionBox.Text.Trim();
        var entry = EntryPointBox.Text.Trim();
        var author = AuthorBox.Text.Trim();
        var link = LinkBox.Text.Trim();
        var kind = (KindCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "extractor";

        if (string.IsNullOrWhiteSpace(name))
        {
            args.Cancel = true;
            ErrorBar.Message = _services.Loc.T("请填写组件名称");
            ErrorBar.IsOpen = true;
            Motion.PlayValidationShake(NameBox);
            return;
        }

        if (link.Length > 0 && !PublicLinkPolicy.TryNormalize(link, out link))
        {
            args.Cancel = true;
            ErrorBar.Message = OmniErrorCatalog.Format(OmniErrorCode.RepositoryUrlInvalid, _services.Loc.T("链接需为合法的 http:// 或 https:// 地址"));
            ErrorBar.IsOpen = true;
            Motion.PlayValidationShake(LinkBox);
            return;
        }

        _services.MainVm.SettingsVm.AddCustomComponent(name, desc, kind, entry, author, authorUrl: string.Empty, repositoryUrl: link);
    }
}
