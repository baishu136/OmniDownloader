using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;

namespace OmniDownloader.WinUI.Views;

/// <summary>
/// 设置页统一核心服务、插件在线编辑器、受控干跑测试与核心规范编辑交互。
/// </summary>
public sealed partial class SettingsPage
{
    private const string NewPluginTemplateJson = """
{
  "schema": "omni-plugin/v1",
  "id": "my-custom-site",
  "name": "自定义站点插件",
  "version": "1.0.0",
  "author": "User",
  "description": "可跨 Windows / Android / iOS 互通的插件配置（支持 declarative / js / webview_capture / ytdlp / python）",
  "kind": "declarative",
  "enabled": true,
  "priority": 220,
  "platforms": ["*"],
  "capabilities": ["extractVideo"],
  "urlPatterns": ["^https?://example\\.com/video/.+"],
  "config": {},
  "declarative": {
    "mode": "direct_url",
    "defaultExt": "mp4"
  }
}
""";

    private async void CorePluginToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { Tag: string id } ts) return;
        var item = Vm.CorePlugins.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        if (item is null || item.Enabled == ts.IsOn) return;
        await Vm.SetCorePluginEnabledAsync(id, ts.IsOn);
    }

    private async void BuiltinResolverToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { Tag: string id } ts) return;
        var item = Vm.BuiltinResolvers.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
        if (item is null || item.Enabled == ts.IsOn) return;
        await Vm.SetCorePluginEnabledAsync(id, ts.IsOn);
    }

    private async void CreateCorePlugin_Click(object sender, RoutedEventArgs e) =>
        await ShowCorePluginEditorDialogAsync("新建 / 导入跨端插件 (.omniplugin.json)", NewPluginTemplateJson, isImport: true);

    private async void EditCorePluginBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        try
        {
            var json = await Vm.ExportCorePluginJsonAsync(id);
            await ShowCorePluginEditorDialogAsync($"编辑插件 · {id}", json, isImport: false);
        }
        catch (Exception ex)
        {
            AppServices.Current.MainVm.Notify($"读取插件源码失败: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    private async void ExportCorePluginBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        try
        {
            var json = await Vm.ExportCorePluginJsonAsync(id);
            var pkg = new DataPackage();
            pkg.SetText(json);
            Clipboard.SetContent(pkg);
            AppServices.Current.MainVm.Notify($"已复制 {id} 的可移植 .omniplugin.json，可直接粘贴至 Android / iOS 导入", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            AppServices.Current.MainVm.Notify($"导出失败: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    private async void DeleteCorePluginBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        await Vm.DeleteOrResetCorePluginAsync(id);
    }

    private async void TestCorePluginBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        var urlBox = new TextBox { PlaceholderText = "输入测试链接（例如 https://example.com/demo.mp4）" };
        var capCombo = new ComboBox { SelectedIndex = 0, MinWidth = 160 };
        capCombo.Items.Add("extractVideo");
        capCombo.Items.Add("extractImages");
        capCombo.Items.Add("beforeAnalyze");

        var outputBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 200,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            PlaceholderText = "点击「执行测试」查看插件解析结果或诊断信息"
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 520 };
        panel.Children.Add(urlBox);
        panel.Children.Add(capCombo);
        panel.Children.Add(outputBox);

        var dialog = new ContentDialog
        {
            Title = $"受控干跑测试插件 · {id}",
            Content = panel,
            PrimaryButtonText = "执行测试",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            var deferral = args.GetDeferral();
            try
            {
                var cap = capCombo.SelectedItem?.ToString() ?? "extractVideo";
                var res = await Vm.TestCorePluginAsync(id, urlBox.Text.Trim(), cap);
                outputBox.Text = JsonSerializer.Serialize(res, new JsonSerializerOptions { WriteIndented = true });
            }
            catch (Exception ex)
            {
                outputBox.Text = $"测试异常: {ex.Message}";
            }
            finally
            {
                deferral.Complete();
            }
        };

        await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
    }

    private async void EditCoreSpecs_Click(object sender, RoutedEventArgs e)
    {
        var specCombo = new ComboBox { MinWidth = 240 };
        specCombo.Items.Add("platforms");
        specCombo.Items.Add("error_catalog");
        specCombo.Items.Add("policies");
        specCombo.SelectedIndex = 0;

        var editor = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Height = 360,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12
        };
        ScrollViewer.SetVerticalScrollBarVisibility(editor, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(editor, ScrollBarVisibility.Auto);

        var statusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };

        async Task LoadSelectedAsync()
        {
            var sid = specCombo.SelectedItem?.ToString() ?? "platforms";
            try
            {
                editor.Text = await Vm.LoadCoreSpecJsonAsync(sid);
                statusText.Text = $"已加载 {sid}.json（支持直接编辑后热重载，校验不通过会自动拦截）";
            }
            catch (Exception ex)
            {
                statusText.Text = $"加载失败: {ex.Message}";
            }
        }

        specCombo.SelectionChanged += async (_, _) => await LoadSelectedAsync();
        await LoadSelectedAsync();

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        header.Children.Add(specCombo);
        var resetBtn = new Button { Content = "恢复默认" };
        resetBtn.Click += async (_, _) =>
        {
            var sid = specCombo.SelectedItem?.ToString() ?? "platforms";
            await Vm.ResetCoreSpecAsync(sid);
            await LoadSelectedAsync();
        };
        header.Children.Add(resetBtn);

        var panel = new StackPanel { Spacing = 10, MinWidth = 620 };
        panel.Children.Add(header);
        panel.Children.Add(editor);
        panel.Children.Add(statusText);

        var dialog = new ContentDialog
        {
            Title = "编辑三端共享核心规范 (JSON)",
            Content = panel,
            PrimaryButtonText = "校验并保存",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                var sid = specCombo.SelectedItem?.ToString() ?? "platforms";
                await Vm.SaveCoreSpecJsonAsync(sid, editor.Text);
            }
            catch (Exception ex)
            {
                args.Cancel = true;
                statusText.Text = $"保存失败: {ex.Message}";
            }
            finally
            {
                deferral.Complete();
            }
        };

        await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
    }

    private async Task ShowCorePluginEditorDialogAsync(string title, string initialJson, bool isImport = false)
    {
        var editor = new TextBox
        {
            Text = initialJson,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Height = 380,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12
        };
        ScrollViewer.SetVerticalScrollBarVisibility(editor, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(editor, ScrollBarVisibility.Auto);

        var errText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 10, MinWidth = 620 };
        panel.Children.Add(editor);
        panel.Children.Add(errText);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = panel,
            PrimaryButtonText = isImport ? "校验并导入" : "校验并保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                if (isImport)
                    await Vm.ImportCorePluginJsonAsync(editor.Text);
                else
                    await Vm.SaveCorePluginJsonAsync(editor.Text);
            }
            catch (Exception ex)
            {
                args.Cancel = true;
                errText.Text = $"校验或保存失败: {ex.Message}";
            }
            finally
            {
                deferral.Complete();
            }
        };

        await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
    }
}
