using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.ViewModels;

/// <summary>
/// 自定义 Cookie 卡片视图模型：把后端元数据合成为可读的平台标签、有效性徽章与副文案。
/// 只展示元数据，任何情况下都不持有 Cookie 明文。
/// </summary>
public sealed class CustomCookieCardVm : INotifyPropertyChanged
{
    private bool _verifying;

    public CustomCookieCardVm(CustomCookieItem item)
    {
        Item = item;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public CustomCookieItem Item { get; private set; }

    public string Id => Item.Id;
    public bool Enabled => Item.Enabled;

    private static LocalizationService Loc => LocalizationService.Instance;

    /// <summary>标题优先用用户命名，其次主域名。</summary>
    public string Title
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Item.Name)) return Item.Name;
            var primary = Item.Domains.FirstOrDefault();
            return string.IsNullOrWhiteSpace(primary) ? Item.Url : primary;
        }
    }

    /// <summary>识别平台标签（最多展示 3 个，其余折叠为 +N）。</summary>
    public IReadOnlyList<string> PlatformTags
    {
        get
        {
            var platforms = Item.DetectedPlatforms.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList();
            if (platforms.Count == 0)
            {
                platforms = Item.Domains.Take(1).ToList();
            }
            if (platforms.Count <= 3) return platforms;
            return platforms.Take(3).Append($"+{platforms.Count - 3}").ToList();
        }
    }

    public bool HasPlatformTags => PlatformTags.Count > 0;

    public string StatusText
    {
        get
        {
            if (!Item.Enabled) return Loc.T("已停用");
            // 在线验活结论优先于静态分析：接口判定失效/风控时以真实可用性为准。
            if (OnlineStatus == "ONLINE_EXPIRED") return Loc.T("在线检测失效");
            if (OnlineStatus == "CHALLENGE_REQUIRED") return Loc.T("风控拦截待确认");
            return (Item.ValidityStatus ?? string.Empty).ToUpperInvariant() switch
            {
                "VALID" when IsOnlineValid => Loc.T("在线验证有效 · %d 项", Math.Max(Item.ValidCookieCount, Item.CookieCount)),
                "VALID" => Loc.T("有效 · %d 项", Math.Max(Item.ValidCookieCount, Item.CookieCount)),
                "EXPIRING_SOON" => Loc.T("即将过期 · %d 项", Math.Max(Item.ValidCookieCount, Item.CookieCount)),
                "EXPIRED" => Loc.T("已过期"),
                "MISSING_AUTH" => Loc.T("缺少登录凭据"),
                "INVALID" => Loc.T("无法解析"),
                _ => Loc.T("未检测")
            };
        }
    }

    /// <summary>在线验活结果优先：ONLINE_EXPIRED / CHALLENGE_REQUIRED 需要覆盖静态结论。</summary>
    private bool IsOnlineValid =>
        string.Equals(Item.OnlineStatus, "ONLINE_VALID", StringComparison.OrdinalIgnoreCase);

    private string OnlineStatus => (Item.OnlineStatus ?? string.Empty).ToUpperInvariant();

    /// <summary>语义色：绿=有效，琥珀=风险，红=失效，灰=停用/未检测。</summary>
    public Brush StatusBrush
    {
        get
        {
            var key = StatusSeverityKey();
            return Application.Current.Resources.TryGetValue(key, out var brush) && brush is Brush b
                ? b
                : (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        }
    }

    public string StatusBackgroundKey => StatusSeverityKey() switch
    {
        "SystemFillColorSuccessBrush" => "OmniTagSurfaceBrush",
        _ => "OmniTagSurfaceBrush"
    };

    private string StatusSeverityKey()
    {
        if (!Item.Enabled) return "TextFillColorSecondaryBrush";
        if (OnlineStatus is "ONLINE_EXPIRED") return "SystemFillColorCriticalBrush";
        if (OnlineStatus is "CHALLENGE_REQUIRED") return "SystemFillColorCautionBrush";
        if (OnlineStatus is "NETWORK_ERROR") return "TextFillColorSecondaryBrush";
        return (Item.ValidityStatus ?? string.Empty).ToUpperInvariant() switch
        {
            "VALID" => "SystemFillColorSuccessBrush",
            "EXPIRING_SOON" => "SystemFillColorCautionBrush",
            "MISSING_AUTH" => "SystemFillColorCautionBrush",
            "EXPIRED" => "SystemFillColorCriticalBrush",
            "INVALID" => "SystemFillColorCriticalBrush",
            _ => "TextFillColorSecondaryBrush"
        };
    }

    public string SubText
    {
        get
        {
            var parts = new List<string>();
            var detail = string.IsNullOrWhiteSpace(Item.OnlineDetail) ? Item.ValidityDetail : Item.OnlineDetail;
            if (!string.IsNullOrWhiteSpace(detail)) parts.Add(Loc.TranslateBackendText(detail));
            var domainText = string.Join(", ", Item.Domains.Take(3));
            if (!string.IsNullOrWhiteSpace(domainText)) parts.Add(domainText);
            var checkedAt = FormatCheckedAt();
            if (!string.IsNullOrWhiteSpace(checkedAt)) parts.Add(Loc.T("最近检测 %s", checkedAt));
            return string.Join(" · ", parts);
        }
    }

    private string FormatCheckedAt()
    {
        if (string.IsNullOrWhiteSpace(Item.CheckedAt)) return string.Empty;
        return DateTimeOffset.TryParse(Item.CheckedAt, out var at)
            ? at.ToLocalTime().ToString("MM-dd HH:mm")
            : string.Empty;
    }

    public bool IsVerifying
    {
        get => _verifying;
        set
        {
            if (_verifying == value) return;
            _verifying = value;
            Notify(nameof(IsVerifying));
            Notify(nameof(CanVerify));
            Notify(nameof(VerifyVisibility));
        }
    }

    public bool CanVerify => !_verifying;
    public Visibility VerifyVisibility => _verifying ? Visibility.Collapsed : Visibility.Visible;

    public void Update(CustomCookieItem item)
    {
        Item = item;
        Notify(string.Empty);
    }

    public void NotifyStatus()
    {
        Notify(nameof(StatusText));
        Notify(nameof(StatusBrush));
        Notify(nameof(SubText));
        Notify(nameof(Enabled));
        Notify(nameof(Item));
    }

    private void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
