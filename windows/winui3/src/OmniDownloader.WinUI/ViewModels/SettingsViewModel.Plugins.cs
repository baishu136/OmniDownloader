using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.ViewModels;

/// <summary>
/// 设置页统一核心服务、三层插件管理与可编辑规范 ViewModel 扩展。
/// </summary>
public sealed partial class SettingsViewModel
{
    public ObservableCollection<CorePluginItemDto> CorePlugins { get; } = new();
    public ObservableCollection<BuiltinResolverItemDto> BuiltinResolvers { get; } = new();
    public ObservableCollection<CoreSpecSummaryDto> CoreSpecs { get; } = new();

    private string _unifiedCoreSummaryText = "正在检测统一核心服务与扩展能力…";
    private string _unifiedCoreBadge = "OmniCore";
    private CancellationTokenSource? _refreshCorePluginsCts;
    private long _refreshCorePluginsSeq;

    public string UnifiedCoreSummaryText
    {
        get => _unifiedCoreSummaryText;
        private set => SetProperty(ref _unifiedCoreSummaryText, value);
    }

    public string UnifiedCoreBadge
    {
        get => _unifiedCoreBadge;
        private set => SetProperty(ref _unifiedCoreBadge, value);
    }

    public void CancelPendingCorePluginRequests()
    {
        Interlocked.Increment(ref _refreshCorePluginsSeq);
        var prev = Interlocked.Exchange(ref _refreshCorePluginsCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            try { prev.Dispose(); } catch { }
        }
    }

    public async Task RefreshCorePluginsAsync()
    {
        if (!_main.IsBackendConnected) return;
        var seq = Interlocked.Increment(ref _refreshCorePluginsSeq);
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _refreshCorePluginsCts, cts);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            try { prev.Dispose(); } catch { }
        }
        var ct = cts.Token;

        try
        {
            var caps = await _services.ApiClient.GetV2CapabilitiesAsync(ct);
            var resp = await _services.ApiClient.GetCorePluginsAsync(includeScript: false, ct);
            var specsResp = await _services.ApiClient.GetCoreSpecsAsync(ct);
            if (ct.IsCancellationRequested || seq != Volatile.Read(ref _refreshCorePluginsSeq)) return;

            CorePlugins.Clear();
            foreach (var p in resp.Plugins) CorePlugins.Add(p);

            BuiltinResolvers.Clear();
            foreach (var r in resp.BuiltinResolvers) BuiltinResolvers.Add(r);

            CoreSpecs.Clear();
            foreach (var s in specsResp.Specs) CoreSpecs.Add(s);

            if (resp.Info is not null)
            {
                var jsText = resp.Info.JsRuntime?.Available == true
                    ? resp.Info.JsRuntime.Engine
                    : "未检测到";
                var protoTag = caps.ProtocolVersion >= 2 ? "API v2" : "API v1 兼容";
                UnifiedCoreBadge = $"{protoTag} · Spec v{resp.Info.SpecVersion} · {resp.Info.EnabledPluginCount}/{resp.Info.PluginCount} 启用";
                UnifiedCoreSummaryText = $"平台注册表 {resp.Info.PlatformCount} 站 · JS 运行时: {jsText} · 支持 JSON / JS / yt-dlp / Python 热重载";
            }
        }
        catch (OperationCanceledException)
        {
            // 页面切换或更新的刷新请求已接管，静默丢弃旧请求结果
        }
        catch (Exception ex)
        {
            if (seq == Volatile.Read(ref _refreshCorePluginsSeq))
            {
                UnifiedCoreSummaryText = $"读取统一核心插件失败: {ex.Message}";
            }
        }
    }

    [RelayCommand]
    private async Task ReloadCorePluginsAsync()
    {
        try
        {
            await _services.ApiClient.ReloadCorePluginsAsync();
            await RefreshCorePluginsAsync();
            _main.Notify("已热重载共享核心规范与全部插件", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            _main.Notify($"重载插件失败: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    public async Task SetCorePluginEnabledAsync(string pluginId, bool enabled)
    {
        try
        {
            await _services.ApiClient.PatchCorePluginAsync(pluginId, enabled: enabled);
            await RefreshCorePluginsAsync();
            _main.Notify(enabled ? $"已启用 {pluginId}" : $"已停用 {pluginId}", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            _main.Notify($"更新插件状态失败: {ex.Message}", InfoBarSeverity.Error);
            await RefreshCorePluginsAsync();
        }
    }

    public async Task SaveCorePluginJsonAsync(string jsonText)
    {
        using var doc = JsonDocument.Parse(jsonText);
        var saved = await _services.ApiClient.InstallExtensionTxAsync(doc.RootElement.Clone(), source: "local_edit");
        await RefreshCorePluginsAsync();
        _main.Notify($"插件「{saved.Name}」已通过事务校验并热生效 (v{saved.Version})", InfoBarSeverity.Success);
    }

    public async Task ImportCorePluginJsonAsync(string jsonText)
    {
        using var doc = JsonDocument.Parse(jsonText);
        var saved = await _services.ApiClient.InstallExtensionTxAsync(doc.RootElement.Clone(), source: "import");
        await RefreshCorePluginsAsync();
        var msg = saved.Enabled
            ? $"插件「{saved.Name}」已通过完整性校验并导入 (v{saved.Version})"
            : $"插件「{saved.Name}」已安全导入（未验证代码插件默认禁用，请审核后手动启用）";
        _main.Notify(msg, saved.Enabled ? InfoBarSeverity.Success : InfoBarSeverity.Informational);
    }

    public Task<ExtensionVersionsResponseDto> GetCorePluginVersionsAsync(string pluginId) =>
        _services.ApiClient.GetExtensionVersionsAsync(pluginId);

    public async Task RollbackCorePluginAsync(string pluginId, string? targetVersion = null)
    {
        var rb = await _services.ApiClient.RollbackExtensionAsync(pluginId, targetVersion);
        await RefreshCorePluginsAsync();
        _main.Notify($"插件 {pluginId} 已从 v{rb.FromVersion} 回滚至 v{rb.RolledBackTo}", InfoBarSeverity.Success);
    }

    public async Task SetCorePluginTrustAsync(string pluginId, string trustLevel, bool revokeActive = true)
    {
        var res = await _services.ApiClient.SetExtensionTrustAsync(pluginId, trustLevel, revokeActive);
        await RefreshCorePluginsAsync();
        var note = res.CancelledActiveOperations > 0 ? $"（已中止 {res.CancelledActiveOperations} 个在途操作）" : string.Empty;
        _main.Notify($"已更新 {pluginId} 信任等级为 {trustLevel}{note}", InfoBarSeverity.Informational);
    }

    public async Task<string> GetExtensionDiagnosticsJsonAsync()
    {
        var diag = await _services.ApiClient.GetExtensionDiagnosticsAsync();
        return JsonSerializer.Serialize(diag, new JsonSerializerOptions { WriteIndented = true });
    }

    public async Task DeleteOrResetCorePluginAsync(string pluginId)
    {
        try
        {
            await _services.ApiClient.DeleteCorePluginAsync(pluginId);
            await RefreshCorePluginsAsync();
            _main.Notify($"已清理/重置插件 {pluginId}", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            _main.Notify($"操作失败: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    public async Task<string> ExportCorePluginJsonAsync(string pluginId)
    {
        var raw = await _services.ApiClient.ExportCorePluginTextAsync(pluginId);
        using var doc = JsonDocument.Parse(raw);
        return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
    }

    public Task<CorePluginTestResultDto> TestCorePluginAsync(string pluginId, string url, string capability) =>
        _services.ApiClient.TestCorePluginAsync(pluginId, url, capability);

    public async Task<string> LoadCoreSpecJsonAsync(string specId)
    {
        var detail = await _services.ApiClient.GetCoreSpecAsync(specId);
        return JsonSerializer.Serialize(detail.Data, new JsonSerializerOptions { WriteIndented = true });
    }

    public async Task SaveCoreSpecJsonAsync(string specId, string jsonText)
    {
        using var doc = JsonDocument.Parse(jsonText);
        await _services.ApiClient.SaveCoreSpecAsync(specId, doc.RootElement.Clone());
        await RefreshCorePluginsAsync();
        _main.Notify($"核心规范 {specId}.json 已保存并热重载", InfoBarSeverity.Success);
    }

    public async Task ResetCoreSpecAsync(string specId)
    {
        await _services.ApiClient.ResetCoreSpecAsync(specId);
        await RefreshCorePluginsAsync();
        _main.Notify($"核心规范 {specId}.json 已恢复默认", InfoBarSeverity.Informational);
    }
}
