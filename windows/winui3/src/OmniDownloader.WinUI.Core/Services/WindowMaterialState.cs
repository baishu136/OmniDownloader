using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

// Runtime state only. Never writes LocalClientState or a material preference.
public sealed class WindowMaterialState
{
    public enum WindowActivity { Visible, Background, Suspended, Closed }
    public string DesiredStyle { get; private set; } = string.Empty;
    public string? InitializingTarget { get; private set; }
    public EffectiveBackdropKind? ActualKind { get; private set; }
    public string? FallbackReason { get; private set; }
    public WindowActivity Activity { get; private set; } = WindowActivity.Suspended;
    public long Version { get; private set; }
    public long Request(string style)
    {
        if(Activity==WindowActivity.Closed)return Version;
        DesiredStyle=style;InitializingTarget=style;
        return ++Version;
    }
    public bool Commit(long version,EffectiveBackdropKind actual,string? fallback)
    {
        if(Activity==WindowActivity.Closed||version!=Version)return false;
        ActualKind=actual;FallbackReason=fallback;InitializingTarget=null;return true;
    }
    public void SetActivity(WindowActivity activity)
    {
        if(Activity==WindowActivity.Closed)return;
        Activity=activity;
        if(activity==WindowActivity.Closed){++Version;InitializingTarget=null;}
    }
}
