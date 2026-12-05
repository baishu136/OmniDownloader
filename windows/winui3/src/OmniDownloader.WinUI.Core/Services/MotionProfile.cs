namespace OmniDownloader.WinUI.Core.Services;

/// <summary>Semantic motion budgets in milliseconds; independent of display refresh rate.</summary>
public static class MotionProfile
{
    public const int Feedback = 100;
    public const int State = 120;
    public const int Micro = 140;
    public const int DropdownClose = 120;
    public const int DropdownOpen = 180;
    public const int TooltipIn = 120;
    public const int TooltipOut = 100;
    public const int Transient = 160;
    public const int Panel = 210;
    public const int Page = 220;
    public const int Layout = 260;
    public const int Backdrop = 320;
    // Native handover is covered first. Every material-dependent surface then
    // shares the same reveal budget rather than extending past that handover.
    public const int BackdropCover = 80;
    public const int BackdropSurface = Backdrop - BackdropCover;
    public const int SplashEntry = 160;
    public const int SplashTravel = 300;
    public const int Startup = 240;
    public const float EntryDistance = 6;
    public static int Bounded(int milliseconds) => Math.Clamp(milliseconds, 80, 420);
}
