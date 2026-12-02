#if PERFORMANCE_PROBE
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Diagnostics;

internal static partial class BackdropProbe
{
    [DllImport("user32.dll",EntryPoint="GetWindowDisplayAffinity")]private static extern bool ReadCaptureAffinity(IntPtr window,out uint value);
    [DllImport("user32.dll",EntryPoint="ShowWindow")]private static extern bool NativeCaptureShow(IntPtr window,int command);
    private static bool OpaqueHalftone(Window window) => window.SystemBackdrop is null && window.Content is Microsoft.UI.Xaml.Controls.Grid { Background: Microsoft.UI.Xaml.Media.SolidColorBrush { Color.A:255 } };
    private static async Task RunLiveMaterialsAsync()
    {
        var vm=_window.Vm;var services=AppServices.Current;
        vm.SettingsVm.HalftoneCaptureAuthorized=true;
        vm.NavigateTo("home");await Task.Delay(350);
        if(Environment.GetEnvironmentVariable("OMNI_LIVE_GRADIENT_QA")=="1")
        {
            foreach(var pattern in new[]{"bw","color"})foreach(var theme in new[]{"light","dark"})foreach(var style in new[]{"halftone"})
            {
                vm.SettingsVm.SelectedTheme=theme;Select(style);GlassScene.RefreshCapturePermission();_window.Activate();
                // Half-tone must commit its opaque root on request, before
                // capture's separate 300 ms exclusion guard can finish.
                for(var pending=0;pending<40&&!OpaqueHalftone(_window);pending++)await Task.Delay(10);
                Checks["paperBeforeCaptureReady/"+pattern+"/"+theme]=OpaqueHalftone(_window)&&DesktopBackgroundSource.ActiveStreams==0;
                var start=DateTime.UtcNow.Ticks;
                File.WriteAllText(_output+"-capture-fixture-command.txt","gradient-"+pattern);
                await Task.Delay(1000);
                // Observe the fully settled material, rather than the first
                // source frame arriving near the end of a mode transition.
                GlassScene.RequestValidationFrame();await Task.Delay(200);
                Checks["gradientLive/"+pattern+"/"+theme+"/"+style]=DesktopBackgroundSource.ActiveStreams==1;
                var end=DateTime.UtcNow.Ticks;
                DesktopBackgroundSource.FreezeForVisualValidation();await Task.Delay(100);
                await Screenshot("gradient-"+pattern+"-"+theme+"-"+style);
                var bounds=DesktopBackgroundSource.ClientBounds(WinRT.Interop.WindowNative.GetWindowHandle(_window));
                var display=DisplayArea.GetFromWindowId(_window.AppWindow.Id,DisplayAreaFallback.Nearest).OuterBounds;
                Materials.Add(new{pattern,theme,style,startTicks=start,endTicks=end,scale=NativeShellHelper.WindowScale(_window),monitorTop=display.Y,monitorHeight=display.Height,client=new{left=bounds.Left,top=bounds.Top,right=bounds.Right,bottom=bounds.Bottom},capture=DesktopBackgroundSource.DiagnosticState()});
            }
            foreach(var theme in new[]{"light","dark"})
            {
                vm.SettingsVm.SelectedTheme=theme;Select("aero");
                File.WriteAllText(_output+"-capture-fixture-command.txt","gradient-bw");await Task.Delay(700);
                Checks["liquidNoCapture/"+theme]=DesktopBackgroundSource.ActiveStreams==0;
                await Screenshot("glass-neutral-"+theme);
            }
            File.WriteAllText(_output+"-capture-fixture-command.txt","static");await Task.Delay(400);
            if(Environment.GetEnvironmentVariable("OMNI_LIVE_GRADIENT_ONLY")=="1")return;
        }
        if(Environment.GetEnvironmentVariable("OMNI_LIVE_LIFECYCLE_ONLY")!="1")foreach(var theme in new[]{"light","dark"})
        {
            vm.SettingsVm.SelectedTheme=theme;
            foreach(var style in new[]{"auto","solid","acrylic","aero","halftone"})
            {
                Select(style);GlassScene.RefreshCapturePermission();_window.Activate();await Task.Delay(800);
                var halftone=style is "halftone";
                if(halftone)
                {
                    Checks["liveStream/"+theme+"/"+style]=DesktopBackgroundSource.ActiveStreams==1;
                    ReadCaptureAffinity(WinRT.Interop.WindowNative.GetWindowHandle(_window),out var affinity);
                    Checks["excluded/"+theme+"/"+style]=affinity==0x11;
                    var changed=DesktopBackgroundSource.ChangedFrames;
                    File.WriteAllText(_output+"-capture-fixture-command.txt","dynamic");
                    await Phase("live/"+theme+"/"+style,1,async()=>await Task.Delay(2100));
                    Checks["dynamicBackground/"+theme+"/"+style]=DesktopBackgroundSource.ChangedFrames>changed+5;
                    File.WriteAllText(_output+"-capture-fixture-command.txt","static");await Task.Delay(400);
                    var original=_window.AppWindow.Position;
                    await Phase("move/"+theme+"/"+style,1,async()=>
                    {for(var i=0;i<12;i++){_window.AppWindow.Move(new(original.X+i*5,original.Y+i*2));await Task.Delay(15);}_window.AppWindow.Move(original);await Task.Delay(250);});
                    if(Environment.GetEnvironmentVariable("OMNI_LIVE_VIDEO_QA")=="1")
                    {
                        changed=DesktopBackgroundSource.ChangedFrames;
                        File.WriteAllText(_output+"-capture-fixture-command.txt","video");
                        await Phase("video/"+theme+"/"+style,1,async()=>await Task.Delay(2500));
                        Checks["videoBackground/"+theme+"/"+style]=DesktopBackgroundSource.ChangedFrames>changed+12;
                    }
                    DesktopBackgroundSource.FreezeForVisualValidation();await Task.Delay(100);
                    File.WriteAllText(_output+"-capture-fixture-command.txt","static");await Task.Delay(100);
                    Materials.Add(new{style,theme,photo="actual last GPU output; capture stopped before photograph",processed=DesktopBackgroundSource.ProcessedFrames,changed=DesktopBackgroundSource.ChangedFrames,unchanged=DesktopBackgroundSource.UnchangedFrames});
                }
                else Checks["noCapture/"+theme+"/"+style]=DesktopBackgroundSource.ActiveStreams==0;
                await Screenshot("live-"+theme+"-"+style);
            }
        }
        Select("solid");vm.SettingsVm.SelectedTheme="light";
        File.WriteAllText(_output+"-capture-fixture-command.txt","black");await Task.Delay(250);
        var beforeBlack=DesktopBackgroundSource.InitialUnchangedFramesPresented;
        Select("halftone");GlassScene.RefreshCapturePermission();await Task.Delay(700);
        Checks["initialBlackBackgroundPresented"]=DesktopBackgroundSource.InitialUnchangedFramesPresented>beforeBlack;
        DesktopBackgroundSource.FreezeForVisualValidation();await Task.Delay(80);
        await Screenshot("live-initial-black-background");
        GlassScene.RefreshCapturePermission();await Task.Delay(650);
        var beforeBw=DesktopBackgroundSource.ChangedFrames;
        File.WriteAllText(_output+"-capture-fixture-command.txt","bw");await Task.Delay(400);
        Checks["blackWhitePatternUpdates"]=DesktopBackgroundSource.ChangedFrames>beforeBw;
        DesktopBackgroundSource.FreezeForVisualValidation();await Task.Delay(100);
        await Screenshot("live-black-white-test");
        File.WriteAllText(_output+"-capture-fixture-command.txt","static");
        Select("halftone");GlassScene.RefreshCapturePermission();await Task.Delay(700);
        services.ShowMiniWindow();var mini=services.MiniWindow!;await Task.Delay(650);
        Checks["oneSharedStream"]=DesktopBackgroundSource.ActiveStreams==1;
        ReadCaptureAffinity(WinRT.Interop.WindowNative.GetWindowHandle(mini),out var miniAffinity);
        Checks["miniExcluded"]=miniAffinity==0x11;
        Checks["mainAndMiniOpaquePaper"]=OpaqueHalftone(_window)&&OpaqueHalftone(mini);
        GlassEnvironment.SetDiagnosticFallback("transparency_disabled");await Task.Delay(650);
        Checks["sharedPolicyStopsBothWindows"]=DesktopBackgroundSource.ActiveStreams==0&&OpaqueHalftone(_window)&&OpaqueHalftone(mini);
        GlassEnvironment.SetDiagnosticFallback(null);await Task.Delay(650);
        Checks["sharedPolicyRestoresOneStream"]=DesktopBackgroundSource.ActiveStreams==1;
        mini.AppWindow.Move(new(_window.AppWindow.Position.X+500,_window.AppWindow.Position.Y+300));
        File.WriteAllText(_output+"-capture-fixture-command.txt","gradient-color");await Task.Delay(500);
        DesktopBackgroundSource.FreezeForVisualValidation();await Task.Delay(100);
        await Screenshot("paper-main-and-mini");
        GlassScene.RefreshCapturePermission();await Task.Delay(650);
        _window.AppWindow.Hide();await Task.Delay(250);
        Checks["miniRemainsLive"]=DesktopBackgroundSource.ActiveStreams==1;
        mini.AppWindow.Hide();await Task.Delay(150);
        Checks["hiddenImmediatelyStops"]=DesktopBackgroundSource.ActiveStreams==0;
        _window.RestoreFromTrayOrActivate();mini.Activate();await Task.Delay(650);
        Checks["restoredOneStream"]=DesktopBackgroundSource.ActiveStreams==1;
        mini.Close();await Task.Delay(200);
        Checks["miniCloseKeepsMainCapture"]=DesktopBackgroundSource.ActiveStreams==1;
        ((OverlappedPresenter)_window.AppWindow.Presenter).Minimize();await Task.Delay(200);
        Checks["minimizedStops"]=DesktopBackgroundSource.ActiveStreams==0;
        _window.RestoreFromTrayOrActivate();await Task.Delay(600);
        vm.SettingsVm.HalftoneCaptureAuthorized=false;await Task.Delay(250);
        Checks["permissionOffStops"]=DesktopBackgroundSource.ActiveStreams==0;
        Checks["permissionOffKeepsPaper"]=OpaqueHalftone(_window);
        File.WriteAllText(_output+"-capture-fixture-command.txt","focus");await Task.Delay(200);
        await Screenshot("live-wallpaper-fallback");
        vm.SettingsVm.HalftoneCaptureAuthorized=true;await Task.Delay(650);
        Checks["permissionOnRestarts"]=DesktopBackgroundSource.ActiveStreams==1;
        GlassEnvironment.SetDiagnosticFallback("transparency_disabled");await Task.Delay(700);
        Checks["restrictedEnvironmentKeepsPaperWithoutCapture"]=OpaqueHalftone(_window)&&DesktopBackgroundSource.ActiveStreams==0;
        await Screenshot("paper-restricted-fallback");
        GlassEnvironment.SetDiagnosticFallback(null);await Task.Delay(650);
        Checks["environmentRestoreResumesCapture"]=DesktopBackgroundSource.ActiveStreams==1;
        var priorTheme=vm.SettingsVm.SelectedTheme;
        vm.SettingsVm.SelectedTheme="dark";await Task.Delay(100);
        vm.ToggleLightDarkTheme(((FrameworkElement)_window.Content).ActualTheme==ElementTheme.Dark);await Task.Delay(100);
        Checks["paperThemeToggleToLight"]=vm.SettingsVm.SelectedTheme=="light";
        vm.ToggleLightDarkTheme(false);await Task.Delay(100);
        Checks["paperThemeToggleBackToDark"]=vm.SettingsVm.SelectedTheme=="dark";
        vm.SettingsVm.UsePureBlackDark=true;await Task.Delay(400);
        Checks["pureBlackOverridesPaper"]=((Microsoft.UI.Xaml.Controls.Grid)_window.Content).Background is Microsoft.UI.Xaml.Media.SolidColorBrush black&&black.Color==Microsoft.UI.Colors.Black&&DesktopBackgroundSource.ActiveStreams==0;
        vm.SettingsVm.UsePureBlackDark=false;vm.SettingsVm.SelectedTheme=priorTheme;await Task.Delay(650);
        await Phase("live-rapid-switch",1,async()=>
        {for(var i=0;i<24;i++){Select(new[]{"auto","solid","acrylic","aero","halftone"}[i%5]);await Task.Delay(45);}Select("aero");await Task.Delay(450);});
        Checks["leavingHalftoneStops"]=DesktopBackgroundSource.ActiveStreams==0;
        Checks["sourceGpuReady"]=DesktopBackgroundSource.ProcessedFrames>0;
        Select("halftone");GlassScene.RefreshCapturePermission();await Task.Delay(700);
        vm.NavigateTo("settings");await Task.Delay(350);
        var settings=(Microsoft.UI.Xaml.Controls.Page)Control<Microsoft.UI.Xaml.Controls.Frame>("ContentFrame").Content;
        var selector=(Microsoft.UI.Xaml.Controls.ComboBox)settings.FindName("BackdropStyleCombo");
        Checks["fiveMaterialChoices"]=selector.Items.Count==5&&string.Join(",",selector.Items.Cast<Microsoft.UI.Xaml.Controls.ComboBoxItem>().Select(item=>item.Tag))=="auto,solid,acrylic,aero,halftone";
        DesktopBackgroundSource.FreezeForVisualValidation();await Task.Delay(80);await Screenshot("paper-settings-five-choices");GlassScene.RefreshCapturePermission();await Task.Delay(650);
        vm.NavigateTo("home");await Task.Delay(250);DesktopBackgroundSource.FreezeForVisualValidation();await Task.Delay(80);
        await CheckElevatedSurfaces("halftone","paper");
        vm.NavigateTo("settings");await Task.Delay(250);GlassScene.RefreshCapturePermission();await Task.Delay(650);
        Materials.Add(new{nativeDropdown="before",capture=DesktopBackgroundSource.DiagnosticState()});
        selector.IsDropDownOpen=true;await Task.Delay(200);selector.SelectedIndex=4;selector.IsDropDownOpen=false;
        await Task.Delay(1500);Materials.Add(new{nativeDropdown="after",capture=DesktopBackgroundSource.DiagnosticState()});
        File.WriteAllText(_output+"-capture-fixture-command.txt","dynamic");var beforeNative=DesktopBackgroundSource.ChangedFrames;
        await Task.Delay(2000);Materials.Add(new{nativeDropdown="dynamic",capture=DesktopBackgroundSource.DiagnosticState()});
        Checks["nativeDropdownKeepsLiveBackground"]=DesktopBackgroundSource.ChangedFrames>beforeNative+5;
        File.WriteAllText(_output+"-capture-fixture-command.txt","static");Select("aero");await Task.Delay(400);
        Select("halftone");GlassScene.RefreshCapturePermission();services.ShowMiniWindow();mini=services.MiniWindow!;await Task.Delay(700);
        foreach(var command in new[]{6,0,1})
        {
            NativeCaptureShow(WinRT.Interop.WindowNative.GetWindowHandle(_window),command);NativeCaptureShow(WinRT.Interop.WindowNative.GetWindowHandle(mini),command);
            if(command==1)
            {
                File.WriteAllText(_output+"-capture-fixture-command.txt","focus");
                await Task.Delay(80);DesktopBackgroundSource.FreezeForVisualValidation();await Task.Delay(400);
                ReadCaptureAffinity(WinRT.Interop.WindowNative.GetWindowHandle(_window),out var pausedAffinity);
                Checks["pendingStopPreventsDelayedRestart"]=DesktopBackgroundSource.ActiveStreams==0&&pausedAffinity==0;
                Checks["restorePendingKeepsOpaquePaper"]=OpaqueHalftone(_window)&&OpaqueHalftone(mini);
                await Screenshot("paper-cached-restore");GlassScene.RefreshCapturePermission();
            }
            var visibilityDelay=Environment.GetEnvironmentVariable("OMNI_LIVE_VISIBILITY_DELAY_MS");
            await Task.Delay(int.TryParse(visibilityDelay,out var milliseconds)?milliseconds:650);Materials.Add(new{nativeVisibility=command,capture=DesktopBackgroundSource.DiagnosticState()});
        }
        File.WriteAllText(_output+"-capture-fixture-command.txt","dynamic");beforeNative=DesktopBackgroundSource.ChangedFrames;await Task.Delay(2000);
        Materials.Add(new{nativeVisibility="restored-dynamic",capture=DesktopBackgroundSource.DiagnosticState()});
        Checks["nativeRestoreKeepsLiveBackground"]=DesktopBackgroundSource.ChangedFrames>beforeNative+5;
        File.WriteAllText(_output+"-capture-fixture-command.txt","static");mini.Close();Select("aero");await Task.Delay(400);
    }
}
#endif
