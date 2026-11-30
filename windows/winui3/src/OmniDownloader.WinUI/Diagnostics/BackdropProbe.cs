#if PERFORMANCE_PROBE
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.UI;

namespace OmniDownloader.WinUI.Diagnostics;

internal static class BackdropProbe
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
    private static T Control<T>(string name) => (T)typeof(MainWindow).GetField(name,Instance)!.GetValue(_window)!;
    private static DownloadTask Item(int i, double progress=1) => new() { Id="backdrop-"+i,Title="Backdrop workload "+i,Status=i<20?"DOWNLOADING":"COMPLETED",Progress=progress,CreatedAt=2000000000-i };
    private static string ColorText(Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";

    public static void Start(string output)
    {
        _output=output;
        NativeShellHelper.InitializeThemeResources(AppServices.Current.LocalState.Current.AccentColor);
        var started=Stopwatch.GetTimestamp();_window=new MainWindow(Environment.GetEnvironmentVariable("OMNI_BACKDROP_TRAY")=="1");_constructMs=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        ((FrameworkElement)_window.Content).LayoutUpdated+=(_,_)=>_layouts++;
        ((FrameworkElement)_window.Content).Loaded+=(_,_)=>{if(_firstLoadedClock==0)_firstLoadedClock=Clock();};
        var hwnd=WinRT.Interop.WindowNative.GetWindowHandle(_window);
        File.WriteAllText(output+"-window.json",JsonSerializer.Serialize(new{hwnd=hwnd.ToInt64(),pid=Environment.ProcessId,constructorMs=_constructMs}));
        _window.DispatcherQueue.TryEnqueue(async()=>
        {
            try
            {
                for(var i=0;!File.Exists(output+"-capture-armed.json");i++){if(i>250)throw new TimeoutException("Capture setup");await Task.Delay(20);}
                await Phase("startup",1,async()=>{if(Environment.GetEnvironmentVariable("OMNI_BACKDROP_TRAY")=="1")_window.RestoreFromTrayOrActivate();else _window.Activate();for(var i=0;!File.Exists(output+"-capture-ready.json");i++){if(i>200)throw new TimeoutException("Visible capture setup");await Task.Delay(5);}await Task.Delay(450);},false);
                if(Environment.GetEnvironmentVariable("OMNI_BACKDROP_STARTUP_ONLY")!="1")await RunAsync();
                var ui=new Windows.UI.ViewManagement.UISettings();
                File.WriteAllText(output+".json",JsonSerializer.Serialize(new{label=Environment.GetEnvironmentVariable("OMNI_MOTION_LABEL"),constructorMs=_constructMs,firstLoadedClock=_firstLoadedClock,startupPlayCount=typeof(MainWindow).GetProperty("StartupPlayCount",Instance)?.GetValue(_window),startupAnimationStartedClock=typeof(MainWindow).GetProperty("StartupAnimationStartedClock",Instance)?.GetValue(_window),animationsEnabled=ui.AnimationsEnabled,advancedEffectsEnabled=ui.AdvancedEffectsEnabled,phases=Phases,materials=Materials,checks=Checks},new JsonSerializerOptions{WriteIndented=true}));
                File.WriteAllText(output+"-capture-stop","done");_underlay?.Close();_window.Vm.PrepareShutdown();await Task.Delay(200);Environment.Exit(0);
            }
            catch(Exception error){File.WriteAllText(output+".json",JsonSerializer.Serialize(new{error=error.ToString(),phases=Phases,materials=Materials,checks=Checks}));File.WriteAllText(output+"-capture-stop","error");Environment.Exit(1);}
        });
    }

    private static async Task Phase(string name,int run,Func<Task> action,bool observe=true)
    {
        var delays=new ConcurrentQueue<double>();using var stop=new CancellationTokenSource();
        var monitor=observe?Task.Run(async()=>{try{while(!stop.IsCancellationRequested){var time=Clock();_window.DispatcherQueue.TryEnqueue(()=>delays.Enqueue((Clock()-time)/10000d));await Task.Delay(20,stop.Token).ConfigureAwait(false);}}catch(OperationCanceledException){}}):Task.CompletedTask;
        var process=Process.GetCurrentProcess();var cpu=process.TotalProcessorTime.TotalMilliseconds;var layout=_layouts;var start=Clock();await action();var end=Clock();stop.Cancel();await monitor;process.Refresh();var values=delays.Order().ToArray();
        Phases.Add(new{name,run,start,end,elapsedMs=(end-start)/10000d,cpuMs=process.TotalProcessorTime.TotalMilliseconds-cpu,privateBytes=process.PrivateMemorySize64,workingSet=process.WorkingSet64,layoutEvents=_layouts-layout,queueP95Ms=values.Length>0?values[(int)((values.Length-1)*.95)]:0,queueMaxMs=values.LastOrDefault()});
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
        var app=Application.Current.Resources;var dict=(ResourceDictionary)app.ThemeDictionaries[theme=="dark"?"Default":"Light"];
        var nav=Control<NavigationView>("MainNavView");var navColors=new Dictionary<string,string>();
        foreach(var key in new[]{"NavigationViewContentBackground","NavigationViewExpandedPaneBackground","NavigationViewContentGridBorderBrush"})
            if(nav.Resources.TryGetValue(key,out var brush)&&brush is SolidColorBrush color)navColors[key]=ColorText(color.Color);
        return new{style,theme,controllerType=controller?.GetType().FullName,controllerProperties=properties,backdropType=_window.SystemBackdrop?.GetType().Name,cardSurface=ColorText(((SolidColorBrush)dict["OmniCardSurfaceBrush"]).Color),cardBorder=ColorText(((SolidColorBrush)dict["OmniCardBorderBrush"]).Color),rootColor=(_window.Content as Grid)?.Background is SolidColorBrush bg?ColorText(bg.Color):null,popupSurface=dict.TryGetValue("MenuFlyoutPresenterBackground",out var popup)?popup is SolidColorBrush popupColor?ColorText(popupColor.Color):popup.GetType().Name:null,navColors};
    }

    private static void PatternUnderlay()
    {
        var grid=new Grid();for(var i=0;i<16;i++)grid.RowDefinitions.Add(new RowDefinition());for(var i=0;i<24;i++)grid.ColumnDefinitions.Add(new ColumnDefinition());
        var colors=new[]{Color.FromArgb(255,20,80,230),Color.FromArgb(255,250,100,30),Color.FromArgb(255,40,210,160),Color.FromArgb(255,250,240,220)};
        for(var y=0;y<16;y++)for(var x=0;x<24;x++){var cell=new Border{Background=new SolidColorBrush(colors[(x+y)%colors.Length])};Grid.SetRow(cell,y);Grid.SetColumn(cell,x);grid.Children.Add(cell);}
        _underlay=new Window{Content=grid,Title="Owned backdrop test pattern"};var pos=_window.AppWindow.Position;var size=_window.AppWindow.Size;
        _underlay.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(pos.X-30,pos.Y-30,size.Width+60,size.Height+60));_underlay.Activate();_window.Activate();
    }

    private static async Task Screenshot(string name)
    {
        if(Environment.GetEnvironmentVariable("OMNI_BACKDROP_SCREENSHOTS")!="1")return;
        var filename=Path.GetFileName(_output)+"-"+name+".png";var path=Path.Combine(Path.GetDirectoryName(_output)!,filename);
        File.WriteAllText(_output+"-capture-snapshot-request.txt",filename);
        for(var i=0;!File.Exists(path);i++){if(i>100)throw new TimeoutException("Snapshot "+name);await Task.Delay(20);}await Task.Delay(40);
    }

    private static async Task CheckElevatedSurfaces(string style,string theme)
    {
        var optimized=typeof(NativeShellHelper).GetProperty("ActiveBackdropTransitionCount",BindingFlags.NonPublic|BindingFlags.Static) is not null;
        var button=Find<Button>(Control<Frame>("ContentFrame"))!;
        var flyout=new MenuFlyout();typeof(NativeShellHelper).GetMethod("ConfigureFlyout")?.Invoke(null,new object[]{flyout});flyout.Items.Add(new MenuFlyoutItem{Text="Material menu fixture"});flyout.ShowAt(button);await Task.Delay(150);
        var presenter=VisualTreeHelper.GetOpenPopupsForXamlRoot(((FrameworkElement)_window.Content).XamlRoot).Select(p=>p.Child).Where(p=>p is not null).Select(p=>Find<MenuFlyoutPresenter>(p!)).FirstOrDefault(p=>p is not null);
        Materials.Add(new{menuCase=theme+"/"+style,menuBackground=presenter?.Background?.GetType().Name,menuBackdrop=presenter?.SystemBackdrop?.GetType().Name,menuStyleSetters=presenter?.Style?.Setters.Count});
        if(optimized)Checks["menuTheme/"+theme+"/"+style]=presenter is not null&&presenter.ActualTheme==((FrameworkElement)_window.Content).ActualTheme;
        if(optimized&&style!="auto")Checks["opaqueMenu/"+theme+"/"+style]=presenter?.Background is SolidColorBrush background&&background.Color.A==255;
        flyout.Hide();await Task.Delay(80);
        var dialog=new ContentDialog{Title="Material dialog fixture",Content="Native elevated surface",CloseButtonText="Close"};
        var showing=AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);await Task.Delay(170);
        if(optimized)Checks["dialogTheme/"+theme+"/"+style]=dialog.ActualTheme==((FrameworkElement)_window.Content).ActualTheme;
        if(optimized&&style!="auto")Checks["opaqueDialog/"+theme+"/"+style]=dialog.Background is SolidColorBrush surface&&surface.Color.A==255;
        dialog.Hide();await showing;await Task.Delay(80);
    }

    private static void Select(string style) => _window.Vm.SettingsVm.SelectedBackdropStyle=style;
    private static async Task RunAsync()
    {
        PatternUnderlay();var tasks=Enumerable.Range(0,300).Select(i=>Item(i)).ToArray();_window.Vm.TasksVm.UpdateFromTasks(tasks);_window.Vm.HomeVm.UpdateRecentTasks(tasks);
        var handle=typeof(ViewModels.MainViewModel).GetMethod("HandleSsePayload",Instance)!;
        foreach(var theme in new[]{"light","dark"})
        {
            _window.Vm.SettingsVm.SelectedTheme=theme;
            foreach(var style in new[]{"solid","auto","acrylic","aero"})
            {
                Select(style);_window.Vm.NavigateTo("tasks");await Task.Delay(450);EnsureActiveMaterial();await Task.Delay(80);Materials.Add(Snapshot(style,theme));await Screenshot(theme+"-"+style);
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
        foreach(var from in new[]{"solid","auto","acrylic","aero"})foreach(var to in new[]{"solid","auto","acrylic","aero"})
        {
            if(from==to)continue;Select(from);await Task.Delay(360);
            await Phase("switch/"+from+"/"+to,1,async()=>{Select(to);await Task.Delay(360);});
        }
        await Phase("rapid-switch",1,async()=>{for(var i=0;i<32;i++){Select(new[]{"solid","auto","acrylic","aero"}[i%4]);await Task.Delay(30);}await Task.Delay(400);});
        Checks["latestSelectionWins"]=_window.Vm.SettingsVm.SelectedBackdropStyle=="aero";
        var active=typeof(NativeShellHelper).GetProperty("ActiveBackdropTransitionCount",BindingFlags.NonPublic|BindingFlags.Static);
        if(active is not null)
        {
            Checks["temporaryLayersReleased"]=(int)active.GetValue(null)! ==0;
            Select("acrylic");await Task.Delay(380);var acrylic=_window.SystemBackdrop;Select("aero");await Task.Delay(380);
            Checks["customControllerReused"]=ReferenceEquals(acrylic,_window.SystemBackdrop);
            var motion=typeof(Motion);var preference=motion.GetMethod("SetDiagnosticPreference",BindingFlags.NonPublic|BindingFlags.Static)!;
            Select("solid");await Task.Delay(25);Select("acrylic");preference.Invoke(null,new object?[]{false});
            Checks["reducedMotionAppliesLatestImmediately"]=(int)active.GetValue(null)! ==0&&_window.SystemBackdrop is not null;
            preference.Invoke(null,new object?[]{null});
            _window.Vm.NavigateTo("settings");await Task.Delay(350);var settings=Control<Frame>("ContentFrame").Content;
            var combo=(ComboBox)settings.GetType().GetField("BackdropStyleCombo",Instance)!.GetValue(settings)!;
            Checks["fourOrderedChoices"]=string.Join(",",combo.Items.Cast<ComboBoxItem>().Select(x=>x.Tag))=="solid,auto,acrylic,aero";
        }
        foreach(var style in new[]{"solid","auto","acrylic","aero"})
        {
            AppServices.Current.LocalState.Current.UsePureBlackDarkMode=true;Select(style);_window.Vm.RaiseThemeChanged();await Task.Delay(380);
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
