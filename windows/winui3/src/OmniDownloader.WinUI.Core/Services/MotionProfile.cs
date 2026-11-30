namespace OmniDownloader.WinUI.Core.Services;

/// <summary>Semantic motion budgets in milliseconds; independent of display refresh rate.</summary>
public static class MotionProfile
{
    public const int Feedback = 100;
    public const int State = 120;
    public const int Transient = 160;
    public const int Panel = 210;
    public const int Page = 220;
    public const int Layout = 260;
    public const int Backdrop = 320;
    public const int Startup = 370;
    public const int StartupTitle = 240;
    public const int StartupNavigation = 300;
    public const float EntryDistance = 6;
    public static int Bounded(int milliseconds) => Math.Clamp(milliseconds, 80, 420);
}
