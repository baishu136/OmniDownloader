namespace OmniDownloader.WinUI.Core.Services;

// All geometry is in DIP until the window passes its current raster scale.
// Theme changes affect gray levels, never the source-luminance size relation.
public readonly record struct HalftoneRenderProfile(byte Background, byte ShadowDot, byte HighlightDot, float MaskOpacity)
{
    public const float PitchDip = 16.5f;
    public const float MaximumDiameterDip = 11.5f;
    public const float LuminanceExponent = .75f;
    public const float AntialiasPixels = .8f;
    public static HalftoneRenderProfile ForTheme(bool dark) => dark
        ? new(0x20, 0x50, 0x29, .25f) : new(0xf5, 0xb8, 0xe5, .15f);
    public float MaskGray => Background > 127 ? 1 : Background / 255f;
}
