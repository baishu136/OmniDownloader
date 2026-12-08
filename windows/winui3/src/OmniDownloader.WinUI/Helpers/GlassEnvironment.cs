using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Windows.UI.ViewManagement;

namespace OmniDownloader.WinUI.Helpers;

internal static class GlassEnvironment
{
    private static UISettings? _ui;
    private static AccessibilitySettings? _accessibility;
    private static DispatcherQueue? _dispatcher;
    internal static event Action? Changed;
    private static bool _initialized;
    private static bool _highContrast;
#if PERFORMANCE_PROBE
    private static string? _diagnosticReason;
    internal static void SetDiagnosticFallback(string? reason) { _diagnosticReason = reason; Changed?.Invoke(); }
#endif
    [DllImport("dwmapi.dll")] private static extern int DwmIsCompositionEnabled([MarshalAs(UnmanagedType.Bool)] out bool enabled);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int metric);

    internal static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _ui = new UISettings(); _accessibility = new AccessibilitySettings();
        _highContrast = _accessibility.HighContrast;
        try { TransparentGlassBackdrop.EnsureDispatcher(); }
        catch (Exception error) { Failed(error); }
        // WM_SETTINGCHANGE on the existing HWND subclass is the fallback for
        // systems which cannot subscribe to a WinRT preference notification.
        try { _ui.AdvancedEffectsEnabledChanged += (_, _) => Notify(); } catch (COMException) { }
        try { _accessibility.HighContrastChanged += (_, _) => Notify(); } catch (COMException) { }
    }
    internal static bool HighContrast { get { Initialize(); return _highContrast; } }
    internal static bool TransparencyEnabled { get { Initialize(); return !_highContrast && (_ui?.AdvancedEffectsEnabled ?? true); } }
    internal static Windows.UI.Color Background { get { Initialize(); return _ui!.GetColorValue(UIColorType.Background); } }
    internal static Windows.UI.Color Foreground { get { Initialize(); return _ui!.GetColorValue(UIColorType.Foreground); } }

    internal static string? FallbackReason
    {
        get
        {
            Initialize();
#if PERFORMANCE_PROBE
            if (_diagnosticReason is not null) return _diagnosticReason;
#endif
            if (_highContrast) return "high_contrast";
            if (!_ui!.AdvancedEffectsEnabled) return "transparency_disabled";
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) return "system_unsupported";
            if (GetSystemMetrics(0x1000) != 0) return "remote_session";
            return DwmIsCompositionEnabled(out var enabled) == 0 && enabled ? null : "composition_unavailable";
        }
    }
    internal static void Failed(Exception error)
    {
        // Resource/initialization failures belong to the requesting window.
        // They are not permanent system capability or transparency policies.
        // A later explicit selection must be allowed to create fresh resources.
        Services.AppServices.WriteCrashLog("TransparentGlass.Attach", error);
        _dispatcher?.TryEnqueue(() => Changed?.Invoke());
    }
    private static void Notify() => _dispatcher?.TryEnqueue(() => { _highContrast = _accessibility!.HighContrast; Changed?.Invoke(); });
    internal static void NotifySystemChanged() => Notify();
}
