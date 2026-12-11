namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 背景材质过渡桥接层的颜色归一化：
/// 深色纯黑改用柔和暗灰，浅色近白改用柔和浅灰，避免桥接层自身形成黑闪/白闪。
/// </summary>
public static class BackdropBridgeSurface
{
    public static (byte R, byte G, byte B) Normalize(byte r, byte g, byte b)
    {
        if (r + g + b <= 6) return (18, 20, 24);

        var max = Math.Max(r, Math.Max(g, b));
        // 浅色 surface 常接近 #F5F6F8；全不透明覆盖时直接使用会产生亮白幕。
        if (max >= 232)
        {
            const double targetMax = 218;
            var scale = targetMax / max;
            return (Scale(r, scale), Scale(g, scale), Scale(b, scale));
        }

        return (r, g, b);
    }

    private static byte Scale(byte value, double scale)
        => (byte)Math.Clamp((int)Math.Round(value * scale), 0, 255);
}
