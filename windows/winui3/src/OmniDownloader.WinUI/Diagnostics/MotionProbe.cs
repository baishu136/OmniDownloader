#if PERFORMANCE_PROBE
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Diagnostics;

// Diagnostic-only driver of real production controls. No Rendering listener.
internal static class MotionProbe
{
    private static MainWindow _window = null!;
    private static string _output = "";
    private static int _layouts;
    internal static long LocalizationRootTicks;
    internal static long LocalizationApplyTicks;
    private static readonly List<object> Phases = new();
    private static readonly List<object> FeedbackEvents = new();
    private static readonly Dictionary<string,bool> Checks = new();
    private static readonly BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static long Clock() => (long)(Stopwatch.GetTimestamp() * (10000000.0 / Stopwatch.Frequency));
    private static T Control<T>(string name) => (T)typeof(MainWindow).GetField(name, Flags)!.GetValue(_window)!;
    private static DownloadTask Item(int i, double progress = 1) => new()
    { Id = $"motion-{i}", Title = $"Motion workload {i}", Status = i < 30 ? "DOWNLOADING" : "COMPLETED", Progress = progress, CreatedAt = 2000000000 - i };

    public static void Start(string output)
    {
        _output = output;
        NativeShellHelper.InitializeThemeResources(AppServices.Current.LocalState.Current.AccentColor);
        _window = new MainWindow();
        _window.Activate();
        ((FrameworkElement)_window.Content).LayoutUpdated += (_, _) => _layouts++;
        _window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
                File.WriteAllText(output + "-window.json", JsonSerializer.Serialize(new { hwnd = hwnd.ToInt64(), pid = Environment.ProcessId }));
                for (var i = 0; !File.Exists(output + "-capture-ready.json"); i++)
                { if (i > 200) throw new TimeoutException("Frame observer did not become ready"); await Task.Delay(50); }
                await RunAsync();
                File.WriteAllText(output + ".json", JsonSerializer.Serialize(new { label = Environment.GetEnvironmentVariable("OMNI_MOTION_LABEL"), phases = Phases, feedbackEvents=FeedbackEvents,checks=Checks }, new JsonSerializerOptions { WriteIndented = true }));
                _window.Vm.PrepareShutdown();
                File.WriteAllText(output + "-capture-stop", "done");
                await Task.Delay(250);
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(output + ".json", JsonSerializer.Serialize(new { error = ex.ToString(), phases = Phases }));
                File.WriteAllText(output + "-capture-stop", "error");
                Environment.Exit(1);
            }
        });
    }

    private static async Task Phase(string name, int run, Func<Task> action, bool observeQueue = true)
    {
        var delays = new ConcurrentQueue<double>();
        using var stop = new CancellationTokenSource();
        var monitor = observeQueue ? Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var posted = Clock();
                    _window.DispatcherQueue.TryEnqueue(() => delays.Enqueue((Clock() - posted) / 10000.0));
                    await Task.Delay(20, stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }) : Task.CompletedTask;
        var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime.TotalMilliseconds;
        var rootTicks=LocalizationRootTicks;var applyTicks=LocalizationApplyTicks;
        var layout = _layouts; var allocated = GC.GetTotalAllocatedBytes(); var start = Clock();
        await action();
        var end = Clock(); stop.Cancel(); await monitor;
        var values = delays.Order().ToArray(); process.Refresh();
        Phases.Add(new { name, run, start, end, elapsedMs = (end-start)/10000.0,
            cpuMs = process.TotalProcessorTime.TotalMilliseconds-cpu, workingSet = process.WorkingSet64,
            privateBytes = process.PrivateMemorySize64, allocatedBytes = GC.GetTotalAllocatedBytes()-allocated,
            localizationRootMs=(LocalizationRootTicks-rootTicks)*1000.0/Stopwatch.Frequency,
            localizationApplyMs=(LocalizationApplyTicks-applyTicks)*1000.0/Stopwatch.Frequency,
            layoutEvents = _layouts-layout, queueP95Ms = values.Length == 0 ? 0 : values[(int)((values.Length-1)*.95)],
            queueMaxMs = values.LastOrDefault(), queueSamples = values.Length });
    }

    private static T? Descendant<T>(DependencyObject root,Func<T,bool>? predicate=null) where T : DependencyObject
    {
        if (root is T found && (predicate is null || predicate(found))) return found;
        for (var i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            if (Descendant<T>(VisualTreeHelper.GetChild(root,i),predicate) is { } child) return child;
        return null;
    }

    private static async Task RunAsync()
    {
        await Task.Delay(1000);
        foreach (var key in new[] { "tasks", "batch", "rules", "settings", "home" }) { _window.Vm.NavigateTo(key); await Task.Delay(200); }
        var tasks = Enumerable.Range(0,300).Select(i=>Item(i)).ToArray();
        _window.Vm.TasksVm.UpdateFromTasks(tasks); _window.Vm.HomeVm.UpdateRecentTasks(tasks);
        await Phase("idle", 0, ()=>Task.Delay(2000), false);
        for(var run=0;run<6;run++)
        {
            await Phase("navigation",run,async()=>
            { foreach(var key in new[] {"tasks","batch","rules","settings","home","tasks","home","settings","tasks","home"}) { _window.Vm.NavigateTo(key);await Task.Delay(90); } });
            await Phase("pane",run,async()=>
            { var nav=Control<NavigationView>("MainNavView");for(var i=0;i<8;i++){nav.IsPaneOpen=!nav.IsPaneOpen;await Task.Delay(125);}nav.IsPaneOpen=true; });
            await Phase("resize",run,async()=>
            { for(var i=0;i<8;i++){_window.AppWindow.Resize(new Windows.Graphics.SizeInt32(i%2==0?1040:980,720));await Task.Delay(125);} });
            _window.Vm.NavigateTo("tasks"); await Task.Delay(200);
            await Phase("scroll",run,async()=>
            { var scroll=Descendant<ScrollViewer>(_window.ActiveWorkspacePage!);if(scroll is null)throw new Exception("Tasks scroller not realized");for(var i=0;i<10;i++){scroll.ChangeView(null,i%2==0?Math.Min(2400,scroll.ScrollableHeight):0,null,false);await Task.Delay(100);} });
            await Phase("concurrent",run,async()=>
            {
                var handle=typeof(ViewModels.MainViewModel).GetMethod("HandleSsePayload",Flags)!;
                var producer=Task.Run(async()=>{for(var tick=0;tick<70;tick++){for(var i=0;i<20;i++){using var doc=JsonSerializer.SerializeToDocument(new{type="task_update",task=Item(i,tick)});handle.Invoke(_window.Vm,new object[]{doc});}await Task.Delay(15).ConfigureAwait(false);}});
                for(var i=0;i<8;i++){_window.Vm.NavigateTo(i%2==0?"home":"tasks");await Task.Delay(130);}await producer;
            });
            _window.Vm.NavigateTo("home");await Task.Delay(200);
            await Phase("feedback",run,async()=>
            {
                var root=(Grid)_window.Content;
                var surface=new Border {Width=160,Height=48,Background=new SolidColorBrush(Microsoft.UI.Colors.Green),HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom,Margin=new Thickness(24),Visibility=Visibility.Collapsed};
                Grid.SetRow(surface,1);root.Children.Add(surface);
                for(var i=0;i<12;i++){FeedbackEvents.Add(new{time=Clock(),visible=i%2==0,run});NativeShellHelper.FadeSetVisibility(surface,i%2==0,160,4);await Task.Delay(65);}
                NativeShellHelper.FadeSetVisibility(surface,true,160,4);await Task.Delay(250);
                if(surface.Visibility!=Visibility.Visible)throw new Exception("Interrupted fade ended in wrong visibility");
                var button=Descendant<Button>(_window.ActiveWorkspacePage!);
                if(button is not null){foreach(var state in new[]{"PointerOver","Pressed","Normal"}){VisualStateManager.GoToState(button,state,true);await Task.Delay(90);}}
                var flyout=new MenuFlyout();flyout.Items.Add(new MenuFlyoutItem{Text="Motion fixture"});NativeShellHelper.ConfigureFlyout(flyout);if(button is not null){flyout.ShowAt(button);await Task.Delay(200);flyout.Hide();}
                root.Children.Remove(surface);
            });
        }
        var soakSeconds=int.TryParse(Environment.GetEnvironmentVariable("OMNI_MOTION_SOAK_SECONDS"),out var seconds)?seconds:0;
        if(soakSeconds>0)
            await Phase("soak",1,async()=>
            {
                var deadline=Stopwatch.GetTimestamp()+soakSeconds*Stopwatch.Frequency;var i=0;
                while(Stopwatch.GetTimestamp()<deadline){_window.Vm.NavigateTo((i++%3) switch{0=>"tasks",1=>"home",_=>"settings"});await Task.Delay(90);}
            });
        await Task.Delay(500);
        await Phase("idle",1,()=>Task.Delay(2000),false);
        var motionType=typeof(NativeShellHelper).Assembly.GetType("OmniDownloader.WinUI.Helpers.Motion");
        if(motionType is not null)
        {
            var root=(Grid)_window.Content;
            var element=new Border{Width=80,Height=30,Visibility=Visibility.Collapsed};Grid.SetRow(element,1);root.Children.Add(element);
            motionType.GetMethod("SetFeedback")!.Invoke(null,new object[]{element,true});
            NativeShellHelper.FadeSetVisibility(element,true,210,4);await Task.Delay(35);
            NativeShellHelper.FadeSetVisibility(element,false,210);Checks["hideImmediatelyReleasesHitTest"]=!element.IsHitTestVisible;
            await Task.Delay(35);NativeShellHelper.FadeSetVisibility(element,true,210,4);await Task.Delay(300);
            Checks["reverseSettlesVisible"]=element.Visibility==Visibility.Visible&&element.IsHitTestVisible;
            NativeShellHelper.FadeSetVisibility(element,false,210);root.Children.Remove(element);root.Children.Add(element);
            NativeShellHelper.FadeSetVisibility(element,true,210);await Task.Delay(280);
            Checks["unloadCancelsOldCompletion"]=element.Visibility==Visibility.Visible;
            var preference=motionType.GetMethod("SetDiagnosticPreference",BindingFlags.Static|BindingFlags.NonPublic)!;
            NativeShellHelper.FadeSetVisibility(element,false,210);preference.Invoke(null,new object?[]{false});
            Checks["reducedMotionSettlesImmediately"]=element.Visibility==Visibility.Collapsed;
            NativeShellHelper.FadeSetVisibility(element,true,210);
            Checks["reducedMotionShowsImmediately"]=element.Visibility==Visibility.Visible;
            Checks["reducedMotionFeedbackDurationZero"]=element.BackgroundTransition?.Duration==TimeSpan.Zero;
            preference.Invoke(null,new object?[]{null});root.Children.Remove(element);
            await Task.Delay(300);
            Checks["noRemainingCustomAnimations"]=(int)motionType.GetProperty("ActiveAnimationCount",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)! == 0;
            _window.Vm.Notify("Motion notification fixture");await Task.Delay(35);
            _window.Vm.IsNoticeOpen=false;await Task.Delay(35);_window.Vm.Notify("Motion notification replacement");await Task.Delay(250);
            var notice=Control<InfoBar>("GlobalNotice");
            Checks["notificationReversal"]=notice.IsOpen&&notice.Visibility==Visibility.Visible&&_window.Vm.IsNoticeOpen;
            notice.IsOpen=false;await Task.Delay(250);
            Checks["notificationClosePreservesLogic"]=!_window.Vm.IsNoticeOpen&&!notice.IsOpen&&notice.Visibility==Visibility.Collapsed;
            _window.Vm.NavigateTo("home");await Task.Delay(250);
            var home=_window.ActiveWorkspacePage!;
            var metadata=new VideoMetadata{Url="https://example.test/motion",Title="Motion media fixture",AvailableVideoFormats=new(){new FormatOption{FormatId="fixture-1080",Width=1920,Height=1080,ResolutionLabel="1080p",Ext="mp4"}}};
            typeof(ViewModels.HomeViewModel).GetProperty("CurrentVideoMetadata")!.SetValue(_window.Vm.HomeVm,metadata);
            home.GetType().GetMethod("ShowVideoOptions",Flags)!.Invoke(home,new object[]{metadata});await Task.Delay(260);
            Checks["mediaOptionsRender"]=Descendant<Controls.FormatSelectorPanel>((DependencyObject)home) is not null;
            var dialog=new ContentDialog{Title="Motion dialog fixture",Content="Native dialog behavior",CloseButtonText="Close"};
            var showing=AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);await Task.Delay(260);dialog.Hide();await showing;
            Checks["nativeDialogRoundTrip"]=true;
            var episodes=Enumerable.Range(0,5).Select(i=>new DownloadTask{Id="episode-"+i,Title="Episode "+i,Status="COMPLETED",CollectionId="motion-series",CollectionTitle="Motion series",EpisodeIndex=i+1}).ToArray();
            _window.Vm.TasksVm.UpdateFromTasks(episodes);_window.Vm.NavigateTo("tasks");await Task.Delay(250);
            var group=_window.Vm.TasksVm.VisibleEntries.Single();
            _window.Vm.TasksVm.ToggleCollectionExpandedCommand.Execute(group);await Task.Delay(35);
            _window.Vm.TasksVm.ToggleCollectionExpandedCommand.Execute(group);await Task.Delay(35);
            _window.Vm.TasksVm.ToggleCollectionExpandedCommand.Execute(group);await Task.Delay(280);
            var expandedGetter=motionType.GetMethod("GetExpanded")!;
            var details=Descendant<Border>(_window.ActiveWorkspacePage!,border=>(bool)expandedGetter.Invoke(null,new object[]{border})!);
            Checks["disclosureReversal"]=group.IsExpanded&&details is {Visibility:Visibility.Visible,ActualHeight:>0};
            _window.Vm.TasksVm.ToggleCollectionExpandedCommand.Execute(group);await Task.Delay(280);
            Checks["disclosureCollapse"]=!group.IsExpanded&&details?.Visibility==Visibility.Collapsed;
            _window.Vm.NavigateTo("settings");await Task.Delay(250);
            var settings=_window.ActiveWorkspacePage!;
            var themeCombo=(ComboBox)settings.GetType().GetField("ThemeCombo",Flags)!.GetValue(settings)!;
            AppServices.Current.Loc.SetLanguage("en");await Task.Delay(200);
            Checks["localizedComboEnglish"]=((ComboBoxItem)themeCombo.Items[0]).Content?.ToString()==AppServices.Current.Loc.T("跟随系统")&&themeCombo.SelectedIndex>=0;
            AppServices.Current.Loc.SetLanguage("zh-CN");await Task.Delay(200);
            Checks["localizedComboChinese"]=((ComboBoxItem)themeCombo.Items[0]).Content?.ToString()=="跟随系统"&&themeCombo.SelectedIndex>=0;
            var selectionChanges=0;themeCombo.SelectionChanged+=(_,_)=>selectionChanges++;
            _window.Vm.NavigateTo("home");await Task.Delay(250);_window.Vm.NavigateTo("settings");await Task.Delay(250);
            Checks["cachedSettingsAvoidsSelectionReset"]=selectionChanges==0&&themeCombo.SelectedIndex>=0;
            var feedbackGetter=motionType.GetMethod("GetFeedback")!;
            var nativeFeedback=Descendant<Border>((DependencyObject)settings,border=>(bool)feedbackGetter.Invoke(null,new object[]{border})!);
            preference.Invoke(null,new object?[]{false});
            Checks["nativeFeedbackHonorsReducedMotion"]=nativeFeedback is not null&&nativeFeedback.BackgroundTransition?.Duration==TimeSpan.Zero&&VisualStateManager.GetVisualStateGroups(nativeFeedback).SelectMany(g=>g.States).Where(s=>s.Storyboard is not null).SelectMany(s=>s.Storyboard!.Children).OfType<Microsoft.UI.Xaml.Media.Animation.DoubleAnimation>().All(a=>a.Duration.TimeSpan==TimeSpan.Zero);
            preference.Invoke(null,new object?[]{null});
            Checks["nativeFeedbackRestoresMotion"]=nativeFeedback?.BackgroundTransition?.Duration==TimeSpan.FromMilliseconds(Core.Services.MotionProfile.State);
            Checks["localizationPreservesTaskContent"]=group.Title=="Motion series";
            NativeShellHelper.FadeSetVisibility(element,false,210);await Task.Delay(240);
            AppServices.Current.SetWindowVisibility(_window,false);NativeShellHelper.FadeSetVisibility(element,true,210);
            Checks["hiddenWindowSkipsCustomMotion"]=element.Visibility==Visibility.Visible&&(int)motionType.GetProperty("ActiveAnimationCount",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)! == 0;
            AppServices.Current.SetWindowVisibility(_window,true);

            // 验证 Fade 与 Move 独立通道互不覆盖，且连续 100 次 ComboBox 开关后零残留动画
            Motion.Move(element, new Vector3(12f, 0f, 0f), true);
            NativeShellHelper.FadeSetVisibility(element, false, 160, 4);
            await Task.Delay(20);
            NativeShellHelper.FadeSetVisibility(element, true, 160, 4);
            await Task.Delay(260);
            Checks["fadeAndMoveChannelsIndependent"] = element.Visibility == Visibility.Visible && element.IsHitTestVisible && element.Opacity >= 0.99f;

            _window.Vm.NavigateTo("settings");
            await Task.Delay(120);
            for (var i = 0; i < 100; i++)
            {
                themeCombo.IsDropDownOpen = (i & 1) == 0;
                if (i % 10 == 0) await Task.Delay(8);
            }
            themeCombo.IsDropDownOpen = false;
            var settleStart = Stopwatch.GetTimestamp();
            while ((int)motionType.GetProperty("ActiveAnimationCount", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)! != 0
                   && Stopwatch.GetElapsedTime(settleStart).TotalMilliseconds < 1000)
            {
                await Task.Delay(20);
            }
            Checks["combo100CyclesSettled"] = !themeCombo.IsDropDownOpen && themeCombo.SelectedIndex >= 0
                && (int)motionType.GetProperty("ActiveAnimationCount", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)! == 0;

            // 模拟拖拽/最小化/恢复后动画仍可用且无泄漏
            Motion.SetWindowDragging(_window, true);
            Motion.SetWindowDragging(_window, false);
            if (_window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter op)
            {
                op.Minimize();
                await Task.Delay(80);
                op.Restore();
                await Task.Delay(120);
            }
            Checks["dragAndMinimizeRestoreKeepsMotion"] = Motion.Enabled == new Windows.UI.ViewManagement.UISettings().AnimationsEnabled
                && (int)motionType.GetProperty("ActiveAnimationCount", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)! == 0;
            if(Checks.Values.Any(v=>!v))throw new Exception("Motion regression: "+JsonSerializer.Serialize(Checks));
        }
    }
}
#endif
