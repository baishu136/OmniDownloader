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

    private async void ShowExtensionDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var outputBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Height = 360,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Text = "正在按需采样扩展中心与运行时诊断快照…"
        };
        ScrollViewer.SetVerticalScrollBarVisibility(outputBox, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(outputBox, ScrollBarVisibility.Auto);

        async Task RefreshDiagAsync()
        {
            try { outputBox.Text = await Vm.GetExtensionDiagnosticsJsonAsync(); }
            catch (Exception ex) { outputBox.Text = $"诊断采集失败: {ex.Message}"; }
        }

        _ = RefreshDiagAsync();
        var dialog = new ContentDialog
        {
            Title = "OmniCore V2 运行诊断（按需采样，关闭即停）",
            Content = new StackPanel { Spacing = 8, MinWidth = 600, Children = { outputBox } },
            PrimaryButtonText = "刷新快照",
            CloseButtonText = "关闭",
            XamlRoot = XamlRoot
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            var d = args.GetDeferral();
            try { await RefreshDiagAsync(); }
            finally { d.Complete(); }
        };
        await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
    }

    private async void ManageCorePluginVersionsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        var item = Vm.CorePlugins.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        if (item is null) return;

        var infoText = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
        var versionsBox = new ComboBox { MinWidth = 280, PlaceholderText = "选择要回滚的历史版本" };
        var statusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };

        var permList = item.Permissions.Count > 0 ? string.Join(", ", item.Permissions) : "最小默认权限";
        var domainList = item.AllowedDomains.Count > 0 ? string.Join(", ", item.AllowedDomains) : "未限制";
        infoText.Text = $"信任等级: {item.TrustBadge} ({item.TrustLevel})\n声明权限: {permList}\n许可域名: {domainList}";

        try
        {
            var hist = await Vm.GetCorePluginVersionsAsync(id);
            foreach (var v in hist.Versions.Where(v => v.CanRollback))
            {
                versionsBox.Items.Add(v.Version);
            }
            if (versionsBox.Items.Count > 0) versionsBox.SelectedIndex = 0;
            else statusText.Text = $"当前活动版本 v{item.Version}（尚无更早可回滚历史快照）";
        }
        catch (Exception ex)
        {
            statusText.Text = $"读取版本历史失败: {ex.Message}";
        }

        var currentTrust = item.TrustLevel;
        var trustBtn = new Button
        {
            Content = currentTrust == "blocked" ? "解除封禁（恢复未验证本地）" : "安全封禁并撤销运行中操作"
        };
        trustBtn.Click += async (_, _) =>
        {
            try
            {
                var nextTrust = currentTrust == "blocked" ? "unverified_local" : "blocked";
                await Vm.SetCorePluginTrustAsync(id, nextTrust, revokeActive: nextTrust == "blocked");
                currentTrust = nextTrust;
                trustBtn.Content = currentTrust == "blocked" ? "解除封禁（恢复未验证本地）" : "安全封禁并撤销运行中操作";
                statusText.Text = $"已切换信任等级至 {nextTrust}";
            }
            catch (Exception ex)
            {
                statusText.Text = $"更新信任等级失败: {ex.Message}";
            }
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 480 };
        panel.Children.Add(infoText);
        panel.Children.Add(versionsBox);
        panel.Children.Add(trustBtn);
        panel.Children.Add(statusText);

        var dialog = new ContentDialog
        {
            Title = $"版本回滚与权限治理 · {item.Name}",
            Content = panel,
            PrimaryButtonText = versionsBox.Items.Count > 0 ? "回滚至所选版本" : string.Empty,
            IsPrimaryButtonEnabled = versionsBox.Items.Count > 0,
            CloseButtonText = "关闭",
            XamlRoot = XamlRoot
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var ver = versionsBox.SelectedItem?.ToString();
            if (string.IsNullOrWhiteSpace(ver)) return;
            var d = args.GetDeferral();
            try { await Vm.RollbackCorePluginAsync(id, ver); }
            catch (Exception ex) { args.Cancel = true; statusText.Text = $"回滚失败: {ex.Message}"; }
            finally { d.Complete(); }
        };
        await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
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
