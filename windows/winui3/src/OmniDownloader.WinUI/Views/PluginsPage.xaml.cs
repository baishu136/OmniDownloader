using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace OmniDownloader.WinUI.Views;

public sealed partial class PluginsPage : Page, ICachedWorkspacePage
{
    private MainViewModel Main => AppServices.Current.MainVm;
    public SettingsViewModel Vm => Main.SettingsVm;

    public PluginsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Localized.RegisterRoot(this);
            Main.PropertyChanged += Main_PropertyChanged;
        };
        Unloaded += (_, _) => Main.PropertyChanged -= Main_PropertyChanged;
    }

    private void Main_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedNavKey) && Main.SelectedNavKey != "plugins")
            Vm.CancelPendingCorePluginRequests();
        if (e.PropertyName == nameof(MainViewModel.IsBackendConnected) && Main.SelectedNavKey == "plugins" && Main.IsBackendConnected)
            _ = Vm.RefreshCorePluginsAsync();
    }

    public void OnCacheActivated(bool isFirstActivation) { }

    public void OnNavigationSettled()
    {
        if (Main.SelectedNavKey == "plugins") _ = Vm.RefreshCorePluginsAsync();
    }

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
        await ShowCorePluginEditorDialogAsync(AppServices.Current.Loc.T("新建 / 导入跨端插件 (.omniplugin.json)"), NewPluginTemplateJson, isImport: true);

    private async void EditCorePluginBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        var loc = AppServices.Current.Loc;
        try
        {
            var json = await Vm.ExportCorePluginJsonAsync(id);
            await ShowCorePluginEditorDialogAsync(loc.T("编辑插件 · %s", id), json, isImport: false);
        }
        catch (Exception ex)
        {
            AppServices.Current.MainVm.Notify("读取插件源码失败：%s", InfoBarSeverity.Error, loc.TranslateBackendText(ex.Message));
        }
    }

    private async void ExportCorePluginBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        var loc = AppServices.Current.Loc;
        try
        {
            var json = await Vm.ExportCorePluginJsonAsync(id);
            var pkg = new DataPackage();
            pkg.SetText(json);
            Clipboard.SetContent(pkg);
            AppServices.Current.MainVm.Notify("已复制 %s 的可移植 .omniplugin.json，可直接粘贴至 Android / iOS 导入", InfoBarSeverity.Success, id);
        }
        catch (Exception ex)
        {
            AppServices.Current.MainVm.Notify("导出失败：%s", InfoBarSeverity.Error, loc.TranslateBackendText(ex.Message));
        }
    }

    private async void DeleteCorePluginBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } btn) return;
        FrameworkElement? card = null;
        DependencyObject? cur = btn;
        while (cur is not null)
        {
            if (cur is Border b && VisualTreeHelper.GetParent(b) == CorePluginsRepeater)
            {
                card = b;
                break;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        var capture = await LivingDeleteChoreography.PrepareAfterRealDeleteAsync(card, btn, CorePluginsRepeater);
        await Vm.DeleteOrResetCorePluginAsync(id);
        if (capture is not null)
        {
            LivingDeleteChoreography.Launch(capture, id);
        }
        else if (CorePluginsRepeater is not null && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
        {
            Motion.TriggerTopHairlineSweep(CorePluginsRepeater, durationMs: 320, monochrome: true);
        }
    }

    private async void ShowExtensionDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var loc = AppServices.Current.Loc;
        var outputBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Height = 360,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Text = loc.T("正在按需采样扩展中心与运行时诊断快照…")
        };
        ScrollViewer.SetVerticalScrollBarVisibility(outputBox, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(outputBox, ScrollBarVisibility.Auto);

        async Task RefreshDiagAsync()
        {
            try { outputBox.Text = await Vm.GetExtensionDiagnosticsJsonAsync(); }
            catch (Exception ex) { outputBox.Text = loc.T("诊断采集失败：%s", loc.TranslateBackendText(ex.Message)); }
        }

        _ = RefreshDiagAsync();
        var dialog = new ContentDialog
        {
            Title = loc.T("OmniCore V2 运行诊断（按需采样，关闭即停）"),
            Content = new StackPanel { Spacing = 8, MinWidth = 600, Children = { outputBox } },
            PrimaryButtonText = loc.T("刷新快照"),
            CloseButtonText = loc.T("关闭"),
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
        var loc = AppServices.Current.Loc;

        var infoText = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
        var versionsBox = new ComboBox { MinWidth = 280, PlaceholderText = loc.T("选择要回滚的历史版本") };
        var statusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };

        var permList = item.Permissions.Count > 0 ? string.Join(", ", item.Permissions) : loc.T("最小默认权限");
        var domainList = item.AllowedDomains.Count > 0 ? string.Join(", ", item.AllowedDomains) : loc.T("未限制");
        infoText.Text = loc.T("信任等级：%s (%s)\n声明权限：%s\n许可域名：%s", loc.T(item.TrustBadge), item.TrustLevel, permList, domainList);

        try
        {
            var hist = await Vm.GetCorePluginVersionsAsync(id);
            foreach (var v in hist.Versions.Where(v => v.CanRollback))
            {
                versionsBox.Items.Add(v.Version);
            }
            if (versionsBox.Items.Count > 0) versionsBox.SelectedIndex = 0;
            else statusText.Text = loc.T("当前活动版本 v%s（尚无更早可回滚历史快照）", item.Version);
        }
        catch (Exception ex)
        {
            statusText.Text = loc.T("读取版本历史失败：%s", loc.TranslateBackendText(ex.Message));
        }

        var currentTrust = item.TrustLevel;
        var trustBtn = new Button
        {
            Content = loc.T(currentTrust == "blocked" ? "解除封禁（恢复未验证本地）" : "安全封禁并撤销运行中操作")
        };
        trustBtn.Click += async (_, _) =>
        {
            try
            {
                var nextTrust = currentTrust == "blocked" ? "unverified_local" : "blocked";
                await Vm.SetCorePluginTrustAsync(id, nextTrust, revokeActive: nextTrust == "blocked");
                currentTrust = nextTrust;
                trustBtn.Content = loc.T(currentTrust == "blocked" ? "解除封禁（恢复未验证本地）" : "安全封禁并撤销运行中操作");
                statusText.Text = loc.T("已切换信任等级至 %s", nextTrust);
            }
            catch (Exception ex)
            {
                statusText.Text = loc.T("更新信任等级失败：%s", loc.TranslateBackendText(ex.Message));
            }
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 480 };
        panel.Children.Add(infoText);
        panel.Children.Add(versionsBox);
        panel.Children.Add(trustBtn);
        panel.Children.Add(statusText);

        var dialog = new ContentDialog
        {
            Title = loc.T("版本回滚与权限治理 · %s", item.Name),
            Content = panel,
            PrimaryButtonText = versionsBox.Items.Count > 0 ? loc.T("回滚至所选版本") : string.Empty,
            IsPrimaryButtonEnabled = versionsBox.Items.Count > 0,
            CloseButtonText = loc.T("关闭"),
            XamlRoot = XamlRoot
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var ver = versionsBox.SelectedItem?.ToString();
            if (string.IsNullOrWhiteSpace(ver)) return;
            var d = args.GetDeferral();
            try { await Vm.RollbackCorePluginAsync(id, ver); }
            catch (Exception ex) { args.Cancel = true; statusText.Text = loc.T("回滚失败：%s", loc.TranslateBackendText(ex.Message)); }
            finally { d.Complete(); }
        };
        await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
    }

    private async void TestCorePluginBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        var loc = AppServices.Current.Loc;
        var urlBox = new TextBox { PlaceholderText = loc.T("输入测试链接（例如 https://example.com/demo.mp4）") };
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
            PlaceholderText = loc.T("点击「执行测试」查看插件解析结果或诊断信息")
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 520 };
        panel.Children.Add(urlBox);
        panel.Children.Add(capCombo);
        panel.Children.Add(outputBox);

        var dialog = new ContentDialog
        {
            Title = loc.T("受控干跑测试插件 · %s", id),
            Content = panel,
            PrimaryButtonText = loc.T("执行测试"),
            CloseButtonText = loc.T("关闭"),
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
                outputBox.Text = loc.T("测试异常：%s", loc.TranslateBackendText(ex.Message));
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
        var loc = AppServices.Current.Loc;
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
                statusText.Text = loc.T("已加载 %s.json（支持直接编辑后热重载，校验不通过会自动拦截）", sid);
            }
            catch (Exception ex)
            {
                statusText.Text = loc.T("加载失败：%s", loc.TranslateBackendText(ex.Message));
            }
        }

        specCombo.SelectionChanged += async (_, _) => await LoadSelectedAsync();
        await LoadSelectedAsync();

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        header.Children.Add(specCombo);
        var resetBtn = new Button { Content = loc.T("恢复默认") };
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
            Title = loc.T("编辑三端共享核心规范 (JSON)"),
            Content = panel,
            PrimaryButtonText = loc.T("校验并保存"),
            CloseButtonText = loc.T("关闭"),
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
                statusText.Text = loc.T("保存失败：%s", loc.TranslateBackendText(ex.Message));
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
        var loc = AppServices.Current.Loc;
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
            PrimaryButtonText = loc.T(isImport ? "校验并导入" : "校验并保存"),
            CloseButtonText = loc.T("取消"),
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
                errText.Text = loc.T("校验或保存失败：%s", loc.TranslateBackendText(ex.Message));
            }
            finally
            {
                deferral.Complete();
            }
        };

        await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
    }
}
