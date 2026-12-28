using System.Text.RegularExpressions;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 窗口快捷键与组合和弦状态机（纯逻辑，便于单元测试）：
/// 支持 Ctrl+Z+V 触发快速解析剪贴板，同时避免干扰文本框内正常的 Ctrl+Z 撤销与 Ctrl+V 粘贴。
/// </summary>
public sealed class ShortcutChordTracker
{
    private const long MaxHoldMs = 2500;
    private const long RollingWindowMs = 650;

    private static readonly Regex UrlRegex = new(
        @"https?://[^\s<>""'\]\)）】，。；]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BiliIdRegex = new(
        @"(?<![A-Za-z0-9])(BV[A-Za-z0-9]{10}|av\d{1,12})(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private bool _zDown;
    private long _lastZDownMs;
    private bool _firedInCurrentChord;

    public void Reset()
    {
        _zDown = false;
        _lastZDownMs = 0;
        _firedInCurrentChord = false;
    }

    public void OnKeyUp(bool isZ, bool isV)
    {
        if (isZ)
        {
            _zDown = false;
            _firedInCurrentChord = false;
        }
        if (isV)
        {
            _firedInCurrentChord = false;
        }
    }

    /// <summary>
    /// 处理 Z/V 按键事件，返回 true 表示命中 Ctrl+Z+V 快速解析和弦。
    /// </summary>
    public bool ProcessKeyDown(
        bool isZ,
        bool isV,
        bool ctrlDown,
        bool altDown,
        bool shiftDown,
        bool isRepeat,
        bool isTextInputFocused,
        long nowMs)
    {
        if (!ctrlDown || altDown)
        {
            if (isZ || isV) Reset();
            return false;
        }

        if (isZ)
        {
            if (!isRepeat)
            {
                _zDown = true;
                _lastZDownMs = nowMs;
                _firedInCurrentChord = false;
            }
            return false;
        }

        if (!isV || shiftDown) return false;

        var heldChord = _zDown && _lastZDownMs > 0 && nowMs - _lastZDownMs <= MaxHoldMs;
        var rollingChord = !isTextInputFocused && _lastZDownMs > 0 && nowMs - _lastZDownMs <= RollingWindowMs;
        if ((heldChord || rollingChord) && !_firedInCurrentChord)
        {
            _firedInCurrentChord = true;
            _lastZDownMs = 0;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 从剪贴板文本中提取首个可解析链接（HTTP(S) 链接或 B 站 BV/av 号）。
    /// </summary>
    public static string? ExtractQuickParseUrl(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;
        var trimmed = rawText.Trim();
        var urlMatch = UrlRegex.Match(trimmed);
        if (urlMatch.Success)
        {
            var url = urlMatch.Value.TrimEnd('.', ',', ';', '!', '?', ')', ']');
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                 uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                return url;
            }
        }

        var biliMatch = BiliIdRegex.Match(trimmed);
        if (biliMatch.Success)
        {
            var token = biliMatch.Groups[1].Value;
            return token.StartsWith("bv", StringComparison.OrdinalIgnoreCase)
                ? "BV" + token[2..]
                : "av" + token[2..];
        }

        return null;
    }
}
