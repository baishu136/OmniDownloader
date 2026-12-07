#if PERFORMANCE_PROBE
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Controls;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.Foundation;
using Windows.Graphics;

namespace OmniDownloader.WinUI.Diagnostics;
internal static class UiRefinementProbe
{
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd,uint message,IntPtr w,IntPtr l);
    private static readonly BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static MainWindow W = null!;
    private static string Output = "";
    private static readonly List<object> Samples = new();
    private static readonly Dictionary<string,bool> Checks = new();
    private static void Sample(object data) => Samples.Add(JsonSerializer.SerializeToElement(data));
    private static FrameworkElement Root => (FrameworkElement)W.Content;
    private static T Control<T>(string name) where T : class => (T)Root.FindName(name);
    internal static void Start(string output)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNI_STATE_DIR"))) throw new InvalidOperationException("Isolated profile required");
        Output=output;
        NativeShellHelper.InitializeThemeResources(AppServices.Current.LocalState.Current.AccentColor);
        W=new MainWindow();
        var startup=Stopwatch.StartNew();
        var startupSamples=new List<object>();
        EventHandler<object>? rendering=null;
        rendering=(_,_)=>
        {
            startupSamples.Add(new {ms=startup.Elapsed.TotalMilliseconds,loaded=Root.IsLoaded,input=Control<Grid>("ShellContent").IsHitTestVisible,finished=W.SplashCompletion.IsCompleted});
            if(W.SplashCompletion.IsCompleted) CompositionTarget.Rendering-=rendering;
        };
        CompositionTarget.Rendering+=rendering;
        W.Activate();
        W.DispatcherQueue.TryEnqueue(async ()=>
        {
            string? error=null;
            var log=Path.Combine(Environment.GetEnvironmentVariable("OMNI_STATE_DIR")!,"winui_crash.log");
            var before=File.Exists(log)?new FileInfo(log).Length:0;
            try { await Run(); Sample(new {phase="startup-readiness",frames=startupSamples}); } catch(Exception e) { error=e.ToString(); }
            finally { Motion.SetDiagnosticPreference(null); }
            Checks["no-new-exception-log"]=(File.Exists(log)?new FileInfo(log).Length:0)==before;
            File.WriteAllText(Output+".json",JsonSerializer.Serialize(new { error,checks=Checks,samples=Samples },new JsonSerializerOptions{WriteIndented=true}));
            W.Vm.PrepareShutdown();await Task.Delay(100);Environment.Exit(error is null && Checks.Values.All(passed => passed)?0:2);
        });
    }
    private static IEnumerable<DependencyObject> Nodes(DependencyObject node)
    {
        yield return node;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)
            foreach(var child in Nodes(VisualTreeHelper.GetChild(node,i))) yield return child;
    }
    private static IEnumerable<DependencyObject> Parents(DependencyObject node)
    {
        for(var p=VisualTreeHelper.GetParent(node);p is not null;p=VisualTreeHelper.GetParent(p)) yield return p;
    }
    private static string Name(DependencyObject o)=>o.GetType().Name+":"+(o as FrameworkElement)?.Name;
    private static string? BrushText(Brush? b)=>b is SolidColorBrush s?$"#{s.Color.A:X2}{s.Color.R:X2}{s.Color.G:X2}{s.Color.B:X2}":b?.GetType().Name;
    private static Rect Bounds(FrameworkElement e)
    {
        try { return e.TransformToVisual(Root).TransformBounds(new Rect(0,0,e.ActualWidth,e.ActualHeight)); } catch { return default; }
    }
    private static object NodeInfo(FrameworkElement e)
    {
        var p=e as Panel;var b=e as Border;var c=e as Control;
        var v=ElementCompositionPreview.GetElementVisual(e);
        v.Properties.TryGetVector3("Translation",out var t);
        return new {node=Name(e),id=RuntimeHelpers.GetHashCode(e),bounds=Bounds(e),parent=Parents(e).Take(7).Select(Name),background=BrushText(p?.Background??b?.Background??c?.Background),border=BrushText((e as Grid)?.BorderBrush??b?.BorderBrush??c?.BorderBrush),radius=((e as Grid)?.CornerRadius??b?.CornerRadius??c?.CornerRadius)?.ToString(),thickness=((e as Grid)?.BorderThickness??b?.BorderThickness??c?.BorderThickness)?.ToString(),clip=e.Clip?.GetType().Name,compositionClip=v.Clip?.GetType().Name,opacity=v.Opacity,translation=t.ToString(),desired=e.DesiredSize,slot=Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(e),visible=e.Visibility.ToString(),e.IsHitTestVisible};
    }
    private static void Theme(string theme,bool unified,string material="solid")
    {
        var s=AppServices.Current.LocalState.Current;s.Theme=theme;s.UnifiedBackdropSurface=unified;s.BackdropStyle=material;
        typeof(MainWindow).GetMethod("ApplyCurrentTheme",Flags)!.Invoke(W,null);
    }
    private static async Task Run()
    {
        await W.SplashCompletion.WaitAsync(TimeSpan.FromSeconds(6));await Task.Delay(300);
        Sample(new {phase="host",dpi=Root.XamlRoot.RasterizationScale,highContrast=GlassEnvironment.HighContrast,animations=Motion.Enabled,display=DisplayArea.GetFromWindowId(W.AppWindow.Id,DisplayAreaFallback.Nearest).WorkArea});
        Motion.SetDiagnosticPreference(false);
        var nav=Control<NavigationView>("MainNavView");
        foreach(var theme in new[]{"dark","light"})
        foreach(var unified in new[]{false,true})
        foreach(var width in new[]{1100,600})
        {
            Theme(theme,unified);
            W.AppWindow.Resize(new SizeInt32((int)(width*Root.XamlRoot.RasterizationScale),(int)(760*Root.XamlRoot.RasterizationScale)));
            await Task.Delay(220);
            var stage=Control<Grid>("ContentStageGrid");var grids=Nodes(nav).OfType<Grid>().Where(g=>g.Name=="ContentGrid").ToArray();
            var actual=Parents(stage).OfType<Grid>().FirstOrDefault(g=>g.Name=="ContentGrid");
            var point=actual?.TransformToVisual(Root).TransformPoint(new Point(2,2))??default;
            Sample(new {phase="seam",theme,unified,width,mode=nav.DisplayMode.ToString(),actual=actual is null?null:NodeInfo(actual),allContentGrids=grids.Select(NodeInfo),stage=NodeInfo(stage),covering=Nodes(nav).OfType<FrameworkElement>().Where(e=>Bounds(e).Contains(point)).Select(NodeInfo).ToArray()});
            var expected=OmniDownloader.WinUI.Core.Services.WindowSurfaceSpec.ResolveWorkspaceGeometry(nav.DisplayMode==NavigationViewDisplayMode.Minimal,unified);
            Checks[$"seam-geometry-{theme}-{unified}-{width}"]=actual is not null && Math.Abs(actual.CornerRadius.TopLeft-expected.TopLeftRadius)<.01 && Math.Abs(actual.BorderThickness.Left-expected.LeftBorderThickness)<.01 && Math.Abs(actual.BorderThickness.Top-expected.TopBorderThickness)<.01;
            await Shot($"seam-{theme}-{unified}-{width}");
        }
        Theme("dark",false);W.AppWindow.Resize(new SizeInt32((int)(1100*Root.XamlRoot.RasterizationScale),(int)(760*Root.XamlRoot.RasterizationScale)));await Task.Delay(200);
        Motion.SetDiagnosticPreference(null);
        await Formats();await NavigationAndMenus();await Toggle();await Lists();await Tray();
    }
    private static VideoMetadata Fixture(string suffix="one")=>new()
    {
        Url="https://example.test/refinement/"+suffix,Title="参数卡连续选择 · controlled metadata "+suffix,SiteName="UI regression",DurationText="00:42",
        AvailableVideoFormats=new(){
            new(){FormatId=suffix+"-2160",Width=3840,Height=2160,ResolutionLabel="4K",Fps=60,Ext="mp4",VCodec="hevc",DynamicRange="HDR",ApproximateSize="128 MB"},
            new(){FormatId=suffix+"-1080",Width=1920,Height=1080,ResolutionLabel="1080p",Fps=60,Ext="mp4",VCodec="avc1",ApproximateSize="42 MB"},
            new(){FormatId=suffix+"-720",Width=1280,Height=720,ResolutionLabel="720p",Ext="mp4",ApproximateSize="18 MB"},
            new(){FormatId=suffix+"-8k",Width=7680,Height=4320,ResolutionLabel="8K",Fps=120,Ext="webm",VCodec="av01",DynamicRange="HDR",ApproximateSize="256 MB"}}
    };
    private static async Task Invoke(Button button)
    {
        var peer=FrameworkElementAutomationPeer.FromElement(button)??new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();await Task.Delay(25);
    }
    private static async Task Formats()
    {
        W.Vm.NavigateTo("home");await Task.Delay(180);
        var home=Control<Frame>("ContentFrame").Content;
        var meta=Fixture();typeof(ViewModels.HomeViewModel).GetProperty("CurrentVideoMetadata")!.SetValue(W.Vm.HomeVm,meta);
        home.GetType().GetMethod("ShowVideoOptions",Flags)!.Invoke(home,new object[]{meta});await Task.Delay(200);
        var panel=Nodes((DependencyObject)home).OfType<FormatSelectorPanel>().Single();
        var grid=Nodes(panel).OfType<WrapPanel>().Single(p=>p.Name=="VideoFormatGrid");
        var buttons=grid.Children.OfType<Button>().ToArray();var before=buttons.Select(b=>Bounds(b)).ToArray();
        var surfaces=buttons.Select(b=>Nodes(b).OfType<Border>().FirstOrDefault(x=>x.Name=="TileSurface")).ToArray();
        var slots=buttons.Select(Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot).ToArray();
        double layoutMovement=0;
        var positions=buttons.Select(b=>Nodes(b.Content as DependencyObject??b).OfType<TextBlock>().Select(t=>new {t.Text,bounds=Bounds(t)}).ToArray()).ToArray();
        buttons[0].Focus(FocusState.Keyboard);
        var changedTemplates=0;double movement=0;
        for(var i=0;i<24;i++)
        {
            await Invoke(buttons[i%buttons.Length]);
            for(var j=0;j<buttons.Length;j++)
            {
                var border=Nodes(buttons[j]).OfType<Border>().FirstOrDefault(x=>x.Name=="TileSurface");
                if(!ReferenceEquals(surfaces[j],border)) changedTemplates++;
                var slot=Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(buttons[j]);
                layoutMovement=Math.Max(layoutMovement,Math.Abs(slot.X-slots[j].X)+Math.Abs(slot.Y-slots[j].Y)+Math.Abs(slot.Width-slots[j].Width)+Math.Abs(slot.Height-slots[j].Height));
                var r=Bounds(buttons[j]);movement=Math.Max(movement,Math.Abs(r.X-before[j].X)+Math.Abs(r.Y-before[j].Y)+Math.Abs(r.Width-before[j].Width)+Math.Abs(r.Height-before[j].Height));
            }
        }
        Sample(new {phase="formats",source="controlled metadata through actual HomePage.ShowVideoOptions and button automation provider; real backend parsing is a separate ordinary-build check",changedTemplates,movement,layoutMovement,slots,focus=FocusManager.GetFocusedElement(Root.XamlRoot)?.GetType().Name,positions,after=buttons.Select(NodeInfo),textAfter=buttons.Select(b=>Nodes(b).OfType<TextBlock>().Select(t=>new {t.Text,bounds=Bounds(t)}))});
        Checks["format-layout-stable"]=layoutMovement<.1;Checks["format-template-stable"]=changedTemplates==0;
        Sample(new {phase="format-layout-tree",panel=NodeInfo(panel),grid=NodeInfo(grid),primary=NodeInfo(Nodes(panel).OfType<Button>().Single(b=>b.Name=="PrimaryAction")),containers=Nodes(panel).OfType<FrameworkElement>().Where(e=>e is WrapPanel||e.Name=="VideoOptionsPanel"||e.Name=="FormatOptionsHost").Select(NodeInfo)});
        var usedHeight=buttons.Max(button=>Bounds(button).Bottom)-Bounds(grid).Top;
        Checks["format-grid-no-empty-measure-row"]=grid.ActualHeight-usedHeight<2;
        await Shot("formats-selected");
        var emitted=new List<CreateTaskItem>();panel.SubmitRequested+=(sender,tasks)=>{emitted.AddRange(tasks);sender.SetSubmitting(false);};
        await Invoke(Nodes(panel).OfType<Button>().Single(b=>b.Name=="PrimaryAction"));
        Checks["format-submit-last-selected"]=emitted.Count==1&&emitted[0].SelectedVideoFormatId==meta.AvailableVideoFormats[^1].FormatId;
        var combo=Nodes(panel).OfType<ComboBox>().Single(c=>c.Name=="DownloadTypeCombo");
        foreach(var tag in new[]{"AUDIO_ONLY","VIDEO_ONLY","GIF","VIDEO_WITH_AUDIO"})
        {combo.SelectedItem=combo.Items.OfType<ComboBoxItem>().First(i=>(string?)i.Tag==tag);await Task.Delay(30);}
        await Task.Delay(280);
        var audio=Nodes(panel).OfType<FrameworkElement>().First(e=>e.Name=="AudioOptionsPanel");
        var video=Nodes(panel).OfType<FrameworkElement>().First(e=>e.Name=="VideoOptionsPanel");
        var gif=Nodes(panel).OfType<FrameworkElement>().First(e=>e.Name=="GifHintBar");
        Checks["format-type-latest-after-interruption"]=video.Visibility==Visibility.Visible&&audio.Visibility==Visibility.Collapsed&&gif.Visibility==Visibility.Collapsed;
        W.Vm.NavigateTo("batch");await Task.Delay(60);W.Vm.NavigateTo("home");await Task.Delay(200);
        Checks["format-type-kept-across-cache-unload"]=video.Visibility==Visibility.Visible&&audio.Visibility==Visibility.Collapsed&&gif.Visibility==Visibility.Collapsed;
        var replacement=Fixture("two");typeof(ViewModels.HomeViewModel).GetProperty("CurrentVideoMetadata")!.SetValue(W.Vm.HomeVm,replacement);
        home.GetType().GetMethod("ShowVideoOptions",Flags)!.Invoke(home,new object[]{replacement});await Task.Delay(250);
        var current=Nodes((DependencyObject)home).OfType<FormatSelectorPanel>().Single();
        Checks["second-result-replaces-old-panel"]=!ReferenceEquals(current,panel)&&ReferenceEquals(current.Metadata,replacement);
        await Shot("formats-new-result");
    }
    private static async Task NavigationAndMenus()
    {
        var frame=Control<Frame>("ContentFrame");var timings=new List<double>();
        foreach(var route in new[]{"home","batch","tasks","rules","settings"}){W.Vm.NavigateTo(route);await Task.Delay(160);}
        for(int i=0;i<30;i++)
        {
            var clock=Stopwatch.StartNew();W.Vm.NavigateTo(new[]{"home","batch","tasks","rules","settings"}[i%5]);timings.Add(clock.Elapsed.TotalMilliseconds);await Task.Delay(18);
        }
        await Task.Delay(250);Sample(new {phase="navigation",timings,contentVisible=ElementCompositionPreview.GetElementVisual((UIElement)frame.Content).Opacity});
        var anchor=Control<NavigationViewItem>("NavSettings");var menu=new OmniOptionMenu();var calls=0;
        var second=new[]{new OmniOptionMenuItem("最新菜单",()=>calls++)};
        menu.ShowAt(anchor,new[]{new OmniOptionMenuItem("重开菜单",()=>menu.ShowAt(anchor,second))});await Task.Delay(280);
        var buttons=(IEnumerable<Button>)typeof(OmniOptionMenu).GetField("_itemButtons",Flags)!.GetValue(menu)!;await Invoke(buttons.First());await Task.Delay(350);
        Checks["menu-reentrant-action-keeps-new-menu"]=menu.IsOpen;
        Sample(new {phase="menu-reentrant",state=menu.State.ToString(),calls});
        menu.Dismiss();await Task.Delay(300);
        for(int i=0;i<8;i++){menu.ShowAt(anchor,second);await Task.Delay(24);menu.Dismiss();await Task.Delay(20);}
        menu.ShowAt(anchor,second);await Task.Delay(300);await Shot("menu-interrupted-reopen");menu.Dismiss();await Task.Delay(250);
    }
    private static async Task Toggle()
    {
        W.Vm.NavigateTo("settings");await Task.Delay(250);
        var page=(DependencyObject)Control<Frame>("ContentFrame").Content;
        var card=Nodes(page).OfType<OmniSettingsCard>().First(c=>c.Title.Contains("最近任务"));
        var toggle=Nodes(card).OfType<ToggleSwitch>().Single();
        var originalValue=toggle.IsOn;
        Checks["toggle-real-control-loaded"]=toggle.IsLoaded;
        var knob=Nodes(toggle).OfType<FrameworkElement>().FirstOrDefault(e=>e.Name=="SwitchKnob");
        var scales=new List<float>();
        if(knob is not null)
        {
            var toggleEvents=0;toggle.Toggled+=(_,_)=>toggleEvents++;
            toggle.IsOn=!originalValue;
            var controllerStarted=false;
            for(int i=0;i<35;i++){await Task.Delay(10);var visual=ElementCompositionPreview.GetElementVisual(knob);scales.Add(visual.Scale.X);controllerStarted|=visual.TryGetAnimationController("Scale") is not null;}
            var table=typeof(LivingStatefulControlBehavior).GetField("Adapters",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
            var args=new object?[]{toggle,null};table.GetType().GetMethod("TryGetValue")!.Invoke(table,args);
            var adapter=args[1];var boundKnob=adapter?.GetType().GetField("_knob",Flags)?.GetValue(adapter);
            Sample(new {phase="toggle-binding",controllerStarted,toggleEvents,adapterType=adapter?.GetType().Name,sameKnob=ReferenceEquals(knob,boundKnob),boundKnob=boundKnob is FrameworkElement bound?NodeInfo(bound):null});
            Checks["toggle-animation-controller-started"]=controllerStarted;
            LivingStatefulControlBehavior.ProbeSetHover(toggle,true);await Task.Delay(200);
            Checks["toggle-hover-does-not-change-value"]=toggle.IsOn==!originalValue;
            Motion.SetDiagnosticPreference(false);toggle.IsOn=originalValue;await Task.Delay(30);
            Checks["toggle-reduced-motion-settled"]=Math.Abs(ElementCompositionPreview.GetElementVisual(knob).Scale.X-1)<.01;
            Motion.SetDiagnosticPreference(null);
        }
        Sample(new {phase="toggle",found=knob is not null,scales,toggle.IsLoaded,toggle.IsEnabled,enabled=Motion.Enabled,quality=Motion.QualityLevel.ToString(),note="Visual.Scale getter reports base values, not animated pixels; controller checked after compositor commit; no peak-visibility claim from base values"});
    }
    private static async Task Lists()
    {
        var tasks=Enumerable.Range(0,420).Select(i=>new DownloadTask{Id="refinement-"+i,Title="滚动回收验证 "+i,Status="COMPLETED",CreatedAt=2000000000-i,CollectionId=i<24?"refinement-series":null,CollectionTitle=i<24?"剧集":null,EpisodeIndex=i<24?i+1:0}).ToArray();
        W.Vm.TasksVm.UpdateFromTasks(tasks);W.Vm.NavigateTo("tasks");await Task.Delay(250);
        var group=W.Vm.TasksVm.VisibleEntries.First();W.Vm.TasksVm.ToggleCollectionExpandedCommand.Execute(group);await Task.Delay(150);
        var page=(DependencyObject)Control<Frame>("ContentFrame").Content;var scroll=Nodes(page).OfType<ScrollViewer>().First();
        for(int i=0;i<18;i++){scroll.ChangeView(null,i%2==0?scroll.ScrollableHeight:0,null,true);await Task.Delay(25);}
        Checks["long-list-expansion-model-kept"]=group.IsExpanded;
        Sample(new {phase="long-list",tasks=tasks.Length,realizedRepeaters=Nodes(page).OfType<ItemsRepeater>().Select(r=>new {r.Name,children=VisualTreeHelper.GetChildrenCount(r)})});
        await Shot("tasks-long-list");
    }
    private static async Task Tray()
    {
        var state=AppServices.Current.LocalState.Current;
        var close=state.SavedCloseBehavior;var remember=state.AlwaysRememberCloseBehavior;
        var plays=W.StartupPlayCount;
        try
        {
            state.SavedCloseBehavior="tray";state.AlwaysRememberCloseBehavior=true;
            PostMessage(WinRT.Interop.WindowNative.GetWindowHandle(W),0x10,IntPtr.Zero,IntPtr.Zero);
            await Task.Delay(250);
            Checks["tray-close-route-hides-main"]=!W.AppWindow.IsVisible;
            W.RestoreFromTrayOrActivate();await Task.Delay(300);
            Checks["tray-restore-keeps-window-and-startup-state"]=W.AppWindow.IsVisible&&Root.IsLoaded&&plays==W.StartupPlayCount;
            await Shot("tray-restored");
        }
        finally {state.SavedCloseBehavior=close;state.AlwaysRememberCloseBehavior=remember;AppServices.Current.LocalState.Save();}
    }
    private static async Task Shot(string name)
    {
        File.WriteAllText(Output+"-snapshot-request.json",JsonSerializer.Serialize(new{name,hwnd=WinRT.Interop.WindowNative.GetWindowHandle(W).ToInt64(),pid=Environment.ProcessId}));
        for(int i=0;i<400&&File.Exists(Output+"-snapshot-request.json");i++)await Task.Delay(25);
    }
}
#endif
