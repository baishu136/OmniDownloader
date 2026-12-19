using System;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 音频/媒体封面像素分析结果：用于识别不规则透明形状封面以及平均亮度。
/// </summary>
public readonly record struct CoverVisualMetrics(bool HasIrregularAlpha, double MeanLuminance);

/// <summary>
/// 音频封面不规则透明轮廓与亮度纯逻辑分析器。
/// </summary>
public static class MediaCoverAnalysis
{
    /// <summary>
    /// 分析 RGBA 或 BGRA 像素缓冲区，判断封面是否带有真实不规则透明区域（例如圆形黑胶、抠图轮廓、异形贴纸），
    /// 并计算有效不透明像素的平均感知亮度（0.0 ~ 1.0）以自适应调节模糊背景暗幕对比度。
    /// </summary>
    public static CoverVisualMetrics AnalyzePixels(ReadOnlySpan<byte> pixels, int width, int height, bool isBgra = false)
    {
        if (width <= 0 || height <= 0)
        {
            return new CoverVisualMetrics(false, 0.25);
        }

        var totalPixels = width * height;
        var expectedBytes = totalPixels * 4;
        if (pixels.Length < expectedBytes)
        {
            return new CoverVisualMetrics(false, 0.25);
        }

        long transparentCount = 0;
        long edgeTransparentCount = 0;
        long opaqueCount = 0;
        double luminanceSum = 0.0;

        for (var y = 0; y < height; y++)
        {
            var isEdgeY = y <= 1 || y >= height - 2;
            var rowOffset = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var idx = rowOffset + x * 4;
                var a = pixels[idx + 3];
                if (a <= 240)
                {
                    transparentCount++;
                    if (isEdgeY || x <= 1 || x >= width - 2)
                    {
                        edgeTransparentCount++;
                    }
                }
                if (a >= 24)
                {
                    opaqueCount++;
                    var r = isBgra ? pixels[idx + 2] : pixels[idx];
                    var g = pixels[idx + 1];
                    var b = isBgra ? pixels[idx] : pixels[idx + 2];
                    luminanceSum += (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
                }
            }
        }

        var hasMeaningfulContent = opaqueCount >= Math.Max(4, totalPixels * 0.02);
        var hasIrregularAlpha = hasMeaningfulContent &&
            (transparentCount >= Math.Max(4, totalPixels * 0.015) ||
             edgeTransparentCount >= Math.Max(8, (width + height) * 0.20));

        var meanLuminance = opaqueCount > 0 ? Math.Clamp(luminanceSum / opaqueCount, 0.0, 1.0) : 0.25;
        return new CoverVisualMetrics(hasIrregularAlpha, meanLuminance);
    }
}
