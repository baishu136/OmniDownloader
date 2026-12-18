using System.Text.RegularExpressions;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 后端（Python core / engine）动态文案翻译器。
/// 后端只产生中文文案，界面展示前统一经过此处：先精确命中 strings.json，
/// 再处理 [CODE] 前缀、冒号包装、规则/任务动态模板与计数类实时进度。
/// </summary>
public static class BackendTextLocalizer
{
    private static readonly Regex BracketCodeRegex = new(
        @"^\[([A-Za-z][A-Za-z0-9_]{1,40})\]\s*(.+)$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex ColonPrefixRegex = new(
        @"^([^:：\r\n]{1,80})[:：]\s*(.+)$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>
    /// 动态模板：后端把变量直接拼进中文句子，整句无法命中字典。
    /// 用正则取回变量后套用 strings.json 中的 %s/%d 模板；模板缺失时保持原文。
    /// </summary>
    private static readonly (Regex Pattern, string TemplateKey)[] DynamicPatterns =
    {
        // 实时进度与计数
        (new Regex(@"^第\s*(\d+)\s*/\s*(\d+)\s*张$", RegexOptions.Compiled), "第 %d/%d 张"),
        (new Regex(@"^(\d+)\s*/\s*(\d+)$", RegexOptions.Compiled), "%d/%d"),
        (new Regex(@"^剩余\s*(.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "剩余 %s"),
        (new Regex(@"^(\d+)\s*个任务停止超时，已保留记录以防后台继续写入$", RegexOptions.Compiled), "%d 个任务停止超时，已保留记录以防后台继续写入"),
        (new Regex(@"^已清理\s*(\d+)\s*项，另有\s*(\d+)\s*个任务停止超时仍保留$", RegexOptions.Compiled), "已清理 %d 项，另有 %d 个任务停止超时仍保留"),
        (new Regex(@"^已终止并清理\s*(\d+)\s*个未完成任务$", RegexOptions.Compiled), "已终止并清理 %d 个未完成任务"),
        (new Regex(@"^已清除\s*(\d+)\s*条任务记录$", RegexOptions.Compiled), "已清除 %d 条任务记录"),
        (new Regex(@"^文件正被其他程序占用，无法删除：(.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "文件正被其他程序占用，无法删除：%s"),
        (new Regex(@"^没有权限或文件受保护，无法删除：(.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "没有权限或文件受保护，无法删除：%s"),
        (new Regex(@"^删除本地文件失败（(.+)）：(.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "删除本地文件失败（%s）：%s"),

        // 主页与画师解析
        (new Regex(@"^已加载 (\d+) 张图片，正在继续…$", RegexOptions.Compiled), "已加载 %d 张图片，正在继续…"),
        (new Regex(@"^已解析部分主页（(\d+) 张图片），可继续解析$", RegexOptions.Compiled), "已解析部分主页（%d 张图片），可继续解析"),
        (new Regex(@"^已索引 (\d+) 个作品，正在解析图片页…$", RegexOptions.Compiled), "已索引 %d 个作品，正在解析图片页…"),
        (new Regex(@"^已解析 (\d+) / (\d+) 个作品$", RegexOptions.Compiled), "已解析 %d / %d 个作品"),
        (new Regex(@"^已解析 (\d+) / (\d+) 个作品，可继续解析$", RegexOptions.Compiled), "已解析 %d / %d 个作品，可继续解析"),

        // Cookie 在线验活
        (new Regex(@"^全部\s*(\d+)\s*个 Cookie 已过期$", RegexOptions.Compiled), "全部 %d 个 Cookie 已过期"),
        (new Regex(@"^未找到已知登录键（共\s*(\d+)\s*个 Cookie）$", RegexOptions.Compiled), "未找到已知登录键（共 %d 个 Cookie）"),
        (new Regex(@"^登录键\s*(.+)\s*将在\s*(\d+)\s*天内过期（(.+)）$", RegexOptions.Compiled | RegexOptions.Singleline), "登录键 %s 将在 %d 天内过期（%s）"),
        (new Regex(@"^登录键\s*(.+)\s*有效（(\d+)/(\d+)\s*个 Cookie 未过期）$", RegexOptions.Compiled | RegexOptions.Singleline), "登录键 %s 有效（%d/%d 个 Cookie 未过期）"),

        // 规则命中、去重与待确认
        (new Regex(@"^命中规则「(.+)」且策略为忽略$", RegexOptions.Compiled | RegexOptions.Singleline), "命中规则「%s」且策略为忽略"),
        (new Regex(@"^已忽略 \((.+)\)$", RegexOptions.Compiled | RegexOptions.Singleline), "已忽略 (%s)"),
        (new Regex(@"^仅解析 \((.+)\)$", RegexOptions.Compiled | RegexOptions.Singleline), "仅解析 (%s)"),
        (new Regex(@"^已去重或跳过 \((.+)\)$", RegexOptions.Compiled | RegexOptions.Singleline), "已去重或跳过 (%s)"),
        (new Regex(@"^待确认 \((.+)\)$", RegexOptions.Compiled | RegexOptions.Singleline), "待确认 (%s)"),
        (new Regex(@"^批量链接被规则「(.+)」忽略$", RegexOptions.Compiled | RegexOptions.Singleline), "批量链接被规则「%s」忽略"),
        (new Regex(@"^已按规则「(.+)」仅解析不入队$", RegexOptions.Compiled | RegexOptions.Singleline), "已按规则「%s」仅解析不入队"),
        (new Regex(@"^已按规则「(.+)」完成仅解析$", RegexOptions.Compiled | RegexOptions.Singleline), "已按规则「%s」完成仅解析"),
        (new Regex(@"^已按规则「(.+)」创建 (\d+) 个任务$", RegexOptions.Compiled | RegexOptions.Singleline), "已按规则「%s」创建 %d 个任务"),
        (new Regex(@"^规则「(.+)」策略为忽略$", RegexOptions.Compiled | RegexOptions.Singleline), "规则「%s」策略为忽略"),
        (new Regex(@"^等待用户确认下载（(\d+) 项）$", RegexOptions.Compiled), "等待用户确认下载（%d 项）"),
        (new Regex(@"^命中去重或筛选已全部跳过（(\d+) 项）$", RegexOptions.Compiled), "命中去重或筛选已全部跳过（%d 项）"),
        (new Regex(@"^命中去重或合集条件已全部跳过（(\d+) 项）$", RegexOptions.Compiled), "命中去重或合集条件已全部跳过（%d 项）"),
        (new Regex(@"^筛选命中 (\d+) 项，已按规则上限限制为前 (\d+) 项$", RegexOptions.Compiled), "筛选命中 %d 项，已按规则上限限制为前 %d 项"),
        (new Regex(@"^图文数量 \((\d+)\) 超过规则单次上限 \((\d+)\)，已截断处理$", RegexOptions.Compiled), "图文数量 (%d) 超过规则单次上限 (%d)，已截断处理"),
        (new Regex(@"^目标为图文作品，已自动采用规则图文模式 \((.+)\)$", RegexOptions.Compiled | RegexOptions.Singleline), "目标为图文作品，已自动采用规则图文模式 (%s)"),

        // 质量决策与分辨率回退
        (new Regex(@"^目标分辨率\s*(\d+)p\s*不可用，已自动选定最近清晰度\s*(.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "目标分辨率 %dp 不可用，已自动选定最近清晰度 %s"),
        (new Regex(@"^已按最高可用兜底（(.+)）$", RegexOptions.Compiled | RegexOptions.Singleline), "已按最高可用兜底（%s）"),

        // 规则导入与安全校验
        (new Regex(@"^JSON 语法错误（第 (\d+) 行第 (\d+) 列）：(.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "JSON 语法错误（第 %d 行第 %d 列）：%s"),
        (new Regex(@"^规则文件版本 v(.+) 高于当前客户端支持版本 v(.+)，已尝试兼容解析$", RegexOptions.Compiled | RegexOptions.Singleline), "规则文件版本 v%s 高于当前客户端支持版本 v%s，已尝试兼容解析"),
        (new Regex(@"^规则文件体积超过上限（最大 (.+) KB）$", RegexOptions.Compiled), "规则文件体积超过上限（最大 %s KB）"),
        (new Regex(@"^单次最多导入 (\d+) 条规则$", RegexOptions.Compiled), "单次最多导入 %d 条规则"),
        (new Regex(@"^解析前平台不匹配（当前：(.+)）$", RegexOptions.Compiled | RegexOptions.Singleline), "解析前平台不匹配（当前：%s）"),
        (new Regex(@"^拦截越权输出目录: (.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "拦截越权输出目录: %s"),
        (new Regex(@"^越权或非法的目标目录配置: (.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "越权或非法的目标目录配置: %s"),
        (new Regex(@"^目标目录禁止上级目录穿越: (.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "目标目录禁止上级目录穿越: %s"),
        (new Regex(@"^目标路径超出下载根目录沙盒限制: (.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "目标路径超出下载根目录沙盒限制: %s"),

        // 引擎更新与自检
        (new Regex(@"^Nightly Release 未提供 (.+) 的 SHA2-256SUMS 校验值$", RegexOptions.Compiled | RegexOptions.Singleline), "Nightly Release 未提供 %s 的 SHA2-256SUMS 校验值"),
        (new Regex(@"^(.+) SHA-256 校验失败$", RegexOptions.Compiled | RegexOptions.Singleline), "%s SHA-256 校验失败"),
        (new Regex(@"^不安全的 wheel 路径条目: (.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "不安全的 wheel 路径条目: %s"),
        (new Regex(@"^检测到越界写入路径: (.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "检测到越界写入路径: %s"),
        (new Regex(@"^引擎自检失败，已保留当前运行版本: (.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "引擎自检失败，已保留当前运行版本: %s"),

        // 平台会话与提取器 HTTP 错误
        (new Regex(@"^平台要求有效会话或人工验证（HTTP (\d+)）$", RegexOptions.Compiled), "平台要求有效会话或人工验证（HTTP %d）"),
        (new Regex(@"^Reddit 返回错误状态（(\d+)）$", RegexOptions.Compiled), "Reddit 返回错误状态（%d）"),
        (new Regex(@"^TikTok 未提供目标作品（状态 (.+)）$", RegexOptions.Compiled | RegexOptions.Singleline), "TikTok 未提供目标作品（状态 %s）"),
        (new Regex(@"^urlPatterns 正则语法错误: (.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "urlPatterns 正则语法错误: %s"),
        (new Regex(@"^titleRegex 正则语法错误: (.+)$", RegexOptions.Compiled | RegexOptions.Singleline), "titleRegex 正则语法错误: %s"),
        (new Regex(@"^B站(.+)接口触发风控校验（HTTP 412），请先扫码登录或更换网络后重试$", RegexOptions.Compiled | RegexOptions.Singleline), "B站%s接口触发风控校验（HTTP 412），请先扫码登录或更换网络后重试"),
        (new Regex(@"^B站(.+)接口请求过于频繁（HTTP 429），请稍后重试$", RegexOptions.Compiled | RegexOptions.Singleline), "B站%s接口请求过于频繁（HTTP 429），请稍后重试"),
        (new Regex(@"^B站(.+)接口要求有效登录会话（HTTP 401）$", RegexOptions.Compiled | RegexOptions.Singleline), "B站%s接口要求有效登录会话（HTTP 401）"),
        (new Regex(@"^B站(.+)接口拒绝访问（HTTP 403）$", RegexOptions.Compiled | RegexOptions.Singleline), "B站%s接口拒绝访问（HTTP 403）"),
        (new Regex(@"^B站(.+)接口返回非 JSON 响应（HTTP (\d+)）$", RegexOptions.Compiled | RegexOptions.Singleline), "B站%s接口返回非 JSON 响应（HTTP %d）"),
        (new Regex(@"^B站(.+)接口返回 HTTP (\d+)$", RegexOptions.Compiled | RegexOptions.Singleline), "B站%s接口返回 HTTP %d"),
        (new Regex(@"^B站(.+)接口拒绝访问（code=(.+)，(.+)），请检查目标账号、权益和接口状态$", RegexOptions.Compiled | RegexOptions.Singleline), "B站%s接口拒绝访问（code=%s，%s），请检查目标账号、权益和接口状态"),
        (new Regex(@"^(.+) 页面超过单作品解析上限$", RegexOptions.Compiled | RegexOptions.Singleline), "%s 页面超过单作品解析上限"),
        (new Regex(@"^(.+) 触发安全验证，请在浏览器完成验证后导出会话重试$", RegexOptions.Compiled | RegexOptions.Singleline), "%s 触发安全验证，请在浏览器完成验证后导出会话重试"),
        (new Regex(@"^(.+) 需要登录后查看该内容，请在「设置 → 账号」登录或导入 Cookie$", RegexOptions.Compiled | RegexOptions.Singleline), "%s 需要登录后查看该内容，请在「设置 → 账号」登录或导入 Cookie"),
    };

    /// <summary>把一条后端文案翻译为应用当前语言；无法识别时原样返回（已去除首尾空白）。</summary>
    public static string Translate(string? raw) => Translate(raw, LocalizationService.Instance);

    /// <summary>使用指定本地化服务翻译，便于测试与隔离语言状态。</summary>
    public static string Translate(string? raw, LocalizationService localization) =>
        TranslateCore(raw, localization, 0);

    private static string TranslateCore(string? raw, LocalizationService loc, int depth)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw ?? string.Empty;
        var text = raw.Trim();
        if (depth >= 4) return text;

        // 1) 整句精确命中
        if (loc.TryTranslate(text, out var exact)) return exact;

        // 2) 动态计数/模板
        foreach (var (pattern, templateKey) in DynamicPatterns)
        {
            var match = pattern.Match(text);
            if (!match.Success) continue;
            var args = new object[match.Groups.Count - 1];
            for (var i = 1; i < match.Groups.Count; i++)
            {
                args[i - 1] = match.Groups[i].Value;
            }
            var formatted = loc.T(templateKey, args);
            if (!string.Equals(formatted, templateKey, StringComparison.Ordinal)) return formatted;
        }

        // 3) [CODE] 前缀：错误码保持原样，正文递归翻译
        var codeMatch = BracketCodeRegex.Match(text);
        if (codeMatch.Success)
        {
            var body = TranslateCore(codeMatch.Groups[2].Value, loc, depth + 1);
            return $"[{codeMatch.Groups[1].Value}] {body}";
        }

        // 4) 冒号包装：仅当冒号前的短语本身是已知词条时才翻译，避免误伤 URL 与用户内容
        var colonMatch = ColonPrefixRegex.Match(text);
        if (colonMatch.Success && !text.Contains("://", StringComparison.Ordinal))
        {
            var prefix = colonMatch.Groups[1].Value.Trim();
            if (loc.TryTranslate(prefix, out var translatedPrefix))
            {
                var body = TranslateCore(colonMatch.Groups[2].Value, loc, depth + 1);
                var separator = loc.CurrentLanguage is "zh-CN" or "zh-TW" ? "：" : ": ";
                return translatedPrefix + separator + body;
            }
        }

        return text;
    }
}
