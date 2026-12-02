#if PERFORMANCE_PROBE
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Controls;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.Graphics;

namespace OmniDownloader.WinUI.Diagnostics;

internal static partial class BackdropProbe
{
    [DllImport("user32.dll", EntryPoint="GetWindowLongPtrW")] private static extern IntPtr WindowStyle(IntPtr hwnd, int index);
    private static T MiniField<T>(MiniWindow window, string field) => (T)typeof(MiniWindow).GetField(field, Instance)!.GetValue(window)!;
    private static ToggleButton Toggle(MiniWindow window) => (ToggleButton)typeof(MiniModePanel).GetField("ParametersToggle", Instance)!.GetValue(MiniField<MiniModePanel>(window,"Panel"))!;
    private static bool Pinned(Window window) => (WindowStyle(WinRT.Interop.WindowNative.GetWindowHandle(window),-20).ToInt64() & 8) != 0;
    private static object Bounds(Window window) => new { x=window.AppWindow.Position.X, y=window.AppWindow.Position.Y, width=window.AppWindow.Size.Width, height=window.AppWindow.Size.Height };
    private static string BoundsKey(Window window) => JsonSerializer.Serialize(Bounds(window));

    private static async Task MiniContrast(MiniWindow window,string name)
    {
        if(Environment.GetEnvironmentVariable("OMNI_WINDOW_CONTRAST")!="1")return;
        var root=(FrameworkElement)window.Content;var scale=root.XamlRoot.RasterizationScale;
        var mainScale=((FrameworkElement)_window.Content).XamlRoot.RasterizationScale;
        var dx=window.AppWindow.Position.X-_window.AppWindow.Position.X;var dy=window.AppWindow.Position.Y-_window.AppWindow.Position.Y;
        var texts=Texts(root).Where(t=>t.ActualWidth>1&&t.ActualHeight>1&&!string.IsNullOrWhiteSpace(t.Text)&&t.Foreground is SolidColorBrush).ToArray();
        var regions=texts.Select(t=>{var p=t.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());return new {text=t.Text,x=(dx+p.X*scale)/mainScale,y=(dy+p.Y*scale)/mainScale,width=t.ActualWidth*scale/mainScale,height=t.ActualHeight*scale/mainScale,fontSize=t.FontSize,enabled=IsEnabled(t),color=ColorText((t.TextHighlighters.LastOrDefault()?.Foreground as SolidColorBrush??(SolidColorBrush)t.Foreground).Color)};}).ToArray();
        Materials.Add(new {contrastCase=name,scale=mainScale,regions});
        var hidden=HideGlyphs(texts);
        try{await Task.Delay(80);await Screenshot(name+"-background");}
        finally{RestoreGlyphs(hidden);}
        await Task.Delay(80);
    }

    private static async Task RunWindowsAsync()
    {
        var services=AppServices.Current; var vm=_window.Vm; var miniVm=vm.MiniVm;
        for(var i=0;!vm.IsBackendConnected;i++) { if(i>200) throw new TimeoutException("Backend connection"); await Task.Delay(50); }
        vm.NavigateTo("home"); await Task.Delay(350);
        var mainBounds=BoundsKey(_window); var page=vm.SelectedNavKey;
        var sse=typeof(ViewModels.MainViewModel).GetField("_sseCts",Instance)!.GetValue(vm);
        var clipboard=typeof(MainWindow).GetField("_clipboardWatcher",Instance)!.GetValue(_window);
        services.ShowMiniWindow(); var mini=services.MiniWindow!; await Task.Delay(350);
        mini.AppWindow.Move(new PointInt32(_window.AppWindow.Position.X+_window.AppWindow.Size.Width-mini.AppWindow.Size.Width-30,_window.AppWindow.Position.Y+60));
        services.ShowMiniWindow();
        Checks["miniSingleton"]=ReferenceEquals(mini,services.MiniWindow);
        Checks["independentHwnd"]=WinRT.Interop.WindowNative.GetWindowHandle(mini)!=WinRT.Interop.WindowNative.GetWindowHandle(_window);
        Checks["mainBoundsAndPagePreserved"]=BoundsKey(_window)==mainBounds&&vm.SelectedNavKey==page;
        Checks["sharedMiniVm"]=ReferenceEquals(MiniField<MiniModePanel>(mini,"Panel").Vm,miniVm);
        await Screenshot("windows-initial-collapsed");

        miniVm.MaxHeight=720; miniVm.Container="mp4"; miniVm.UseRulesIfMatched=false;
        await Phase("mini-fold-reverse",1,async()=>
        {
            for(var i=0;i<12;i++) { Toggle(mini).IsChecked=i%2==0; await Task.Delay(45); }
            Toggle(mini).IsChecked=true; await Task.Delay(340);
        });
        Checks["foldRetainsParameters"]=miniVm.IsParametersExpanded&&miniVm.MaxHeight==720&&miniVm.Container=="mp4";
        var work=DisplayArea.GetFromWindowId(mini.AppWindow.Id,DisplayAreaFallback.Nearest).WorkArea;
        Checks["miniHeightInsideWorkArea"]=mini.AppWindow.Size.Height<=work.Height&&mini.AppWindow.Position.Y>=work.Y;
        await Screenshot("windows-expanded");
        var mainPin=Pinned(_window);
        typeof(MiniWindow).GetMethod("Pin_Click",Instance)!.Invoke(mini,new object[]{mini,new RoutedEventArgs()});
        Checks["independentTopmost"]=Pinned(mini)&&Pinned(_window)==mainPin;
        _window.AppWindow.Hide(); await Task.Delay(200);
        Checks["visibleMiniKeepsMotionActive"]=!vm.IsMainWindowVisible&&Motion.Enabled==new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        Checks["hiddenMainKeepsSse"]=ReferenceEquals(sse,typeof(ViewModels.MainViewModel).GetField("_sseCts",Instance)!.GetValue(vm));
        _window.RestoreFromTrayOrActivate(); mini.RestoreOrActivate(); await Task.Delay(100);

        foreach(var theme in new[]{"dark","light"})
        {
            vm.SettingsVm.SelectedTheme=theme;
            foreach(var style in new[]{"auto","solid","acrylic","aero","halftone"})
            {
                Select(style); await Task.Delay(430);
                Checks["windowTheme/"+theme+"/"+style]=((FrameworkElement)mini.Content).ActualTheme==((FrameworkElement)_window.Content).ActualTheme;
                Checks["windowMaterial/"+theme+"/"+style]=mini.SystemBackdrop?.GetType()==_window.SystemBackdrop?.GetType();
                Materials.Add(new { multiWindowCase=theme+"/"+style,main=Bounds(_window),mini=Bounds(mini),miniBackdrop=mini.SystemBackdrop?.GetType().Name,mainBackdrop=_window.SystemBackdrop?.GetType().Name });
                await Screenshot("windows-"+theme+"-"+style);
                await MiniContrast(mini,"windows-"+theme+"-"+style);
            }
        }
        var language=services.Loc.CurrentLanguage;
        services.Loc.SetLanguage("en");await Task.Delay(100);
        var heading=Find<Microsoft.UI.Xaml.Controls.TextBlock>(Toggle(mini))!;
        Checks["sharedLanguage"]=heading.Text==services.Loc.T("自定义下载参数")&&heading.Text!="自定义下载参数";
        services.Loc.SetLanguage(language);
        vm.SettingsVm.SelectedTheme="dark";
        services.LocalState.Current.UsePureBlackDarkMode=true;vm.RaiseThemeChanged();await Task.Delay(400);
        Checks["pureBlackBothWindows"]=_window.SystemBackdrop is null&&mini.SystemBackdrop is null
            &&((Microsoft.UI.Xaml.Controls.Grid)mini.Content).Background is SolidColorBrush { Color.A:255,Color.R:0,Color.G:0,Color.B:0 };
        services.LocalState.Current.UsePureBlackDarkMode=false;vm.RaiseThemeChanged();await Task.Delay(400);
        var closedWindows=new List<WeakReference<MiniWindow>>();
        await Phase("mini-close-open",1,async()=>
        {
            for(var i=0;i<12;i++) { closedWindows.Add(new(mini));mini.Close(); await Task.Delay(50); services.ShowMiniWindow(); mini=services.MiniWindow!; await Task.Delay(75); }
            await Task.Delay(400);
        });
        Checks["miniPreferencesPersist"]=miniVm.IsParametersExpanded&&Toggle(mini).IsChecked==true&&Pinned(mini)&&miniVm.MaxHeight==720;
        // Diagnostic-only reachability check. Product code never forces GC.
        // RenderTargetBitmap/WGC can still own the most recent XAML commits.
        // Drain commits/finalizers before measuring persistent reachability.
        var retained=closedWindows.Count;
        for(var settle=0;settle<4&&retained>1;settle++)
        {
            await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual((UIElement)mini.Content).Compositor.RequestCommitAsync();
            await Task.Delay(250);
            GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();await Task.Delay(100);
            retained=closedWindows.Count(w=>w.TryGetTarget(out _));
        }
        Materials.Add(new {closedMiniWindows=closedWindows.Count,retainedAfterDiagnosticGc=retained});
        Checks["closedMiniWindowsReleased"]=retained<=1;
        Checks["noDuplicateSse"]=ReferenceEquals(sse,typeof(ViewModels.MainViewModel).GetField("_sseCts",Instance)!.GetValue(vm));
        Checks["noDuplicateClipboardWatcher"]=ReferenceEquals(clipboard,typeof(MainWindow).GetField("_clipboardWatcher",Instance)!.GetValue(_window));
        Checks["oneSecondaryWindow"]=((System.Collections.ICollection)typeof(AppServices).GetField("_secondaryWindows",Instance)!.GetValue(services)!).Count==1;
        typeof(MiniWindow).GetMethod("Tasks_Click",Instance)!.Invoke(mini,new object[]{mini,new RoutedEventArgs()}); await Task.Delay(250);
        Checks["viewTasksActivatesMain"]=vm.SelectedNavKey=="tasks"&&_window.AppWindow.IsVisible&&mini.AppWindow.IsVisible;
        Checks["mainBoundsUnchangedAfterAllMiniOperations"]=BoundsKey(_window)==mainBounds;
        Checks["splashNotReplayed"]=_window.StartupPlayCount==1&&_window.SplashRemoved;

        // This matrix now ends in halftone. Explicitly request Aero before
        // testing transparent-controller fallback and recovery.
        Select("aero"); await WaitForBackdropAsync("windows-policy-aero");
        Checks["compatibilityRequestedAero"]=vm.SettingsVm.SelectedBackdropStyle=="aero";
        GlassEnvironment.SetDiagnosticFallback("transparency_disabled");await WaitForBackdropAsync("windows-policy-disabled");
        Checks["transparentFallbackBothWindows"]=_window.SystemBackdrop is null&&mini.SystemBackdrop is null;
        await Screenshot("windows-compatibility-fallback");
        GlassEnvironment.SetDiagnosticFallback(null);await WaitForBackdropAsync("windows-policy-restored");
        Checks["transparentRestoredBothWindows"]=_window.SystemBackdrop is TransparentGlassBackdrop { IsTransparent:true }&&mini.SystemBackdrop is TransparentGlassBackdrop { IsTransparent:true };
        Motion.SetDiagnosticPreference(false);Toggle(mini).IsChecked=false;await Task.Delay(80);
        Checks["reducedMotionMiniSettles"]=!miniVm.IsParametersExpanded&&Motion.ActiveAnimationCount==0;
        Motion.SetDiagnosticPreference(null);

        if(Environment.GetEnvironmentVariable("OMNI_WINDOW_DOWNLOAD_URL") is { Length:>0 } url)
        {
            miniVm.MaxHeight=0;miniVm.InputUrl=url;await miniVm.SubmitQuickDownloadAsync();
            Checks["miniDownloadSubmitted"]=!miniVm.HasStatusError;
            var tracked=typeof(ViewModels.MiniModeViewModel).GetField("_trackedTaskId",Instance)!.GetValue(miniVm) as string;
            mini.Close();await Task.Delay(600);services.ShowMiniWindow();mini=services.MiniWindow!;
            for(var i=0;miniVm.IsTrackedTaskActive;i++) {if(i>300)throw new TimeoutException("Shared real download");await Task.Delay(100);}
            Checks["downloadSurvivesMiniClose"]=!string.IsNullOrWhiteSpace(tracked)&&miniVm.TrackedTaskProgress>=99&&!miniVm.HasStatusError&&vm.IsBackendConnected;
            Checks["downloadUsesOriginalSse"]=ReferenceEquals(sse,typeof(ViewModels.MainViewModel).GetField("_sseCts",Instance)!.GetValue(vm));
            await Screenshot("windows-shared-download-completed");
        }
        Toggle(mini).IsChecked=false;await Task.Delay(350);await Screenshot("windows-final-collapsed");
        await Phase("two-window-idle",1,()=>Task.Delay(2400),false);
        mini.Close();await Task.Delay(350);
        Checks["miniCloseLeavesMainAndBackend"]=services.MiniWindow is null&&_window.AppWindow.IsVisible&&vm.IsBackendConnected;
        var tray=typeof(MainWindow).GetField("_trayIcon",Instance)!.GetValue(_window)!;
        var openMini=(Action)tray.GetType().GetField("_onToggleMiniMode",Instance)!.GetValue(tray)!;
        openMini();await Task.Delay(250);
        Checks["trayOpensIndependentMini"]=services.MiniWindow is { AppWindow.IsVisible:true };
        var trayMini=services.MiniWindow;openMini();await Task.Delay(100);
        Checks["trayReusesMini"]=ReferenceEquals(trayMini,services.MiniWindow);
        services.MiniWindow?.Close();
        if(Checks.Values.Any(v=>!v))throw new Exception("Multiwindow checks: "+JsonSerializer.Serialize(Checks));
    }
}
#endif
