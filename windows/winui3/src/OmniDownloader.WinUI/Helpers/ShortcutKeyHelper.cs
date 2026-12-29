using Windows.System;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>WinRT VirtualKey 与规范化快捷键名之间的轻量映射，及全局录制状态开关。</summary>
internal static class ShortcutKeyHelper
{
    internal static bool IsRecordingShortcut { get; set; }

    internal static bool IsModifierKey(VirtualKey key) => key is
        VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl
        or VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu
        or VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift
        or VirtualKey.LeftWindows or VirtualKey.RightWindows;

    internal static string? ToKeyName(VirtualKey key)
    {
        if (key is >= VirtualKey.A and <= VirtualKey.Z) return ((char)('A' + (key - VirtualKey.A))).ToString();
        if (key is >= VirtualKey.Number0 and <= VirtualKey.Number9) return ((char)('0' + (key - VirtualKey.Number0))).ToString();
        if (key is >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9) return ((char)('0' + (key - VirtualKey.NumberPad0))).ToString();
        if (key is >= VirtualKey.F1 and <= VirtualKey.F12) return "F" + (1 + (key - VirtualKey.F1));

        return (int)key switch
        {
            188 => "Comma",
            190 => "Period",
            191 => "Slash",
            186 => "Semicolon",
            222 => "Quote",
            219 => "BracketLeft",
            221 => "BracketRight",
            220 => "Backslash",
            189 => "Minus",
            187 => "Equal",
            192 => "Backquote",
            (int)VirtualKey.Space => "Space",
            (int)VirtualKey.Insert => "Insert",
            (int)VirtualKey.Delete => "Delete",
            (int)VirtualKey.Home => "Home",
            (int)VirtualKey.End => "End",
            (int)VirtualKey.PageUp => "PageUp",
            (int)VirtualKey.PageDown => "PageDown",
            (int)VirtualKey.Up => "Up",
            (int)VirtualKey.Down => "Down",
            (int)VirtualKey.Left => "Left",
            (int)VirtualKey.Right => "Right",
            _ => null
        };
    }
}
