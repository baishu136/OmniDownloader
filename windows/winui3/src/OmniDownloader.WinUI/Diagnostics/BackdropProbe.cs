#if PERFORMANCE_PROBE
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.UI;

namespace OmniDownloader.WinUI.Diagnostics;

internal static partial class BackdropProbe
{
    private static MainWindow _window = null!;
    private static Window? _underlay;
    private static string _output = "";
    private static readonly List<object> Phases = new();
    private static readonly List<object> Materials = new();
    private static readonly Dictionary<string,bool> Checks = new();
    private static long _layouts;
    private static double _constructMs;
    private static long _firstLoadedClock;
    private static readonly BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static long Clock() => (long)(Stopwatch.GetTimestamp() * (10000000d / Stopwatch.Frequency));
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    private static T Control<T>(string name) => (T)typeof(MainWindow).GetField(name,Instance)!.GetValue(_window)!;
    private static DownloadTask Item(int i, double progress=1) => new() { Id="backdrop-"+i,Title="Backdrop workload "+i,Status=i<20?"DOWNLOADING":"COMPLETED",Progress=progress,CreatedAt=2000000000-i };
    private static string ColorText(Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";

    public static void Start(string output)
    {
        _output=output;
        if (Environment.GetEnvironmentVariable("OMNI_BACKDROP_TRAY")!="1" && Motion.Enabled) InitialBackdropCover.PrepareDevice();
        NativeShellHelper.InitializeThemeResources(AppServices.Current.LocalState.Current.AccentColor);
        var started=Stopwatch.GetTimestamp();_window=new MainWindow(Environment.GetEnvironmentVariable("OMNI_BACKDROP_TRAY")=="1");_constructMs=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if(Environment.GetEnvironmentVariable("OMNI_GLASS_VISUAL")=="1")_window.AppWindow.Move(new Windows.Graphics.PointInt32(150,100));
        ((FrameworkElement)_window.Content).LayoutUpdated+=(_,_)=>_layouts++;
        ((FrameworkElement)_window.Content).Loaded+=(_,_)=>{if(_firstLoadedClock==0)_firstLoadedClock=Clock();};
        var hwnd=WinRT.Interop.WindowNative.GetWindowHandle(_window);
        if(Environment.GetEnvironmentVariable("OMNI_GLASS_VISUAL")=="1"&&Environment.GetEnvironmentVariable("OMNI_LIVE_MATERIAL_QA")!="1")PatternUnderlay(false);
        File.WriteAllText(output+"-window.json",JsonSerializer.Serialize(new{hwnd=hwnd.ToInt64(),sceneHwnd=_underlay is null?0:WinRT.Interop.WindowNative.GetWindowHandle(_underlay).ToInt64(),pid=Environment.ProcessId,constructorMs=_constructMs,metadataClock=Clock(),x=_window.AppWindow.Position.X,y=_window.AppWindow.Position.Y,width=_window.AppWindow.Size.Width,height=_window.AppWindow.Size.Height}));
        _window.DispatcherQueue.TryEnqueue(async()=>
        {
            try
            {
                for(var i=0;!File.Exists(output+"-capture-armed.json");i++){if(i>250)throw new TimeoutException("Capture setup");await Task.Delay(20);}
                if(Environment.GetEnvironmentVariable("OMNI_GLASS_VISUAL")=="1"&&_underlay is not null)
                    for(var i=0;GetForegroundWindow()!=WinRT.Interop.WindowNative.GetWindowHandle(_underlay);i++){if(i>3000)throw new TimeoutException("Owned pattern window needs foreground input before visual/startup capture");await Task.Delay(50);}
                if(Environment.GetEnvironmentVariable("OMNI_LIVE_MATERIAL_QA")=="1")File.WriteAllText(output+"-capture-fixture-command.txt","focus");
                // Diagnostic-only foreground/readiness budget; never delays
                // normal activation or weakens the observer's ownership guard.
                await Phase("startup",1,async()=>{if(Environment.GetEnvironmentVariable("OMNI_BACKDROP_TRAY")=="1")_window.RestoreFromTrayOrActivate();else _window.Activate();for(var i=0;!File.Exists(output+"-capture-ready.json");i++){if(i>2000)throw new TimeoutException("Visible capture setup");await Task.Delay(5);}await Task.Delay(450);if(typeof(MainWindow).GetProperty("SplashCompletion",Instance)?.GetValue(_window) is Task splash)await splash.WaitAsync(TimeSpan.FromSeconds(3));},false);
                if(Environment.GetEnvironmentVariable("OMNI_BACKDROP_BORDER")=="1") await RunBorderProbeAsync();
                else if(Environment.GetEnvironmentVariable("OMNI_BACKDROP_STABILITY")=="1") await RunStabilityAsync();
                else if(Environment.GetEnvironmentVariable("OMNI_GLASS_VISUAL")=="1"&&Environment.GetEnvironmentVariable("OMNI_BACKDROP_STARTUP_ONLY")!="1")
                {
                    if(Environment.GetEnvironmentVariable("OMNI_LIVE_MATERIAL_QA")=="1")await RunLiveMaterialsAsync();
                    else if(Environment.GetEnvironmentVariable("OMNI_WINDOW_QA")=="1")await RunWindowsAsync();
                    else if(Environment.GetEnvironmentVariable("OMNI_GLASS_VIDEO_ONLY")=="1")await RunVideoAsync();
                    else await RunVisualAsync();
                }
                else if(Environment.GetEnvironmentVariable("OMNI_BACKDROP_STARTUP_ONLY")!="1")await RunAsync();
                if(Environment.GetEnvironmentVariable("OMNI_GLASS_INTERACTIVE")=="1")await HoldForNativeInputAsync();
                var ui=new Windows.UI.ViewManagement.UISettings();
                File.WriteAllText(output+".json",JsonSerializer.Serialize(new{label=Environment.GetEnvironmentVariable("OMNI_MOTION_LABEL"),constructorMs=_constructMs,firstLoadedClock=_firstLoadedClock,splashRemoved=typeof(MainWindow).GetProperty("SplashRemoved",Instance)?.GetValue(_window),startupPlayCount=typeof(MainWindow).GetProperty("StartupPlayCount",Instance)?.GetValue(_window),startupAnimationStartedClock=typeof(MainWindow).GetProperty("StartupAnimationStartedClock",Instance)?.GetValue(_window),animationsEnabled=ui.AnimationsEnabled,advancedEffectsEnabled=ui.AdvancedEffectsEnabled,phases=Phases,materials=Materials,checks=Checks},new JsonSerializerOptions{WriteIndented=true}));
                File.WriteAllText(output+"-capture-stop","done");_underlay?.Close();_window.Vm.PrepareShutdown();await Task.Delay(200);Environment.Exit(0);
            }
            catch(Exception error){File.WriteAllText(output+".json",JsonSerializer.Serialize(new{error=error.ToString(),phases=Phases,materials=Materials,checks=Checks}));File.WriteAllText(output+"-capture-stop","error");Environment.Exit(1);}
        });
    }

    private static async Task Phase(string name,int run,Func<Task> action,bool observe=true)
    {
        var readability=typeof(MainWindow).Assembly.GetType("OmniDownloader.WinUI.Helpers.GlassReadability");
        long ReadCounter(string property)=>(long?)readability?.GetProperty(property,BindingFlags.Static|BindingFlags.NonPublic)?.GetValue(null)??0;
        var scanBefore=ReadCounter("DiagnosticScanNodes");var inkBefore=ReadCounter("DiagnosticInkRefreshes");var recomputeBefore=ReadCounter("DiagnosticInkRecomputations");
        var delays=new ConcurrentQueue<double>();using var stop=new CancellationTokenSource();
        var monitor=observe?Task.Run(async()=>{try{while(!stop.IsCancellationRequested){var time=Clock();_window.DispatcherQueue.TryEnqueue(()=>delays.Enqueue((Clock()-time)/10000d));await Task.Delay(20,stop.Token).ConfigureAwait(false);}}catch(OperationCanceledException){}}):Task.CompletedTask;
        var process=Process.GetCurrentProcess();var cpu=process.TotalProcessorTime.TotalMilliseconds;var layout=_layouts;var start=Clock();await action();var end=Clock();stop.Cancel();await monitor;process.Refresh();var values=delays.Order().ToArray();
        Phases.Add(new{name,run,start,end,elapsedMs=(end-start)/10000d,cpuMs=process.TotalProcessorTime.TotalMilliseconds-cpu,privateBytes=process.PrivateMemorySize64,workingSet=process.WorkingSet64,layoutEvents=_layouts-layout,readabilityScanNodes=ReadCounter("DiagnosticScanNodes")-scanBefore,readabilityInkRefreshes=ReadCounter("DiagnosticInkRefreshes")-inkBefore,readabilityInkRecomputations=ReadCounter("DiagnosticInkRecomputations")-recomputeBefore,queueP95Ms=values.Length>0?values[(int)((values.Length-1)*.95)]:0,queueMaxMs=values.LastOrDefault()});
    }

    private static T? Find<T>(DependencyObject root) where T:DependencyObject
    {
        if(root is T found)return found;
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)if(Find<T>(VisualTreeHelper.GetChild(root,i)) is {} child)return child;
        return null;
    }

    private static object? GetController() => _window.SystemBackdrop?.GetType().BaseType?.GetProperty("ActiveController",Instance)?.GetValue(_window.SystemBackdrop);
    private static void EnsureActiveMaterial()
    {
        // Foreground-material benchmark condition, identical for both versions.
        // Native popup deactivation can leave the inherited configuration inactive.
        _window.Activate();
        var configuration=_window.SystemBackdrop?.GetType().BaseType?.GetField("_configuration",Instance)?.GetValue(_window.SystemBackdrop);
        if(configuration is Microsoft.UI.Composition.SystemBackdrops.SystemBackdropConfiguration active)active.IsInputActive=true;
    }
    private static object Snapshot(string style,string theme)
    {
        var controller=GetController();var properties=new Dictionary<string,object?>();
        if(controller is not null)foreach(var name in new[]{"Kind","TintColor","TintOpacity","LuminosityOpacity","FallbackColor","State"})
        {
            var value=controller.GetType().GetProperty(name)?.GetValue(controller);
            properties[name]=value is Color color?ColorText(color):value?.ToString();
        }
        var app=((FrameworkElement)_window.Content).Resources;var dict=(ResourceDictionary)app.ThemeDictionaries[theme.StartsWith("dark")?"Default":"Light"];
        var nav=Control<NavigationView>("MainNavView");var navColors=new Dictionary<string,string>();
        foreach(var key in new[]{"NavigationViewContentBackground","NavigationViewExpandedPaneBackground","NavigationViewContentGridBorderBrush"})
            if(nav.Resources.TryGetValue(key,out var brush)&&brush is SolidColorBrush color)navColors[key]=ColorText(color.Color);
        var configuration=_window.SystemBackdrop?.GetType().BaseType?.GetField("_configuration",Instance)?.GetValue(_window.SystemBackdrop) as Microsoft.UI.Composition.SystemBackdrops.SystemBackdropConfiguration;
        return new{style,theme,foreground=GetForegroundWindow()==WinRT.Interop.WindowNative.GetWindowHandle(_window),inputActive=configuration?.IsInputActive,connected=_window.SystemBackdrop is TransparentGlassBackdrop glass?glass.IsConnected:(_window.SystemBackdrop as SafeSystemBackdropBase)?.IsConnected,controllerType=controller?.GetType().FullName,controllerProperties=properties,backdropType=_window.SystemBackdrop?.GetType().Name,systemSampledEdges=(_window.SystemBackdrop as TransparentGlassBackdrop)?.HasSystemSampledEdges,cardSurface=ColorText(((SolidColorBrush)dict["OmniCardSurfaceBrush"]).Color),cardBorder=ColorText(((SolidColorBrush)dict["OmniCardBorderBrush"]).Color),rootColor=(_window.Content as Grid)?.Background is SolidColorBrush bg?ColorText(bg.Color):null,popupSurface=dict.TryGetValue("MenuFlyoutPresenterBackground",out var popup)?popup is SolidColorBrush popupColor?ColorText(popupColor.Color):popup.GetType().Name:null,navColors};
    }

    private static IEnumerable<TextBlock> Texts(DependencyObject parent)
    {
        if(parent is UIElement element&&(element.Visibility!=Visibility.Visible||element.Opacity==0))yield break;
        if(parent is TextBlock text)yield return text;
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)foreach(var child in Texts(VisualTreeHelper.GetChild(parent,i)))yield return child;
    }

    private static async Task ContrastSnapshot(string name)
    {
        var root=(FrameworkElement)_window.Content;
        var texts=Texts(root).Where(t=>t.ActualWidth>1&&t.ActualHeight>1&&!string.IsNullOrWhiteSpace(t.Text)&&t.Foreground is SolidColorBrush).ToArray();
        var regions=texts.Select(t=>{var p=t.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());return new{text=t.Text,x=p.X,y=p.Y,width=t.ActualWidth,height=t.ActualHeight,fontSize=t.FontSize,inkState=GlassReadability.DiagnosticInk(t),enabled=IsEnabled(t),sourceColor=ColorText(((SolidColorBrush)t.Foreground).Color),color=ColorText((t.TextHighlighters.LastOrDefault()?.Foreground as SolidColorBrush??(SolidColorBrush)t.Foreground).Color)};}).ToArray();
        Materials.Add(new{contrastCase=name,scale=root.XamlRoot.RasterizationScale,regions});
        var hidden = HideGlyphs(texts);
        try{await Task.Delay(60);await Screenshot(name+"-background");}
        finally{RestoreGlyphs(hidden);}

        await Task.Delay(60);
    }

    private sealed record HiddenGlyph(TextBlock Text, double Opacity, List<(Microsoft.UI.Xaml.Documents.TextHighlighter Range, Brush? Foreground)> Ranges);
    private static List<HiddenGlyph> HideGlyphs(IEnumerable<TextBlock> texts)
    {
        var result = new List<HiddenGlyph>();
        foreach (var text in texts)
        {
            var ranges = text.TextHighlighters.Select(r => (r, (Brush?)r.Foreground)).ToList();
            result.Add(new(text, text.Opacity, ranges));
            if (ranges.Count == 0) text.Opacity = 0;
            else foreach (var (range, _) in ranges)
            {
                text.TextHighlighters.Remove(range);
                range.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                text.TextHighlighters.Add(range);
            }
        }
        return result;
    }
    private static void RestoreGlyphs(IEnumerable<HiddenGlyph> texts)
    {
        foreach (var item in texts)
        {
            item.Text.Opacity = item.Opacity;
            foreach (var (range, foreground) in item.Ranges)
            {
                item.Text.TextHighlighters.Remove(range);
                range.Foreground = foreground;
                item.Text.TextHighlighters.Add(range);
            }
        }
    }

    private static bool IsEnabled(DependencyObject element)
    {
        for(var parent=VisualTreeHelper.GetParent(element);parent is not null;parent=VisualTreeHelper.GetParent(parent))
            if(parent is Control { IsEnabled:false })return false;
        return true;
    }

    private static async Task HoldForNativeInputAsync()
    {
        _window.Vm.NavigateTo("settings");await Task.Delay(300);
        var until=DateTime.UtcNow.AddMinutes(5);string? previous=null;
        while(!File.Exists(_output+"-continue")&&DateTime.UtcNow<until)
        {
            var sample=new{clock=Clock(),advancedEffectsEnabled=new Windows.UI.ViewManagement.UISettings().AdvancedEffectsEnabled,material=Snapshot(_window.Vm.SettingsVm.SelectedBackdropStyle,((FrameworkElement)_window.Content).ActualTheme==ElementTheme.Dark?"dark":"light")};
            var state=JsonSerializer.Serialize(sample);File.WriteAllText(_output+"-interactive.json",state);
            var key=state[(state.IndexOf("advancedEffectsEnabled")-1)..];
            if(key!=previous){Materials.Add(new{compatibility=sample});previous=key;}
            await Task.Delay(200);
        }
    }

    private static async Task RunVideoAsync()
    {
        // Clean recording: no text suppression, snapshots, synthetic progress or dialogs.
        await Task.Delay(800);
        foreach(var theme in new[]{"dark","light"})
        {
            _window.Vm.SettingsVm.SelectedTheme=theme;_window.Vm.NavigateTo("home");await Task.Delay(600);
            foreach(var style in new[]{"solid","auto","acrylic","aero","acrylic","aero","auto","solid"})
                await Phase("record/"+theme+"/"+style,1,async()=>{Select(style);await Task.Delay(900);});
        }
        await Phase("record/rapid",1,async()=>{for(var i=0;i<16;i++){Select(new[]{"auto","solid","acrylic","aero","halftone"}[i%5]);await Task.Delay(70);}await Task.Delay(700);});
        Checks["cleanRecordingCompleted"]=true;
    }

    private static async Task RunVisualAsync()
    {
        PatternUnderlay();
        var tasks=Enumerable.Range(0,24).Select(i=>Item(i)).ToArray();_window.Vm.TasksVm.UpdateFromTasks(tasks);_window.Vm.HomeVm.UpdateRecentTasks(tasks);
        foreach(var theme in new[]{"light","dark"})
        {
            var singleCase=Environment.GetEnvironmentVariable("OMNI_GLASS_CASE");
            if(!string.IsNullOrEmpty(singleCase)&&!singleCase.StartsWith(theme+"/"))continue;
            _window.Vm.SettingsVm.SelectedTheme=theme;
            foreach(var style in new[]{"auto","solid","acrylic","aero","halftone"})
            {
                if(!string.IsNullOrEmpty(singleCase)&&singleCase!=theme+"/"+style)continue;
                Select(style);_window.Vm.NavigateTo("tasks");_window.Activate();await Task.Delay(650);
                _window.Vm.TasksVm.UpdateFromTasks(tasks);_window.Vm.HomeVm.UpdateRecentTasks(tasks);await Task.Delay(80);
                Materials.Add(Snapshot(style,theme));await Screenshot(theme+"-"+style);await ContrastSnapshot(theme+"-"+style);
                Checks["actualForeground/"+theme+"/"+style]=GetForegroundWindow()==WinRT.Interop.WindowNative.GetWindowHandle(_window);
                if(style is not ("solid" or "halftone"))Checks["actualActive/"+theme+"/"+style]=_window.SystemBackdrop is TransparentGlassBackdrop { IsTransparent:true } || GetController()?.GetType().GetProperty("State")?.GetValue(GetController())?.ToString()=="Active";
                var scroll=Find<ScrollViewer>(Control<Frame>("ContentFrame"))!;
                scroll.ChangeView(null,Math.Min(1000,scroll.ScrollableHeight),null,true);await Task.Delay(250);
                await Screenshot(theme+"-"+style+"-recycled");await ContrastSnapshot(theme+"-"+style+"-recycled");
                scroll.ChangeView(null,0,null,true);await Task.Delay(150);
                if(Environment.GetEnvironmentVariable("OMNI_GLASS_TUNE")=="1"&&_window.SystemBackdrop is ConfigurableAcrylicBackdrop material)
                {
                    var controller=GetController()!;
                    var tint=(Color)controller.GetType().GetProperty("TintColor")!.GetValue(controller)!;
                    var tintOpacity=(float)controller.GetType().GetProperty("TintOpacity")!.GetValue(controller)!;
                    foreach(var luminosity in new[]{.12f,.25f,.4f,.55f,.7f})
                    {
                        material.UpdateParameters(tint,tintOpacity,luminosity,tint);
                        await Task.Delay(250);var name=theme+"-"+style+"-lum"+Math.Round(luminosity*100);
                        Materials.Add(Snapshot(style,theme));await Screenshot(name);await ContrastSnapshot(name);
                    }
                }
                foreach(var page in new[]{"home","batch","rules","settings"})
                {
                    // Allow Frame's native outgoing/entrance visuals to finish;
                    // metadata already points to the new page during handover.
                    _window.Vm.NavigateTo(page);await Task.Delay(700);await Screenshot(theme+"-"+style+"-"+page);
                    await ContrastSnapshot(theme+"-"+style+"-"+page);
                }
                if(Environment.GetEnvironmentVariable("OMNI_GLASS_EXTREMES")=="1"&&style is "acrylic" or "aero")
                {
                    var scene=_underlay!.Content;
                    try
                    {
                        _window.Vm.NavigateTo("tasks");await Task.Delay(350);
                        foreach(var (label,color) in new[]{("white",Microsoft.UI.Colors.White),("black",Microsoft.UI.Colors.Black)})
                        {
                            _underlay.Content=new Grid{Background=new SolidColorBrush(color)};await Task.Delay(400);
                            await Screenshot(theme+"-"+style+"-"+label);await ContrastSnapshot(theme+"-"+style+"-"+label);
                        }
                    }
                    finally{_underlay.Content=scene;await Task.Delay(250);}
                }
                await Phase("visual/"+theme+"/"+style+"/idle",1,()=>Task.Delay(1000),false);
            }
            _window.Vm.NavigateTo("home");
            foreach(var style in new[]{"solid","auto","acrylic","aero","acrylic","aero","auto","solid"})
                await Phase("visual-switch/"+theme+"/"+style,1,async()=>{Select(style);await Task.Delay(650);});
            Select("auto");_window.Vm.NavigateTo("tasks");await Task.Delay(500);
            Materials.Add(Snapshot("auto",theme));await Screenshot(theme+"-auto-return");await ContrastSnapshot(theme+"-auto-return");
        }
        await Phase("visual-rapid-switch",1,async()=>{for(var i=0;i<32;i++){Select(new[]{"auto","solid","acrylic","aero","halftone"}[i%5]);await Task.Delay(30);}await Task.Delay(700);});
        Materials.Add(Snapshot("aero","dark"));
        _underlay!.Activate();await Task.Delay(200);Materials.Add(Snapshot("aero","dark-inactive"));
        _window.Activate();await Task.Delay(200);Materials.Add(Snapshot("aero","dark-reactivated"));
        _window.Vm.NavigateTo("settings");await Task.Delay(350);
        var settings=Control<Frame>("ContentFrame").Content;
        var combo=(ComboBox)settings.GetType().GetField("BackdropStyleCombo",Instance)!.GetValue(settings)!;
        foreach(var index in new[]{0,1,2,3,4})
        {
            _window.Activate();combo.IsDropDownOpen=true;await Task.Delay(180);
            combo.SelectedIndex=index;combo.IsDropDownOpen=false;await Task.Delay(500);
            var style=new[]{"auto","solid","acrylic","aero","halftone"}[index];
            Materials.Add(new{nativeDropdown=style,material=Snapshot(style,"dark")});
            Checks["nativeDropdownLatest/"+style]=_window.Vm.SettingsVm.SelectedBackdropStyle==style;
            Checks["nativeDropdownActive/"+style]=GetForegroundWindow()==WinRT.Interop.WindowNative.GetWindowHandle(_window)
                &&(style is "solid" or "halftone"||_window.SystemBackdrop is TransparentGlassBackdrop { IsTransparent:true } || GetController()?.GetType().GetProperty("State")?.GetValue(GetController())?.ToString()=="Active");
        }
        await Phase("visual-final-idle",1,()=>Task.Delay(2000),false);
    }

    private static void PatternUnderlay(bool activate=true)
    {
        if(_underlay is not null){if(activate)_window.Activate();return;}
        var canvas=new Canvas{Width=1000,Height=700,Background=new SolidColorBrush(Color.FromArgb(255,223,224,205))};
        void Rect(double x,double y,double w,double h,Color color){var r=new Border{Width=w,Height=h,Background=new SolidColorBrush(color)};Canvas.SetLeft(r,x);Canvas.SetTop(r,y);canvas.Children.Add(r);}
        void Circle(double x,double y,double w,double h,Color color){var r=new Microsoft.UI.Xaml.Shapes.Ellipse{Width=w,Height=h,Fill=new SolidColorBrush(color)};Canvas.SetLeft(r,x);Canvas.SetTop(r,y);canvas.Children.Add(r);}
        var blue=Color.FromArgb(255,32,104,220);var coral=Color.FromArgb(255,230,78,45);var green=Color.FromArgb(255,18,158,106);
        Rect(0,0,330,480,blue);Rect(330,0,340,480,coral);Rect(670,0,330,480,green);
        for(var i=0;i<50;i++)Rect(i*22,0,3,480,Color.FromArgb(255,203,211,190));
        Rect(40,60,230,210,Color.FromArgb(255,245,245,230));Rect(51,72,96,180,blue);Rect(160,72,96,180,blue);
        Circle(375,75,200,200,Color.FromArgb(255,255,225,105));Rect(0,480,1000,220,Color.FromArgb(255,75,41,27));
        for(var i=0;i<13;i++)Rect(0,490+i*16,1000,2,Color.FromArgb(255,143,91,53));
        Rect(330,398,170,82,Color.FromArgb(255,245,228,197));Circle(462,400,72,64,Color.FromArgb(255,245,228,197));Circle(475,412,42,38,coral);
        Rect(700,365,110,115,Color.FromArgb(255,246,181,80));Rect(751,130,9,260,Color.FromArgb(255,23,60,30));
        for(var i=0;i<6;i++)Circle(695+(i%2)*50,135+i*31,65,32,Color.FromArgb(255,15,74,42));
        Rect(85,440,165,40,blue);Rect(104,412,160,27,coral);Rect(90,386,160,25,Color.FromArgb(255,241,204,58));
        var grid=new Viewbox{Child=canvas,Stretch=Stretch.Fill};
        _underlay=new Window{Content=grid,Title="Owned backdrop color, texture and object fixture"};var pos=_window.AppWindow.Position;var size=_window.AppWindow.Size;
        _underlay.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(pos.X-30,pos.Y-60,size.Width+60,size.Height+120));_underlay.Activate();if(activate)_window.Activate();
    }

    private static async Task Screenshot(string name)
    {
        if(Environment.GetEnvironmentVariable("OMNI_BACKDROP_SCREENSHOTS")!="1")return;
        var filename=Path.GetFileName(_output)+"-"+name+".png";var path=Path.Combine(Path.GetDirectoryName(_output)!,filename);
        if(File.Exists(path))File.Delete(path);
        var opaque=name=="paper-cached-restore";
        if(opaque&&!OpaqueHalftone(_window))throw new InvalidOperationException("Window capture requires opaque paper");
        File.WriteAllText(_output+(opaque?"-opaque-snapshot-request.txt":"-capture-snapshot-request.txt"),filename);
        for(var i=0;!File.Exists(path);i++){if(i>750)throw new TimeoutException("Snapshot "+name+" (owned scene must remain unobscured)");await Task.Delay(20);}await Task.Delay(40);
    }

    private static async Task CheckElevatedSurfaces(string style,string theme)
    {
        var optimized=typeof(NativeShellHelper).GetProperty("ActiveBackdropTransitionCount",BindingFlags.NonPublic|BindingFlags.Static) is not null;
        var button=Find<Button>(Control<Frame>("ContentFrame"))!;
        var flyout=new MenuFlyout();typeof(NativeShellHelper).GetMethod("ConfigureFlyout")?.Invoke(null,new object[]{flyout});flyout.Items.Add(new MenuFlyoutItem{Text="Material menu fixture"});flyout.ShowAt(button);await Task.Delay(150);
        var presenter=VisualTreeHelper.GetOpenPopupsForXamlRoot(((FrameworkElement)_window.Content).XamlRoot).Select(p=>p.Child).Where(p=>p is not null).Select(p=>Find<MenuFlyoutPresenter>(p!)).FirstOrDefault(p=>p is not null);
        Materials.Add(new{menuCase=theme+"/"+style,menuBackground=presenter?.Background?.GetType().Name,menuAlpha=(presenter?.Background as SolidColorBrush)?.Color.A,menuBackdrop=presenter?.SystemBackdrop?.GetType().Name,menuStyleSetters=presenter?.Style?.Setters.Count});
        if(optimized)Checks["menuTheme/"+theme+"/"+style]=presenter is not null&&presenter.ActualTheme==((FrameworkElement)_window.Content).ActualTheme;
        var alpha=style is "solid" or "halftone"?255:style=="acrylic"?(theme=="dark"?240:242):244;
        if(optimized&&style!="auto")Checks["menuMaterial/"+theme+"/"+style]=presenter?.Background is SolidColorBrush background&&background.Color.A==alpha;
        await Screenshot(theme+"-"+style+"-menu");
        flyout.Hide();await Task.Delay(80);
        var dialog=new ContentDialog{Title="Material dialog fixture",Content="Native elevated surface",CloseButtonText="Close"};
        var showing=AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);await Task.Delay(170);
        if(optimized)Checks["dialogTheme/"+theme+"/"+style]=dialog.ActualTheme==((FrameworkElement)_window.Content).ActualTheme;
        if(optimized&&style!="auto")Checks["dialogMaterial/"+theme+"/"+style]=dialog.Background is SolidColorBrush surface&&surface.Color.A==alpha;
        await Screenshot(theme+"-"+style+"-dialog");
        dialog.Hide();await showing;await Task.Delay(80);
    }

    private static void Select(string style) => _window.Vm.SettingsVm.SelectedBackdropStyle=style;
    private static async Task WaitForBackdropAsync(string name)
    {
        var started=Stopwatch.GetTimestamp();
        var layers=NativeShellHelper.ActiveBackdropTransitionCount;var colors=Motion.ActiveColorAnimationCount;
        var before=(_window.Content as Grid)?.Background is SolidColorBrush brush?ColorText(brush.Color):null;
        while(NativeShellHelper.ActiveBackdropTransitionCount!=0||Motion.ActiveColorAnimationCount!=0)
        {
            if(Stopwatch.GetElapsedTime(started).TotalMilliseconds>2000)throw new TimeoutException("Backdrop completion: "+name);
            await Task.Delay(10);
        }
        Materials.Add(new { settleCase=name,waitMs=Stopwatch.GetElapsedTime(started).TotalMilliseconds,layersBefore=layers,colorsBefore=colors,rootBefore=before,rootAfter=(_window.Content as Grid)?.Background is SolidColorBrush after?ColorText(after.Color):null });
    }
    private static async Task RunAsync()
    {
        PatternUnderlay();var tasks=Enumerable.Range(0,300).Select(i=>Item(i)).ToArray();_window.Vm.TasksVm.UpdateFromTasks(tasks);_window.Vm.HomeVm.UpdateRecentTasks(tasks);
        var handle=typeof(ViewModels.MainViewModel).GetMethod("HandleSsePayload",Instance)!;
        foreach(var theme in new[]{"light","dark"})
        {
            _window.Vm.SettingsVm.SelectedTheme=theme;
            foreach(var style in new[]{"auto","solid","acrylic","aero","halftone"})
            {
                Select(style);_window.Vm.NavigateTo("tasks");await Task.Delay(450);EnsureActiveMaterial();await Task.Delay(80);Materials.Add(Snapshot(style,theme));await Screenshot(theme+"-"+style);
                _window.Vm.TasksVm.UpdateFromTasks(tasks);_window.Vm.HomeVm.UpdateRecentTasks(tasks);await Task.Delay(100);
                await CheckElevatedSurfaces(style,theme);
                EnsureActiveMaterial();await Task.Delay(80);
                if(Environment.GetEnvironmentVariable("OMNI_BACKDROP_QA_ONLY")=="1")continue;
                var scroll=Find<ScrollViewer>(Control<Frame>("ContentFrame"))!;
                for(var run=0;run<4;run++)
                {
                    await Phase(theme+"/"+style+"/idle",run,()=>Task.Delay(600),false);
                    await Phase(theme+"/"+style+"/scroll",run,async()=>{for(var i=0;i<10;i++){scroll.ChangeView(null,i%2==0?Math.Min(1800,scroll.ScrollableHeight):0,null,false);await Task.Delay(70);}});
                    await Phase(theme+"/"+style+"/updates",run,async()=>{
                        var producer=Task.Run(async()=>{for(var tick=0;tick<45;tick++){for(var i=0;i<20;i++){using var doc=JsonSerializer.SerializeToDocument(new{type="task_update",task=Item(i,tick+run*50)});handle.Invoke(_window.Vm,new object[]{doc});}await Task.Delay(15).ConfigureAwait(false);}});
                        for(var i=0;i<8;i++){scroll.ChangeView(null,i%2==0?1000:0,null,false);await Task.Delay(100);}await producer;
                    });
                }
            }
        }
        foreach(var from in new[]{"auto","solid","acrylic","aero","halftone"})foreach(var to in new[]{"auto","solid","acrylic","aero","halftone"})
        {
            if(from==to)continue;Select(from);await Task.Delay(360);
            await Phase("switch/"+from+"/"+to,1,async()=>{Select(to);await Task.Delay(360);});
        }
        await Phase("rapid-switch",1,async()=>{for(var i=0;i<32;i++){Select(new[]{"auto","solid","acrylic","aero","halftone"}[i%5]);await Task.Delay(30);}await Task.Delay(400);});
        Checks["latestSelectionWins"]=_window.Vm.SettingsVm.SelectedBackdropStyle=="solid";
        await WaitForBackdropAsync("rapid-switch");
        var active=typeof(NativeShellHelper).GetProperty("ActiveBackdropTransitionCount",BindingFlags.NonPublic|BindingFlags.Static);
        if(active is not null)
        {
            Checks["temporaryLayersReleased"]=(int)active.GetValue(null)! ==0;
            Select("acrylic");await Task.Delay(380);var acrylic=_window.SystemBackdrop;Select("aero");await Task.Delay(380);
            Checks["aeroUsesTransparentComposition"]=_window.SystemBackdrop is TransparentGlassBackdrop { IsTransparent:true };
            var clear=_window.SystemBackdrop;_window.Vm.SettingsVm.SelectedTheme="light";await Task.Delay(80);Checks["aeroInstanceReusedAcrossThemes"]=ReferenceEquals(clear,_window.SystemBackdrop);_window.Vm.SettingsVm.SelectedTheme="dark";
            var motion=typeof(Motion);var preference=motion.GetMethod("SetDiagnosticPreference",BindingFlags.NonPublic|BindingFlags.Static)!;
            Select("solid");await Task.Delay(25);Select("acrylic");preference.Invoke(null,new object?[]{false});
            Checks["reducedMotionAppliesLatestImmediately"]=(int)active.GetValue(null)! ==0&&_window.SystemBackdrop is not null;
            preference.Invoke(null,new object?[]{null});
            _window.Vm.NavigateTo("settings");await Task.Delay(350);var settings=Control<Frame>("ContentFrame").Content;
            var combo=(ComboBox)settings.GetType().GetField("BackdropStyleCombo",Instance)!.GetValue(settings)!;
            Checks["fiveOrderedChoices"]=string.Join(",",combo.Items.Cast<ComboBoxItem>().Select(x=>x.Tag))=="auto,solid,acrylic,aero,halftone";
        }
        foreach(var style in new[]{"auto","solid","acrylic","aero","halftone"})
        {
            AppServices.Current.LocalState.Current.UsePureBlackDarkMode=true;Select(style);_window.Vm.RaiseThemeChanged();await Task.Delay(380);
            await WaitForBackdropAsync("pure-black/"+style);
            Checks["pureBlack/"+style]=_window.SystemBackdrop is null&&((Grid)_window.Content).Background is SolidColorBrush bg&&bg.Color==Microsoft.UI.Colors.Black;
        }
        AppServices.Current.LocalState.Current.UsePureBlackDarkMode=false;_window.Vm.RaiseThemeChanged();await Task.Delay(380);
        var startup=typeof(MainWindow).GetProperty("StartupPlayCount",Instance);
        if(startup is not null){_window.AppWindow.Hide();await Task.Delay(30);_window.RestoreFromTrayOrActivate();await Task.Delay(350);Checks["startupRunsOnlyOnce"]=(int)startup.GetValue(_window)! ==1;}
        var clock=Stopwatch.GetTimestamp();var colorBefore=DesktopWallpaperTintHelper.ResolveMicaSurfaceColor(true,false);var immediate=Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
        var prefetch=typeof(DesktopWallpaperTintHelper).GetMethod("PrefetchAsync");if(prefetch is not null)await (Task)prefetch.Invoke(null,null)!;
        Materials.Add(new{wallpaperUiCallMs=immediate,initialColor=ColorText(colorBefore),settledColor=ColorText(DesktopWallpaperTintHelper.ResolveMicaSurfaceColor(true,false))});
        if(active is not null)Checks["noRemainingBackdropLayers"]=(int)active.GetValue(null)! ==0;
        await Phase("final-idle",1,()=>Task.Delay(1200),false);
        if(Checks.Values.Any(v=>!v))throw new Exception("Backdrop checks: "+JsonSerializer.Serialize(Checks));
    }
}
#endif
