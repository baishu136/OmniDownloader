using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Controls.Settings;

/// <summary>单条可搜索设置项元数据，支持按当前界面语言名称、描述与中英文关键词联合匹配。</summary>
internal sealed record SettingsSearchEntry(
    string TargetName,
    string CategoryKey,
    string CategoryTitleKey,
    string TitleKey,
    string DescriptionKey,
    string Keywords,
    string? ExpanderName = null);

/// <summary>设置搜索结果展示项。</summary>
internal sealed class SettingsSearchMatch
{
    public required SettingsSearchEntry Entry { get; init; }
    public required string LocalizedTitle { get; init; }
    public required string LocalizedCategory { get; init; }
    public required string LocalizedDescription { get; init; }
}

/// <summary>全局设置项搜索目录：仅索引真实存在的设置控件，不扫描日志或 Cookie 明文。</summary>
internal static class SettingsSearchCatalog
{
    internal static readonly IReadOnlyList<SettingsSearchEntry> Entries =
    [
        // 1. 常规
        new("RowLanguage", "general", "常规", "界面语言", "支持简体中文、繁體中文、English 与 日本語", "language lang 中文 english japanese 简体 繁体 语言"),
        new("RowPerformanceMode", "general", "常规", "性能模式", "", "performance eco balanced auto 节能 均衡 内存 缓存 省电 效能 省電 パフォーマンス"),
        new("RowAutoStart", "general", "常规", "开机自动启动", "随 Windows 登录自动后台启动客户端", "startup boot autostart 开机 自启"),
        new("RowCloseBehavior", "general", "常规", "关闭主窗口行为", "控制点击右上角关闭按钮时退出或隐藏到托盘", "close tray exit minimize 托盘 退出 关闭"),
        new("RowHomeRecent", "general", "常规", "在首页显示最近下载任务", "在首页下方展示近期任务卡片以便快速预览与操作", "home recent tasks 首页 最近任务"),
        new("RowOnboarding", "general", "常规", "首次使用引导", "重新设置语言、外观、保存目录和网络代理", "onboarding guide 引导 新手"),
        new("QuickPasteToggle", "general", "常规", "Ctrl+V 快速解析", "在窗口内粘贴链接即可解析，无需选中首页输入框", "ctrl+v ctrl v 快速解析 粘贴 快捷键"),
        new("GroupKeyboardShortcuts", "general", "常规", "快捷键", "支持自定义录制、冲突检测、禁用与恢复默认", "shortcut hotkey keyboard custom rebind ctrl+v 快捷键 热键 自定义 录制 改键 绑定 快速解析 剪贴板"),

        // 2. 外观
        new("GroupTheme", "appearance", "外观", "主题模式", "支持跟随系统、浅色与深色模式，并即时平滑切换", "theme dark light system 主题 深色 浅色 跟随系统"),
        new("GroupBackdrop", "appearance", "外观", "窗口背景材质", "选择Windows原生高饱和、纯色极简、磨砂或玻璃质感；检测到录屏工具时磨砂自动切换为磨砂（玻璃）防闪烁", "backdrop material mica acrylic frosted aero glass solid 材质 磨砂 磨砂玻璃 玻璃 纯色 录屏 防闪烁 Windows原生高饱和 高饱和 原生"),
        new("RowUnifiedBackdrop", "appearance", "外观", "背景融合", "让工作区面板与侧栏、标题栏共享连贯半透明材质融合", "fusion unified backdrop seam 背景融合 分隔线"),
        new("RowPureBlackDark", "appearance", "外观", "纯黑背景 (AMOLED)", "在深色模式下使用纯黑 OLED 底面背景", "pure black amoled dark 纯黑 深黑"),
        new("AccentColorExpander", "appearance", "外观", "主题强调色", "选用预设或自定义主题高亮色，支持恢复跟随系统", "accent color picker swatch 强调色 主题色 取色", "AccentColorExpander"),

        // 3. 下载与输出
        new("RowDefaultDownloadDir", "downloads", "下载与输出", "默认保存目录", "设置视频、图片及音频默认输出根目录", "download dir folder path 保存 目录 路径"),
        new("RowFollowDefaultDir", "downloads", "下载与输出", "各媒体分类独立目录", "开启后可分别为视频、图片与音频配置单独保存目录", "video image audio directory folder 分类 独立 目录"),
        new("RowMaxConcurrent", "downloads", "下载与输出", "最大并发下载任务数", "限制同时进行的下载队列数量（1–10）", "concurrent max tasks queue 并发 队列 同时下载"),

        new("GroupRulesMaster", "rules", "下载规则", "后台下载", "复制视频链接后自动下载", "clipboard tray notice notification 剪贴板 托盘 通知 提示 后台监听下载规则 自动下载"),
        new("GroupRulesJson", "rules", "下载规则", "JSON 规则", "导入、编辑与粘贴 JSON", "import edit paste json rule 导入 编辑 粘贴 json 规则"),

        new("GroupNamingDefault", "naming", "命名规则", "默认命名", "字段顺序与分隔符", "naming filename default order author title url 命名 默认命名 文件名 优先级 UP主 链接"),
        new("GroupNamingRules", "naming", "命名规则", "命名规则", "JSON 规则", "naming rule json counter seq collection 命名规则 递增 计数器 合集"),

        // 3.5 视频转 GIF
        new("GroupGifConvert", "gif", "视频转 GIF", "本地视频转 GIF", "批量将本地视频转换为 GIF 动图，支持文件选择、拖放与粘贴文件", "gif video convert batch paste drop local 视频转gif 动图 转换 批量 粘贴 拖放", "GroupGifConvert"),

        // 4. 网络与代理
        new("RowProxyUrl", "network", "网络与代理", "代理服务器地址", "配置 HTTP / HTTPS / SOCKS5 代理端口以连接海外平台", "proxy http socks5 代理 科学上网 端口"),
        new("RelaySitesGroup", "network", "网络与代理", "第三方解析中转站点", "添加或管理备用第三方网页解析中转站点", "relay fallback site 中转站 解析站 备用"),

        // 5. 平台与登录
        new("GroupCookieStatus", "accounts", "平台与登录", "Cookie 状态", "查看各平台 Cookie 状态，支持清除、禁用与导入本地 Cookie 文件", "cookie status 状态 平台 youtube bilibili cookie 清除 禁用 导入", "GroupCookieStatus"),
        new("SessionRepositoryExpander", "accounts", "平台与登录", "多平台 Cookie 会话隔离", "通过内置 Edge 登录或导入 cookies.txt 管理指定平台会话", "session platform edge cookie browser cookies.txt 会话 隔离 登录", "SessionRepositoryExpander"),
        new("GroupCustomCookies", "accounts", "平台与登录", "自定义cookies", "为任意站点通过内置网页登录一键抓取、导入文件或粘贴 Cookie", "custom cookie seal webview capture paste dpapi 自定义 抓取 粘贴 cookies", "GroupCustomCookies"),
        new("BilibiliLoginExpander", "accounts", "平台与登录", "哔哩哔哩账号登录与高画质", "支持扫码、内置网页登录或输入 SESSDATA 解锁 4K 与大会员画质", "bilibili sessdata qr login 4k 哔哩哔哩 B站 大会员 扫码", "BilibiliLoginExpander"),

        // 6. 组件与更新
        new("RowEngineStatus", "engine", "组件与更新", "核心引擎状态", "查看本地下载核心连接状态并在异常时手动重连", "engine core reconnect 引擎 重连 核心"),
        new("RowPrimaryParser", "engine", "组件与更新", "主要解析器偏好", "在智能混合、原生直连与 yt-dlp 引擎之间选择默认策略", "parser smart native ytdlp 解析器"),
        new("RowGpuToggle", "engine", "组件与更新", "GPU 硬件加速与偏好厂商", "启用 NVENC / AMF / QuickSync 视频转码并指定优先硬件后端", "gpu nvenc nvidia amd intel qsv hardware 显卡 硬件 加速", null),
        new("RowAutoCheckUpdates", "engine", "组件与更新", "应用与引擎自动更新", "配置启动时自动检查版本更新及 yt-dlp 更新通道", "update auto channel ytdlp stable nightly 更新 通道"),
        new("PanelPlugins", "plugins", "插件", "统一核心服务与插件", "管理跨端 JSON 声明式、JS 脚本、yt-dlp 与 Python 插件及可编辑核心规范", "plugin core spec json js ytdlp python 插件 核心 规范 编辑 扩展"),
        new("GroupManagedComponents", "engine", "组件与更新", "扩展组件管理", "管理 FFmpeg、yt-dlp 等内置与自定义扩展组件及商店安装", "component ffmpeg ytdlp aria2 deno 插件 组件 商店"),

        // 7. 关于
        new("RowAppVersion", "about", "关于", "版本与运行信息", "查看当前客户端版本号与本地安全凭据说明", "about version 版本 关于"),
        new("RowPlatformCatalog", "about", "关于", "支持的平台与解析器目录", "浏览 yt-dlp 与原生支持的上千个媒体站点目录", "catalog sites platforms 支持平台 目录 1600"),
        new("RowAboutGitHub", "about", "关于", "GitHub", "项目开源仓库", "github repo source code 开源 仓库"),
        new("RowAboutAfdian", "about", "关于", "爱发电", "赞助支持", "afdian sponsor donate 爱发电 赞助"),
        new("RowAboutUserAgreement", "about", "关于", "用户协议与免责声明", "查看当前生效的用户协议与免责声明", "terms agreement license disclaimer 用户协议 免责声明 条款")
    ];

    internal static List<SettingsSearchMatch> Search(string? query, LocalizationService loc)
    {
        var q = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(q)) return [];

        var scored = new List<(int Score, SettingsSearchMatch Match)>();
        foreach (var entry in Entries)
        {
            var title = loc.T(entry.TitleKey);
            var section = loc.T(entry.CategoryTitleKey);
            var category = entry.CategoryKey switch
            {
                "appearance" => loc.T("常规"),
                "gif" => loc.T("下载与输出"),
                "naming" => loc.T("下载规则"),
                "network" or "accounts" => loc.T("网络与账号"),
                "about" => loc.T("组件与更新"),
                _ => section
            };
            var desc = loc.T(entry.DescriptionKey);

            var score = 0;
            if (title.Equals(q, StringComparison.OrdinalIgnoreCase)) score = 100;
            else if (title.StartsWith(q, StringComparison.OrdinalIgnoreCase)) score = 80;
            else if (title.Contains(q, StringComparison.OrdinalIgnoreCase)) score = 60;
            else if (entry.TitleKey.Contains(q, StringComparison.OrdinalIgnoreCase)) score = 55;
            else if (desc.Contains(q, StringComparison.OrdinalIgnoreCase)) score = 35;
            else if (category.Contains(q, StringComparison.OrdinalIgnoreCase) || section.Contains(q, StringComparison.OrdinalIgnoreCase)) score = 25;
            else if (entry.Keywords.Contains(q, StringComparison.OrdinalIgnoreCase)) score = 20;

            if (score > 0)
            {
                scored.Add((score, new SettingsSearchMatch
                {
                    Entry = entry,
                    LocalizedTitle = title,
                    LocalizedCategory = category,
                    LocalizedDescription = desc
                }));
            }
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Match.LocalizedTitle, StringComparer.CurrentCultureIgnoreCase)
            .Select(x => x.Match)
            .ToList();
    }
}
