namespace OmniDownloader.WinUI.Core.Services;

public static class ShortcutActionIds
{
    public const string QuickParse = "quick_parse";
    public const string FocusUrl = "focus_url";
    public const string NavHome = "nav_home";
    public const string NavBatch = "nav_batch";
    public const string NavTasks = "nav_tasks";
    public const string NavPlugins = "nav_plugins";
    public const string NavSettings = "nav_settings";
    public const string ToggleMini = "toggle_mini";
    public const string Refresh = "refresh";
}

public sealed record ShortcutBindingSpec(string ActionId, string LabelKey, string DefaultBinding);

public readonly record struct ParsedShortcut(bool Ctrl, bool Alt, bool Shift, string KeyName, bool IsCtrlZVChord = false);

/// <summary>
/// 自定义快捷键纯逻辑中心：负责规范化、格式化、冲突检测、保留键保护与动作匹配。
/// overrides 中存在某动作键且值为空字符串表示用户显式禁用该快捷键。
/// </summary>
public static class ShortcutBindingsService
{
    public const string CtrlZVChordToken = "Ctrl+Z+V";

    public static readonly IReadOnlyList<ShortcutBindingSpec> AllActions =
    [
        new(ShortcutActionIds.QuickParse, "快速解析剪贴板链接（优先匹配快速解析规则）", CtrlZVChordToken),
        new(ShortcutActionIds.FocusUrl, "聚焦首页链接输入框并全选", "Ctrl+L"),
        new(ShortcutActionIds.NavHome, "切换到首页", "Ctrl+1"),
        new(ShortcutActionIds.NavBatch, "切换到批量下载", "Ctrl+2"),
        new(ShortcutActionIds.NavTasks, "切换到下载任务", "Ctrl+3"),
        new(ShortcutActionIds.NavPlugins, "切换到插件", "Ctrl+4"),
        new(ShortcutActionIds.NavSettings, "打开设置", "Ctrl+Comma"),
        new(ShortcutActionIds.ToggleMini, "进入 / 退出小窗模式", "Ctrl+Shift+M"),
        new(ShortcutActionIds.Refresh, "刷新当前页面数据", "Ctrl+R")
    ];

    private static readonly Dictionary<string, ShortcutBindingSpec> SpecById =
        AllActions.ToDictionary(a => a.ActionId, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> FunctionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12"
    };

    private static readonly Dictionary<string, string> KeyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        [","] = "Comma",
        ["comma"] = "Comma",
        ["."] = "Period",
        ["period"] = "Period",
        ["/"] = "Slash",
        ["slash"] = "Slash",
        [";"] = "Semicolon",
        ["semicolon"] = "Semicolon",
        ["'"] = "Quote",
        ["quote"] = "Quote",
        ["["] = "BracketLeft",
        ["bracketleft"] = "BracketLeft",
        ["]"] = "BracketRight",
        ["bracketright"] = "BracketRight",
        ["\\"] = "Backslash",
        ["backslash"] = "Backslash",
        ["-"] = "Minus",
        ["minus"] = "Minus",
        ["="] = "Equal",
        ["equal"] = "Equal",
        ["`"] = "Backquote",
        ["backquote"] = "Backquote",
        ["space"] = "Space",
        ["insert"] = "Insert",
        ["delete"] = "Delete",
        ["home"] = "Home",
        ["end"] = "End",
        ["pageup"] = "PageUp",
        ["pagedown"] = "PageDown",
        ["up"] = "Up",
        ["down"] = "Down",
        ["left"] = "Left",
        ["right"] = "Right"
    };

    private static readonly Dictionary<string, string> DisplayKeyLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Comma"] = ",",
        ["Period"] = ".",
        ["Slash"] = "/",
        ["Semicolon"] = ";",
        ["Quote"] = "'",
        ["BracketLeft"] = "[",
        ["BracketRight"] = "]",
        ["Backslash"] = "\\",
        ["Minus"] = "-",
        ["Equal"] = "=",
        ["Backquote"] = "`"
    };

    public static ShortcutBindingSpec? GetSpec(string actionId) =>
        SpecById.TryGetValue(actionId, out var spec) ? spec : null;

    public static string? NormalizeKeyName(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey)) return null;
        var k = rawKey.Trim();
        if (k.Length == 1)
        {
            var ch = k[0];
            if (char.IsAsciiLetter(ch)) return char.ToUpperInvariant(ch).ToString();
            if (char.IsAsciiDigit(ch)) return ch.ToString();
        }
        if (FunctionKeys.Contains(k)) return "F" + k[1..];
        if (KeyAliases.TryGetValue(k, out var alias)) return alias;
        return null;
    }

    public static bool TryParse(string? raw, out ParsedShortcut parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var compact = raw.Replace(" ", string.Empty).Trim();
        if (string.Equals(compact, CtrlZVChordToken, StringComparison.OrdinalIgnoreCase))
        {
            parsed = new ParsedShortcut(Ctrl: true, Alt: false, Shift: false, KeyName: "V", IsCtrlZVChord: true);
            return true;
        }

        // 支持 Ctrl+, 等尾随逗号语法
        var parts = compact.EndsWith("+,", StringComparison.Ordinal)
            ? compact[..^2].Split('+', StringSplitOptions.RemoveEmptyEntries).Append(",").ToArray()
            : compact.Split('+', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;

        bool ctrl = false, alt = false, shift = false;
        string? mainKey = null;
        foreach (var rawPart in parts)
        {
            var p = rawPart.Trim();
            if (p.Equals("ctrl", StringComparison.OrdinalIgnoreCase) || p.Equals("control", StringComparison.OrdinalIgnoreCase))
            {
                ctrl = true;
            }
            else if (p.Equals("alt", StringComparison.OrdinalIgnoreCase) || p.Equals("menu", StringComparison.OrdinalIgnoreCase))
            {
                alt = true;
            }
            else if (p.Equals("shift", StringComparison.OrdinalIgnoreCase))
            {
                shift = true;
            }
            else
            {
                if (mainKey is not null) return false;
                mainKey = NormalizeKeyName(p);
                if (mainKey is null) return false;
            }
        }

        if (mainKey is null) return false;
        parsed = new ParsedShortcut(ctrl, alt, shift, mainKey);
        return true;
    }

    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        if (raw.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) return string.Empty;
        if (!TryParse(raw, out var p)) return string.Empty;
        return FormatNormalized(p);
    }

    public static string FormatNormalized(bool ctrl, bool alt, bool shift, string? rawKeyName)
    {
        var key = NormalizeKeyName(rawKeyName);
        if (key is null) return string.Empty;
        return FormatNormalized(new ParsedShortcut(ctrl, alt, shift, key));
    }

    public static string FormatNormalized(ParsedShortcut p)
    {
        if (p.IsCtrlZVChord) return CtrlZVChordToken;
        var tokens = new List<string>(4);
        if (p.Ctrl) tokens.Add("Ctrl");
        if (p.Alt) tokens.Add("Alt");
        if (p.Shift) tokens.Add("Shift");
        tokens.Add(p.KeyName);
        return string.Join('+', tokens);
    }

    public static string FormatDisplay(string? raw)
    {
        if (!TryParse(raw, out var p)) return string.Empty;
        if (p.IsCtrlZVChord) return "Ctrl + Z + V";
        var tokens = new List<string>(4);
        if (p.Ctrl) tokens.Add("Ctrl");
        if (p.Alt) tokens.Add("Alt");
        if (p.Shift) tokens.Add("Shift");
        tokens.Add(DisplayKeyLabels.TryGetValue(p.KeyName, out var label) ? label : p.KeyName);
        return string.Join(" + ", tokens);
    }

    /// <summary>
    /// 拦截会破坏文本编辑或窗口系统的按键组合（无修饰符的非功能键、Ctrl+C/V/X/A/Z/Y、Alt+F4 等）。
    /// </summary>
    public static bool IsReservedSystemOrTextShortcut(ParsedShortcut p)
    {
        if (p.IsCtrlZVChord) return false;
        if (string.IsNullOrEmpty(p.KeyName)) return true;

        var isFunc = FunctionKeys.Contains(p.KeyName);
        if (!p.Ctrl && !p.Alt && !p.Shift && !isFunc) return true;
        if (!p.Ctrl && !p.Alt && p.Shift && !isFunc) return true;

        if (p.Alt && !p.Ctrl && !p.Shift && p.KeyName == "F4") return true;
        if (p.Ctrl && !p.Alt && !p.Shift && p.KeyName is "C" or "V" or "X" or "A" or "Z" or "Y") return true;

        return false;
    }

    public static string ResolveEffectiveBinding(IDictionary<string, string>? overrides, string actionId)
    {
        if (overrides is not null && overrides.TryGetValue(actionId, out var raw))
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
                return string.Empty;
            var norm = Normalize(raw);
            if (!string.IsNullOrEmpty(norm)) return norm;
        }
        return GetSpec(actionId)?.DefaultBinding ?? string.Empty;
    }

    public static bool IsModified(IDictionary<string, string>? overrides, string actionId)
    {
        var spec = GetSpec(actionId);
        if (spec is null) return false;
        return !string.Equals(ResolveEffectiveBinding(overrides, actionId), spec.DefaultBinding, StringComparison.OrdinalIgnoreCase);
    }

    public static string? FindConflictActionId(
        IDictionary<string, string>? overrides,
        string targetActionId,
        string? candidateNormalized)
    {
        var norm = Normalize(candidateNormalized);
        if (string.IsNullOrEmpty(norm)) return null;

        foreach (var spec in AllActions)
        {
            if (string.Equals(spec.ActionId, targetActionId, StringComparison.OrdinalIgnoreCase)) continue;
            var effective = ResolveEffectiveBinding(overrides, spec.ActionId);
            if (!string.IsNullOrEmpty(effective) && string.Equals(effective, norm, StringComparison.OrdinalIgnoreCase))
            {
                return spec.ActionId;
            }
        }
        return null;
    }

    public static string? MatchAction(
        IDictionary<string, string>? overrides,
        bool ctrl,
        bool alt,
        bool shift,
        string? rawKeyName)
    {
        var key = NormalizeKeyName(rawKeyName);
        if (key is null) return null;
        var candidate = FormatNormalized(ctrl, alt, shift, key);

        foreach (var spec in AllActions)
        {
            var effective = ResolveEffectiveBinding(overrides, spec.ActionId);
            if (string.IsNullOrEmpty(effective) || string.Equals(effective, CtrlZVChordToken, StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(effective, candidate, StringComparison.OrdinalIgnoreCase))
                return spec.ActionId;
        }

        // 未被其他动作占用时，保留默认常用别名（Ctrl+K -> 聚焦输入，F5 -> 刷新页面）
        if (ctrl && !alt && !shift && key == "K"
            && string.Equals(ResolveEffectiveBinding(overrides, ShortcutActionIds.FocusUrl), "Ctrl+L", StringComparison.OrdinalIgnoreCase)
            && FindConflictActionId(overrides, string.Empty, "Ctrl+K") is null)
        {
            return ShortcutActionIds.FocusUrl;
        }
        if (!ctrl && !alt && !shift && key == "F5"
            && string.Equals(ResolveEffectiveBinding(overrides, ShortcutActionIds.Refresh), "Ctrl+R", StringComparison.OrdinalIgnoreCase)
            && FindConflictActionId(overrides, string.Empty, "F5") is null)
        {
            return ShortcutActionIds.Refresh;
        }

        return null;
    }

    public static Dictionary<string, string> SanitizeOverrides(IDictionary<string, string>? raw)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (raw is null || raw.Count == 0) return result;
        foreach (var (actionId, binding) in raw)
        {
            if (GetSpec(actionId) is not { } spec) continue;
            if (string.IsNullOrWhiteSpace(binding) || binding.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                result[spec.ActionId] = string.Empty;
                continue;
            }
            var norm = Normalize(binding);
            if (string.IsNullOrEmpty(norm)) continue;
            if (!TryParse(norm, out var parsed) || IsReservedSystemOrTextShortcut(parsed)) continue;
            if (!string.Equals(norm, spec.DefaultBinding, StringComparison.OrdinalIgnoreCase))
            {
                result[spec.ActionId] = norm;
            }
        }
        return result;
    }
}
