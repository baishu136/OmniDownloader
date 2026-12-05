namespace OmniDownloader.WinUI.Core.Services;

/// <summary>多行输入框自适应高度计算逻辑：默认保持最小显示行数，超出后随可视折行自动扩展至上限行数。</summary>
public static class InputAutoGrowLogic
{
    /// <summary>标准化用于排版的文本，保留显式末尾换行带来的空行占位。</summary>
    public static string NormalizeForMeasurement(string? rawText)
    {
        if (string.IsNullOrEmpty(rawText)) return string.Empty;
        var normalized = rawText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return normalized.EndsWith('\n') ? normalized + " " : normalized;
    }

    /// <summary>
    /// 按真实排版单行/双行高度与上下内边距，计算并钳制文本框总高度及最小/最大高度边界。
    /// </summary>
    public static (double TargetHeight, double MinHeight, double MaxHeight, int EstimatedVisualLines) ComputeHeights(
        double singleLineHeight,
        double twoLineHeight,
        double measuredContentHeight,
        double verticalChromeHeight,
        int minLines,
        int maxLines)
    {
        var safeSingle = Math.Max(12.0, singleLineHeight);
        // 首行通常含上/下基线像素舍入余量，续行真实步长可能略小于 safeSingle；保留 0.85*safeSingle 下限避免高 DPI 下 10 行封顶累加偏差。
        var lineStep = Math.Max(safeSingle * 0.85, twoLineHeight - safeSingle);
        var clampedMinLines = Math.Max(1, minLines);
        var clampedMaxLines = Math.Max(clampedMinLines, maxLines);

        var minContent = safeSingle + (clampedMinLines - 1) * lineStep;
        var maxContent = safeSingle + (clampedMaxLines - 1) * lineStep;
        var effectiveContent = Math.Clamp(Math.Max(measuredContentHeight, minContent), minContent, maxContent);

        var safeChrome = Math.Max(0.0, verticalChromeHeight);
        var minH = Math.Ceiling(minContent + safeChrome);
        var maxH = Math.Ceiling(maxContent + safeChrome);
        var targetH = Math.Clamp(Math.Ceiling(effectiveContent + safeChrome), minH, maxH);

        var estimatedLines = measuredContentHeight <= safeSingle + 0.5
            ? 1
            : (int)Math.Ceiling((measuredContentHeight - safeSingle) / lineStep + 1.0 - 1e-4);

        return (targetH, minH, maxH, Math.Max(1, estimatedLines));
    }
}
