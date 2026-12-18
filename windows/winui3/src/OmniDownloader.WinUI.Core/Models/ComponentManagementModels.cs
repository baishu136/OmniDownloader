using System.Globalization;
using System.Text.Json.Serialization;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Core.Models;

/// <summary>
/// 主题强调色预设条目，支持系统默认与自定义 HEX 强调色规范化计算
/// </summary>
public sealed record ThemeColorPreset(string Key, string NameKey, string PreviewHex);

/// <summary>
/// 24 位无透明色通道（供 Core 层跨平台单元验证）
/// </summary>
public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public string ToHex() => $"#{R:X2}{G:X2}{B:X2}";
}

/// <summary>
/// WinUI 3 Fluent 强调色阶：基础色、亮色阶 1-3、暗色阶 1-3 与对比文字建议
/// </summary>
public sealed record AccentShadePalette(
    RgbColor Base,
    RgbColor Light1,
    RgbColor Light2,
    RgbColor Light3,
    RgbColor Dark1,
    RgbColor Dark2,
    RgbColor Dark3,
    bool DarkTextOnLightFill,
    bool DarkTextOnDarkFill);

/// <summary>
/// 自定义主题颜色工具类：规范化设置值、色阶推导与 WCAG 对比度文本判断
/// </summary>
public static class ThemeAccentHelper
{
    public const string SystemKey = "system";

    public static readonly IReadOnlyList<ThemeColorPreset> Presets = new ThemeColorPreset[]
    {
        new(SystemKey, "跟随系统", "#0078D4"),
        new("#3B5BDB", "钴蓝", "#3B5BDB"),
        new("#0078D4", "经典蓝", "#0078D4"),
        new("#8B5CF6", "暮光紫", "#8B5CF6"),
        new("#E11D48", "绯红", "#E11D48"),
        new("#059669", "翡翠绿", "#059669"),
        new("#D97706", "琥珀橙", "#D97706"),
        new("#EC4899", "樱花粉", "#EC4899"),
        new("#0891B2", "青碧", "#0891B2")
    };

    /// <summary>
    /// 规范化主题色设置值为 "system" 或标准大写 #RRGGBB；无效输入自动回退到 "system"
    /// </summary>
    public static string NormalizeSetting(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return SystemKey;
        var trimmed = value.Trim();
        if (string.Equals(trimmed, SystemKey, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return SystemKey;
        }
        return TryParseHexRgb(trimmed, out var rgb) ? rgb.ToHex() : SystemKey;
    }

    public static bool TryParseHexRgb(string? input, out RgbColor color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var s = input.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length == 8) s = s[2..]; // 兼容 #AARRGGBB 格式
        if (s.Length != 6) return false;

        if (byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
            byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
            byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            color = new RgbColor(r, g, b);
            return true;
        }
        return false;
    }

    public static AccentShadePalette ComputePalette(RgbColor baseColor)
    {
        var l1 = Blend(baseColor, new RgbColor(255, 255, 255), 0.18);
        var l2 = Blend(baseColor, new RgbColor(255, 255, 255), 0.34);
        var l3 = Blend(baseColor, new RgbColor(255, 255, 255), 0.50);
        var d1 = Blend(baseColor, new RgbColor(0, 0, 0), 0.12);
        var d2 = Blend(baseColor, new RgbColor(0, 0, 0), 0.25);
        var d3 = Blend(baseColor, new RgbColor(0, 0, 0), 0.38);

        return new AccentShadePalette(
            baseColor, l1, l2, l3, d1, d2, d3,
            DarkTextOnLightFill: ShouldUseDarkForeground(d1),
            DarkTextOnDarkFill: ShouldUseDarkForeground(l2));
    }

    public static bool ShouldUseDarkForeground(RgbColor bg)
    {
        var luminance = (0.2126 * bg.R + 0.7152 * bg.G + 0.0722 * bg.B) / 255.0;
        return luminance > 0.58;
    }

    private static RgbColor Blend(RgbColor a, RgbColor target, double weight)
    {
        var r = (byte)Math.Clamp((int)Math.Round(a.R + (target.R - a.R) * weight), 0, 255);
        var g = (byte)Math.Clamp((int)Math.Round(a.G + (target.G - a.G) * weight), 0, 255);
        var b = (byte)Math.Clamp((int)Math.Round(a.B + (target.B - a.B) * weight), 0, 255);
        return new RgbColor(r, g, b);
    }
}

/// <summary>
/// 主题明暗解析与防闪烁策略工具：确保窗口首帧与系统实际深浅一致，避免加载后二次反色闪烁
/// </summary>
public static class ThemeAppearanceLogic
{
    public static bool ResolveEffectiveDark(string? themePreference, bool osIsDark, bool rootIsLoaded, bool rootActualIsDark)
    {
        if (string.Equals(themePreference, "dark", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(themePreference, "light", StringComparison.OrdinalIgnoreCase)) return false;
        return rootIsLoaded ? rootActualIsDark : osIsDark;
    }

    public static bool ShouldReapplyOnActualThemeChanged(string? themePreference) =>
        !string.Equals(themePreference, "light", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(themePreference, "dark", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 窗口背景材质风格枚举（还原原默认原生参数并整合 Ghost-Downloader-3 多材质外观选项）
/// </summary>
public enum EffectiveBackdropKind
{
    Solid,
    NativeOriginal,
    MicaBase,
    MicaAlt,
    WallpaperMica,
    WallpaperMicaAlt,
    Acrylic,
    FrostedGlass,
    Aero,
    MonochromeHalftone
}

/// <summary>
/// 背景材质偏好解析与 Windows 10/11 兼容性差异化策略
/// </summary>
public static class BackdropStyleLogic
{
    public const string AutoKey = "auto";
    public const string MicaKey = "mica";
    public const string MicaAltKey = "mica_alt";
    public const string AcrylicKey = "acrylic";
    public const string FrostedGlassKey = "frosted_glass";
    public const string AeroKey = "aero";
    public const string SolidKey = "solid";
    public const string MonochromeHalftoneKey = "halftone";
    public static bool IsHalftone(EffectiveBackdropKind kind) => kind == EffectiveBackdropKind.MonochromeHalftone;
    public static bool IsCustom(EffectiveBackdropKind kind) => kind is EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.FrostedGlass or EffectiveBackdropKind.Aero or EffectiveBackdropKind.MonochromeHalftone;

    public static string NormalizeStyle(string? style) =>
        (style ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            MicaKey or MicaAltKey or "micaalt" or "mica-alt" => AutoKey,
            AcrylicKey => AcrylicKey,
            // 磨砂（玻璃）已合并进磨砂：常规状态下按默认磨砂（亚克力）呈现，旧偏好直接迁移为磨砂。
            FrostedGlassKey or "frostedglass" or "frosted-glass" or "acrylic_glass" or "acrylic-glass" => AcrylicKey,
            AeroKey or "glass" or "blur" => AeroKey,
            SolidKey or "none" or "pure" => SolidKey,
            MonochromeHalftoneKey or "monochrome_halftone" => MonochromeHalftoneKey,
            "halftone_color" or "color_halftone" => MonochromeHalftoneKey, // Legacy preferences only.
            "original" or "native" or "default" => AutoKey,
            _ => AutoKey
        };

    /// <summary>
    /// 规范化设置界面当前公开可见的背景风格（隐藏黑白半调入口时回退到原生默认，保留磨砂、玻璃与纯色选项）。
    /// </summary>
    public static string NormalizeVisibleStyle(string? style) =>
        NormalizeStyle(style) switch
        {
            SolidKey => SolidKey,
            AcrylicKey => AcrylicKey,
            AeroKey => AeroKey,
            _ => AutoKey
        };

    public static EffectiveBackdropKind ResolveEffectiveKind(
        string? requestedStyle,
        bool isDark,
        bool pureBlackDark,
        bool micaSupported,
        bool acrylicSupported,
        bool? transparentSupported = null,
        bool screenCaptureActive = false,
        bool aeroCaptureFallbackEnabled = true)
    {
        if (isDark && pureBlackDark)
        {
            return EffectiveBackdropKind.Solid;
        }

        var norm = NormalizeStyle(requestedStyle);
        var glassSupported = transparentSupported ?? acrylicSupported;
        var kind = norm switch
        {
            SolidKey => EffectiveBackdropKind.Solid,
            MonochromeHalftoneKey => EffectiveBackdropKind.MonochromeHalftone,
            FrostedGlassKey => glassSupported ? EffectiveBackdropKind.FrostedGlass : EffectiveBackdropKind.Solid,
            AeroKey => glassSupported ? EffectiveBackdropKind.Aero : EffectiveBackdropKind.Solid,
            AcrylicKey => acrylicSupported ? EffectiveBackdropKind.Acrylic : EffectiveBackdropKind.Solid,
            // 默认材质（auto）：完整回归添加 Ghost 背景前的原版原生参数（Win11 原生 Mica Base / Win10 原生 DesktopAcrylic）
            _ => (micaSupported || acrylicSupported)
                ? EffectiveBackdropKind.NativeOriginal
                : EffectiveBackdropKind.WallpaperMica
        };

        if (!screenCaptureActive) return kind;

        // 录屏（OBS 等）运行期间：磨砂自动切换为磨砂（玻璃）（经原生玻璃通道渲染，不占用桌面采样合成）。
        if (kind is EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.FrostedGlass)
        {
            return ResolveScreenCaptureFallback(kind, micaSupported, glassSupported);
        }

        // 玻璃（Aero）：恢复旧版实现——仅当录屏防闪烁开关生效时才回退云母，其余情况保持玻璃材质不变，避免被回退成纯黑。
        if (kind == EffectiveBackdropKind.Aero && aeroCaptureFallbackEnabled)
        {
            return ResolveScreenCaptureFallback(kind, micaSupported, glassSupported);
        }

        return kind;
    }

    /// <summary>
    /// 录屏时自动防闪烁：磨砂自动切换为磨砂（玻璃）（玻璃通道不可用时退回云母），玻璃切换为原生云母（Win11）或壁纸基色云母（Win10）；其余材质保持原样。
    /// 只返回运行时生效材质，不修改用户持久化的 <c>BackdropStyle</c>。
    /// </summary>
    public static EffectiveBackdropKind ResolveScreenCaptureFallback(EffectiveBackdropKind kind, bool micaSupported, bool frostedGlassSupported = true) =>
        kind switch
        {
            EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.FrostedGlass =>
                frostedGlassSupported
                    ? EffectiveBackdropKind.FrostedGlass
                    : (micaSupported ? EffectiveBackdropKind.MicaAlt : EffectiveBackdropKind.WallpaperMica),
            EffectiveBackdropKind.Aero =>
                micaSupported ? EffectiveBackdropKind.MicaAlt : EffectiveBackdropKind.WallpaperMica,
            _ => kind
        };

    /// <summary>
    /// 是否需要为录屏检测开启进程监视：磨砂（acrylic，录屏时自动切换为磨砂（玻璃））与玻璃（aero）需要检测录屏工具。
    /// </summary>
    public static bool RequiresScreenCaptureGuard(string? styleKey) =>
        NormalizeStyle(styleKey) is AcrylicKey or AeroKey;
}

/// <summary>
/// 持久化存储的用户自定义扩展组件条目，为后续接入外部插件与自定义引擎做准备
/// </summary>
public sealed class CustomComponentEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "extractor"; // extractor | postprocessor | service

    [JsonPropertyName("entryPoint")]
    public string EntryPoint { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    // === 组件市场扩展字段（旧 JSON 缺失时保持默认值，向后兼容） ===
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("sourceRepoId")]
    public string SourceRepoId { get; set; } = string.Empty;

    [JsonPropertyName("sourceRepoName")]
    public string SourceRepoName { get; set; } = string.Empty;

    [JsonPropertyName("packageId")]
    public string PackageId { get; set; } = string.Empty;

    [JsonPropertyName("glyph")]
    public string Glyph { get; set; } = string.Empty;

    [JsonPropertyName("installedPath")]
    public string InstalledPath { get; set; } = string.Empty;

    [JsonPropertyName("isFromMarketplace")]
    public bool IsFromMarketplace { get; set; }

    // === 作者与外部开源归属（旧 JSON 缺失时保持默认值，向后兼容） ===
    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("authorUrl")]
    public string AuthorUrl { get; set; } = string.Empty;

    [JsonPropertyName("repositoryUrl")]
    public string RepositoryUrl { get; set; } = string.Empty;

    [JsonPropertyName("homepageUrl")]
    public string HomepageUrl { get; set; } = string.Empty;

    [JsonPropertyName("license")]
    public string License { get; set; } = string.Empty;

    [JsonPropertyName("sourceRepoUrl")]
    public string SourceRepoUrl { get; set; } = string.Empty;

    [JsonPropertyName("isExternal")]
    public bool IsExternal { get; set; }

    public bool HasAuthor => !string.IsNullOrWhiteSpace(Author);

    public bool HasExternalLinks =>
        !string.IsNullOrWhiteSpace(RepositoryUrl) ||
        !string.IsNullOrWhiteSpace(HomepageUrl) ||
        !string.IsNullOrWhiteSpace(AuthorUrl) ||
        !string.IsNullOrWhiteSpace(SourceRepoUrl);

    /// <summary>列表/详情统一展示的作者文案，未填写时不占位。</summary>
    public string DisplayAuthor => HasAuthor ? Author.Trim() : string.Empty;
}

/// <summary>
/// 组件仓库条目：官方仓库只读不可删除，自定义仓库可启用/停用或移除。
/// </summary>
public sealed class ComponentRepositoryEntry
{
    [JsonIgnore]
    public string DisplayName => IsOfficial && Name == LocalStateService.OfficialComponentsRepoName
        ? LocalizationService.Instance.T(LocalStateService.OfficialComponentsRepoName) : Name;

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("isOfficial")]
    public bool IsOfficial { get; set; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("addedAt")]
    public string AddedAt { get; set; } = string.Empty;
}

/// <summary>registry.json v1 顶层结构</summary>
public sealed class ComponentRegistryDocument
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("repoId")]
    public string RepoId { get; set; } = string.Empty;

    [JsonPropertyName("repoName")]
    public string RepoName { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("updatedAt")]
    public string UpdatedAt { get; set; } = string.Empty;

    [JsonPropertyName("components")]
    public List<ComponentRegistryItem> Components { get; set; } = new();
}

/// <summary>registry.json 中的单个组件条目</summary>
public sealed class ComponentRegistryItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "extension";

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("minAppVersion")]
    public string MinAppVersion { get; set; } = string.Empty;

    [JsonPropertyName("arch")]
    public string Arch { get; set; } = "any";

    [JsonPropertyName("glyph")]
    public string Glyph { get; set; } = string.Empty;

    [JsonPropertyName("iconUrl")]
    public string IconUrl { get; set; } = string.Empty;

    [JsonPropertyName("entryPoint")]
    public string EntryPoint { get; set; } = string.Empty;

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("urls")]
    public List<string> Urls { get; set; } = new();

    /// <summary>available（可下载）/ unpublished（占位，不触发下载）</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = "available";

    [JsonPropertyName("statusNote")]
    public string StatusNote { get; set; } = string.Empty;

    // === 作者与外部开源归属（schemaVersion 1 可选字段） ===
    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("authorUrl")]
    public string AuthorUrl { get; set; } = string.Empty;

    [JsonPropertyName("repositoryUrl")]
    public string RepositoryUrl { get; set; } = string.Empty;

    [JsonPropertyName("homepageUrl")]
    public string HomepageUrl { get; set; } = string.Empty;

    [JsonPropertyName("license")]
    public string License { get; set; } = string.Empty;

    /// <summary>显式声明是否为外部/第三方组件；缺省时按仓库归属与作者推导。</summary>
    [JsonPropertyName("isExternal")]
    public bool? IsExternal { get; set; }

    public bool IsDownloadable =>
        string.Equals(Status, "available", StringComparison.OrdinalIgnoreCase)
        && Urls.Count > 0
        && Sha256.Length == 64;
}

/// <summary>组件市场列表项状态</summary>
public enum ComponentInstallState
{
    NotInstalled,
    Installed,
    UpdateAvailable,
    Unavailable
}

/// <summary>组件市场列表项：registry 条目 + 来源仓库 + 本地安装状态</summary>
public sealed class ComponentMarketplaceEntry
{
    public ComponentRegistryItem Item { get; init; } = new();
    public ComponentRepositoryEntry Repository { get; init; } = new();
    public ComponentInstallState State { get; init; } = ComponentInstallState.NotInstalled;
    public string InstalledVersion { get; init; } = string.Empty;

    public string Id => Item.Id;
    public string Name => Item.Name;
    public string Description => Item.Description;
    public string Version => Item.Version;
    public string Glyph => Item.Glyph;
    public string IconUrl => Item.IconUrl;
    public string RepoName => Repository.DisplayName;
    public bool IsOfficial => Repository.IsOfficial;
    public long SizeBytes => Item.SizeBytes;

    /// <summary>远端仓库条目常只带名称/版本/校验值，缺归属时回退到内置已知开源元数据。</summary>
    private ComponentAttributionInfo Attribution => ComponentAttribution.Resolve(Id, Name);

    public string Author => !string.IsNullOrWhiteSpace(Item.Author) ? Item.Author : Attribution.Author;
    public string AuthorUrl => !string.IsNullOrWhiteSpace(Item.AuthorUrl) ? Item.AuthorUrl : Attribution.Homepage;
    public string RepositoryUrl => !string.IsNullOrWhiteSpace(Item.RepositoryUrl) ? Item.RepositoryUrl : Attribution.Repository;
    public string HomepageUrl => !string.IsNullOrWhiteSpace(Item.HomepageUrl) ? Item.HomepageUrl : Attribution.Homepage;
    public string License => !string.IsNullOrWhiteSpace(Item.License) ? Item.License : Attribution.License;
    public string SourceRepoUrl => Repository.Url;
    public string StatusNote => Item.StatusNote;
    public string DisplayAuthor => string.IsNullOrWhiteSpace(Author) ? string.Empty : Author.Trim();
    public bool HasAuthor => !string.IsNullOrWhiteSpace(Author);

    /// <summary>官方仓库且作者为 OmniDownloader 才视为自有组件，其余一律按外部/第三方来源提示。</summary>
    public bool IsExternalSource =>
        Item.IsExternal ??
        (!Repository.IsOfficial || !string.Equals(Item.Author, "OmniDownloader", StringComparison.OrdinalIgnoreCase));

    public bool HasExternalLinks =>
        !string.IsNullOrWhiteSpace(RepositoryUrl) ||
        !string.IsNullOrWhiteSpace(HomepageUrl) ||
        !string.IsNullOrWhiteSpace(AuthorUrl) ||
        (!IsOfficial && !string.IsNullOrWhiteSpace(SourceRepoUrl));

    public bool HasLicense => !string.IsNullOrWhiteSpace(License);
}

/// <summary>
/// 组件管理列表统一描述项（包含核心必要组件、内置可选组件与用户自定义接入组件）
/// </summary>
public sealed class ManagedComponentItem
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string DisplayDescription { get; init; } = string.Empty;
    public string Category { get; init; } = "core"; // core | optional | custom
    public string KindLabel { get; init; } = string.Empty;
    public string StatusBadge { get; init; } = string.Empty;

    /// <summary>解析器角色徽章（主解析 / 备用），由设置页按当前 primary_parser 动态填充。</summary>
    public string RoleBadge { get; set; } = string.Empty;

    public bool HasRoleBadge => !string.IsNullOrWhiteSpace(RoleBadge);
    public string EntryPoint { get; init; } = string.Empty;
    public bool IsRequired { get; init; }
    public bool IsEnabled { get; set; }
    public bool IsCustom { get; init; }

    /// <summary>
    /// 必要组件锁定启用，控件表现为灰色不可取消勾选
    /// </summary>
    public bool CanToggle => !IsRequired;

    public bool HasEntryPoint => !string.IsNullOrWhiteSpace(EntryPoint);

    // === 作者与外部开源归属 ===
    public string Author { get; init; } = string.Empty;
    public string AuthorUrl { get; init; } = string.Empty;
    public string RepositoryUrl { get; init; } = string.Empty;
    public string HomepageUrl { get; init; } = string.Empty;
    public string License { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string SourceRepoName { get; init; } = string.Empty;
    public string SourceRepoUrl { get; init; } = string.Empty;
    public bool IsExternal { get; init; }

    /// <summary>完整功能说明（列表用简短描述，详情弹窗用完整说明）。</summary>
    public string FullDescription { get; init; } = string.Empty;

    public bool HasAuthor => !string.IsNullOrWhiteSpace(Author);

    public string DisplayAuthor => HasAuthor ? Author.Trim() : string.Empty;

    /// <summary>列表卡片副标题行的作者文案，未填写作者时为空不占位。</summary>
    public string AuthorLine => HasAuthor ? LocalizationService.Instance.T("作者：%s", DisplayAuthor) : string.Empty;

    public bool HasExternalLinks =>
        !string.IsNullOrWhiteSpace(RepositoryUrl) ||
        !string.IsNullOrWhiteSpace(HomepageUrl) ||
        !string.IsNullOrWhiteSpace(AuthorUrl) ||
        !string.IsNullOrWhiteSpace(SourceRepoUrl);

    public bool HasLicense => !string.IsNullOrWhiteSpace(License);

    public bool IsFromMarketplace { get; init; }
}

/// <summary>
/// 内置组件的作者与开源归属信息：详情弹窗与列表统一引用，避免多处硬编码。
/// </summary>
public static class ComponentAttribution
{
    public const string ProjectUrl = "https://github.com/baishu136/OmniDownloader";
    public const string VendorName = "OmniDownloader";

    public const string PythonAuthor = "Python Software Foundation";
    public const string PythonRepo = "https://github.com/python/cpython";
    public const string PythonHomepage = "https://www.python.org/";
    public const string PythonLicense = "PSF-2.0";

    public const string YtDlpAuthor = "yt-dlp Contributors";
    public const string YtDlpRepo = "https://github.com/yt-dlp/yt-dlp";
    public const string YtDlpLicense = "Unlicense";

    public const string FfmpegAuthor = "FFmpeg Team";
    public const string FfmpegRepo = "https://github.com/FFmpeg/FFmpeg";
    public const string FfmpegHomepage = "https://ffmpeg.org/";
    public const string FfmpegLicense = "LGPL / GPL";

    public const string EjsRepo = "https://github.com/yt-dlp/ejs";

    public const string DenoAuthor = "Deno Land Inc.";
    public const string DenoRepo = "https://github.com/denoland/deno";
    public const string DenoHomepage = "https://deno.com/";
    public const string DenoLicense = "MIT";

    public const string WebView2Author = "Microsoft";
    public const string WebView2Homepage = "https://developer.microsoft.com/microsoft-edge/webview2/";

    /// <summary>
    /// 按组件 id / 名称推断开源归属：远端仓库清单缺元数据时，详情页仍能展示作者、协议与仓库地址。
    /// 只覆盖可确认的上游项目，未知组件返回空归属（界面按“未提供”处理）。
    /// </summary>
    public static ComponentAttributionInfo Resolve(string? id, string? name)
    {
        var key = (id ?? string.Empty).Trim().ToLowerInvariant();
        var label = (name ?? string.Empty).ToLowerInvariant();
        if (key.Contains("deno") || label.Contains("deno"))
            return new(DenoAuthor, DenoRepo, DenoHomepage, DenoLicense);
        if (key.Contains("ffprobe") || label.Contains("ffprobe"))
            return new(FfmpegAuthor, FfmpegRepo, FfmpegHomepage, FfmpegLicense);
        if (key.Contains("ffmpeg") || label.Contains("ffmpeg"))
            return new(FfmpegAuthor, FfmpegRepo, FfmpegHomepage, FfmpegLicense);
        if (key.Contains("ejs") || label.Contains("ejs"))
            return new(YtDlpAuthor, EjsRepo, EjsRepo, YtDlpLicense);
        if (key.Contains("yt-dlp") || key.Contains("ytdlp") || label.Contains("yt-dlp"))
            return new(YtDlpAuthor, YtDlpRepo, YtDlpRepo, YtDlpLicense);
        if (key.Contains("webview2") || label.Contains("webview2"))
            return new(WebView2Author, WebView2Homepage, WebView2Homepage, string.Empty);
        return new(string.Empty, string.Empty, string.Empty, string.Empty);
    }
}

/// <summary>一次归属查询结果：作者/仓库/主页/协议，任意字段可能为空。</summary>
public readonly record struct ComponentAttributionInfo(string Author, string Repository, string Homepage, string License);

/// <summary>
/// 组件目录构建器：将引擎探测状态与本地持久化偏好合成为可扩展的组件清单
/// </summary>
public static class ComponentCatalog
{
    public const string CopyFileComponentId = "copy-file";

    public static bool IsOptionalComponentEnabled(LocalClientState? state, string componentId)
    {
        if (state?.DisabledOptionalComponentIds is null || string.IsNullOrWhiteSpace(componentId))
        {
            return true;
        }
        return !state.DisabledOptionalComponentIds.Any(id => string.Equals(id, componentId, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsCopyFileEnabled(LocalClientState? state) =>
        IsOptionalComponentEnabled(state, CopyFileComponentId);

    public static List<ManagedComponentItem> BuildItems(
        LocalClientState state,
        EngineDiagnostics? diagnostics,
        bool isBackendConnected,
        string serviceBaseUrl,
        Func<string, string> translate,
        Func<string, object[], string>? translateFormat = null)
    {
        var disabledSet = new HashSet<string>(state.DisabledOptionalComponentIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

        var items = new List<ManagedComponentItem>
        {
            new()
            {
                Id = "core-engine",
                DisplayName = translate("OmniDownloader 核心引擎"),
                DisplayDescription = translate("必要核心调度服务，负责任务队列、文件落盘与媒体流解析"),
                FullDescription = translate("必要核心调度服务，负责任务队列、文件落盘与媒体流解析"),
                Category = "core",
                StatusBadge = translate(isBackendConnected ? "运行中" : "待连接"),
                IsRequired = true,
                IsEnabled = true,
                IsCustom = false,
                Author = ComponentAttribution.VendorName,
                AuthorUrl = ComponentAttribution.ProjectUrl,
                RepositoryUrl = ComponentAttribution.ProjectUrl,
                License = "MIT",
                IsExternal = false
            },
            new()
            {
                Id = "python-runtime",
                DisplayName = translate("Python 运行环境"),
                DisplayDescription = translate("驱动内置核心服务及解析器生态的必要基础运行时"),
                FullDescription = translate("驱动内置核心服务及解析器生态的必要基础运行时"),
                Category = "core",
                StatusBadge = diagnostics is { Python.Length: > 0 } ? $"v{diagnostics.Python}" : translate("必要"),
                IsRequired = true,
                IsEnabled = true,
                IsCustom = false,
                Version = diagnostics is { Python.Length: > 0 } ? $"v{diagnostics.Python}" : string.Empty,
                Author = ComponentAttribution.PythonAuthor,
                RepositoryUrl = ComponentAttribution.PythonRepo,
                HomepageUrl = ComponentAttribution.PythonHomepage,
                License = ComponentAttribution.PythonLicense,
                IsExternal = true
            },
            new()
            {
                Id = "yt-dlp",
                DisplayName = translate("yt-dlp 核心解析器"),
                DisplayDescription = translate("提供主流站点视频与音频流嗅探、清晰度识别及分段下载支持"),
                FullDescription = translate("提供主流站点视频与音频流嗅探、清晰度识别及分段下载支持"),
                Category = "core",
                StatusBadge = diagnostics is { YtDlp.Length: > 0 } ? diagnostics.YtDlp : translate("必要"),
                IsRequired = true,
                IsEnabled = true,
                IsCustom = false,
                Version = diagnostics is { YtDlp.Length: > 0 } ? diagnostics.YtDlp : string.Empty,
                Author = ComponentAttribution.YtDlpAuthor,
                RepositoryUrl = ComponentAttribution.YtDlpRepo,
                License = ComponentAttribution.YtDlpLicense,
                IsExternal = true
            },
            new()
            {
                Id = "ffmpeg",
                DisplayName = translate("FFmpeg 音视频处理"),
                DisplayDescription = translate("负责高清音视频无损封装、格式转码与高保真 GIF 导出"),
                FullDescription = translate("负责高清音视频无损封装、格式转码与高保真 GIF 导出"),
                Category = "core",
                StatusBadge = diagnostics is null ? translate("必要") : translate(diagnostics.FfmpegAvailable ? "就绪" : "未就绪"),
                IsRequired = true,
                IsEnabled = true,
                IsCustom = false,
                Author = ComponentAttribution.FfmpegAuthor,
                RepositoryUrl = ComponentAttribution.FfmpegRepo,
                HomepageUrl = ComponentAttribution.FfmpegHomepage,
                License = ComponentAttribution.FfmpegLicense,
                IsExternal = true
            },
            new()
            {
                Id = "yt-dlp-ejs",
                DisplayName = translate("yt-dlp EJS 解算组件"),
                DisplayDescription = translate("可选 JavaScript 签名解算模块，提升受保护视频链接解析成功率"),
                FullDescription = translate("可选 JavaScript 签名解算模块，提升受保护视频链接解析成功率"),
                Category = "optional",
                StatusBadge = diagnostics is { Ejs.Length: > 0 } ? $"v{diagnostics.Ejs}" : translate("可选"),
                IsRequired = false,
                IsEnabled = !disabledSet.Contains("yt-dlp-ejs"),
                IsCustom = false,
                Version = diagnostics is { Ejs.Length: > 0 } ? $"v{diagnostics.Ejs}" : string.Empty,
                Author = ComponentAttribution.YtDlpAuthor,
                RepositoryUrl = ComponentAttribution.EjsRepo,
                License = ComponentAttribution.YtDlpLicense,
                IsExternal = true
            },
            new()
            {
                Id = "deno-runtime",
                DisplayName = translate("Deno JS 运行时"),
                DisplayDescription = translate("可选独立脚本执行环境，为复杂网页算法和挑战校验提供沙箱支持"),
                FullDescription = translate("可选独立脚本执行环境，为复杂网页算法和挑战校验提供沙箱支持"),
                Category = "optional",
                StatusBadge = diagnostics is null ? translate("可选") : translate(diagnostics.DenoAvailable ? "可用" : "缺失"),
                IsRequired = false,
                IsEnabled = !disabledSet.Contains("deno-runtime"),
                IsCustom = false,
                Author = ComponentAttribution.DenoAuthor,
                RepositoryUrl = ComponentAttribution.DenoRepo,
                HomepageUrl = ComponentAttribution.DenoHomepage,
                License = ComponentAttribution.DenoLicense,
                IsExternal = true
            },
            new()
            {
                Id = "webview2-bridge",
                DisplayName = translate("WebView2 内置浏览器引擎"),
                DisplayDescription = translate("可选内置 Edge WebView2 沙箱组件，用于平台账号扫码登录与动态媒体捕获"),
                FullDescription = translate("可选内置 Edge WebView2 沙箱组件，用于平台账号扫码登录与动态媒体捕获"),
                Category = "optional",
                StatusBadge = translate("可选"),
                IsRequired = false,
                IsEnabled = !disabledSet.Contains("webview2-bridge"),
                IsCustom = false,
                Author = ComponentAttribution.WebView2Author,
                HomepageUrl = ComponentAttribution.WebView2Homepage,
                IsExternal = true
            },
            new()
            {
                Id = CopyFileComponentId,
                DisplayName = translate("复制文件功能"),
                DisplayDescription = translate("可选在首页最近任务与任务页提供「复制文件 / 复制路径」、多选批量复制与卡片文件拖拽传输入口"),
                FullDescription = translate("可选在首页最近任务与任务页提供「复制文件 / 复制路径」、多选批量复制与卡片文件拖拽传输入口"),
                Category = "optional",
                StatusBadge = translate("可选"),
                IsRequired = false,
                IsEnabled = !disabledSet.Contains(CopyFileComponentId),
                IsCustom = false,
                Author = ComponentAttribution.VendorName,
                AuthorUrl = ComponentAttribution.ProjectUrl,
                RepositoryUrl = ComponentAttribution.ProjectUrl,
                License = "MIT",
                IsExternal = false
            }
        };

        foreach (var custom in state.CustomComponents ?? Enumerable.Empty<CustomComponentEntry>())
        {
            if (string.IsNullOrWhiteSpace(custom.Id) || string.IsNullOrWhiteSpace(custom.Name)) continue;
            var kindText = custom.Kind switch
            {
                "postprocessor" => translate("后处理插件"),
                "service" => translate("外部扩展服务"),
                _ => translate("外部解析器")
            };
            var desc = string.IsNullOrWhiteSpace(custom.Description)
                ? kindText
                : custom.Description;
            if (!string.IsNullOrWhiteSpace(custom.EntryPoint))
            {
                desc = $"{desc} · {custom.EntryPoint}";
            }
            items.Add(new ManagedComponentItem
            {
                Id = custom.Id,
                DisplayName = custom.Name,
                DisplayDescription = desc,
                FullDescription = string.IsNullOrWhiteSpace(custom.Description) ? kindText : custom.Description,
                Category = "custom",
                KindLabel = kindText,
                StatusBadge = kindText,
                EntryPoint = custom.EntryPoint,
                IsRequired = false,
                IsEnabled = custom.Enabled,
                IsCustom = true,
                Version = custom.Version,
                Author = custom.Author,
                AuthorUrl = custom.AuthorUrl,
                RepositoryUrl = custom.RepositoryUrl,
                HomepageUrl = custom.HomepageUrl,
                License = custom.License,
                SourceRepoName = custom.SourceRepoId == LocalStateService.OfficialComponentsRepoId &&
                    custom.SourceRepoName == LocalStateService.OfficialComponentsRepoName
                    ? LocalizationService.Instance.T("官方组件仓库") : custom.SourceRepoName,
                SourceRepoUrl = custom.SourceRepoUrl,
                IsExternal = custom.IsExternal,
                IsFromMarketplace = custom.IsFromMarketplace
            });
        }

        return items;
    }
}

/// <summary>
/// 各平台 Cookie 状态指示点分类
/// </summary>
public enum PlatformCookieDotKind
{
    Missing,
    Imported,
    Disabled,
    Warning
}

/// <summary>
/// 单平台 Cookie 状态快照（供设置页实时状态矩阵使用与单元测试）
/// </summary>
public sealed record PlatformCookieStatusSnapshot(
    string Key,
    string State,
    int CookieCount,
    bool Enabled,
    PlatformCookieDotKind DotKind,
    string StatusKey);

/// <summary>
/// 汇总并评估全部支持平台的 Cookie 会话状态
/// </summary>
public static class PlatformCookieStatusLogic
{
    public static (PlatformCookieDotKind DotKind, string StatusKey) Evaluate(SessionStatus? info)
    {
        if (info is null)
        {
            return (PlatformCookieDotKind.Missing, "未导入");
        }

        if (!info.Enabled)
        {
            return (PlatformCookieDotKind.Disabled, "已停用");
        }

        return (info.State ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "IMPORTED" => (PlatformCookieDotKind.Imported, "已导入"),
            "EXPIRED" => (PlatformCookieDotKind.Warning, "已过期"),
            "CORRUPT" => (PlatformCookieDotKind.Warning, "已损坏"),
            "NEEDS_AUTH" => (PlatformCookieDotKind.Warning, "需验证"),
            _ => (PlatformCookieDotKind.Missing, "未导入")
        };
    }

    public static IReadOnlyList<PlatformCookieStatusSnapshot> BuildSnapshots(
        IReadOnlyList<string> preferredOrder,
        IReadOnlyList<SessionStatus>? sessions)
    {
        var byPlatform = new Dictionary<string, SessionStatus>(StringComparer.OrdinalIgnoreCase);
        var orderedKeys = new List<string>(preferredOrder.Count + 4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in preferredOrder)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            if (seen.Add(key)) orderedKeys.Add(key);
        }

        if (sessions is not null)
        {
            foreach (var session in sessions)
            {
                if (session is null || string.IsNullOrWhiteSpace(session.Platform)) continue;
                byPlatform[session.Platform] = session;
                if (seen.Add(session.Platform)) orderedKeys.Add(session.Platform);
            }
        }

        var result = new List<PlatformCookieStatusSnapshot>(orderedKeys.Count);
        foreach (var key in orderedKeys)
        {
            byPlatform.TryGetValue(key, out var info);
            var (dotKind, statusKey) = Evaluate(info);
            result.Add(new PlatformCookieStatusSnapshot(
                Key: key,
                State: info?.State ?? "MISSING",
                CookieCount: info?.CookieCount ?? 0,
                Enabled: info is null || info.Enabled,
                DotKind: dotKind,
                StatusKey: statusKey));
        }

        return result;
    }
}
