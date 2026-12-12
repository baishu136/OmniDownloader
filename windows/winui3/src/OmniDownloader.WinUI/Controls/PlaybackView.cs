using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.Graphics;

namespace OmniDownloader.WinUI.Controls;

internal sealed partial class PlaybackView : UserControl, IDisposable
{
    static PlaybackView? active;
    readonly IReadOnlyList<DownloadTask> items;
    readonly AppServices services;
    readonly MpvEngine engine;
    readonly Grid root=new();
    readonly TextBlock title=new(){FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis};
    readonly TextBlock artist=new(){Opacity=.7};
    readonly TextBlock clock=new(){FontFamily=new FontFamily("Consolas"),FontSize=12,VerticalAlignment=VerticalAlignment.Center};
    readonly Slider seek=new(){Maximum=1,MinWidth=100};
    readonly Image cover=new(){Stretch=Stretch.UniformToFill};
    readonly SemanticPlayPauseIcon play=new(),miniPlay=new();
    readonly Button miniTitle=new(){MaxWidth=230};
    readonly bool audio;
    readonly MenuFlyout playlist=new();
    readonly MenuFlyout tracks=new();
    Window? popup;
    int index;
    bool paused,updating,loop,disposed;
    double position,duration;
    internal bool BackgroundAudio => audio && !disposed && popup==null;
    internal static void Open(AppServices services,IReadOnlyList<DownloadTask> items,int index)
    {
        active?.Close();
        var view=new PlaybackView(services,items,index);
        active=view;
        if(!services.ShowWorkspace(view))view.Dispose();
    }
    internal static async Task ReleaseAsync(IEnumerable<string?> paths)
    {
        if(active is not {} view || !view.items.Any(t=>paths.Contains(t.LocalFilePath,StringComparer.OrdinalIgnoreCase)))return;
        view.Close();
        await view.engine.Completion;
    }
    internal static void Stop() => active?.Dispose();
    static Button Btn(object content,Action click)
    {
        var b=new Button{Content=content,Padding=new Thickness(8),MinWidth=32,VerticalAlignment=VerticalAlignment.Center};
        Motion.SetPressFeedback(b,true);
        b.Click+=(_,_)=>click();
        return b;
    }
    static StackPanel Row(params UIElement[] children)
    {
        var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6,HorizontalAlignment=HorizontalAlignment.Center};
        foreach(var child in children)row.Children.Add(child);
        return row;
    }
    static void Menu(MenuFlyout menu,string label,Action action)
    {
        var option=new MenuFlyoutItem{Text=label};
        option.Click+=(_,_)=>action();
        menu.Items.Add(option);
    }
    PlaybackView(AppServices services,IReadOnlyList<DownloadTask> items,int start)
    {
        this.services=services;this.items=items;index=start;
        audio=OmniDomainLogic.ResolveMediaViewKind(items[index])==MediaViewKind.Audio;
        Content=root;
        root.Background=(Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"];
        var top=Row(Btn(new SemanticExportIcon(),Popout),Btn(new SemanticInlineInputActionIcon{HasInput=true},Close));
        top.HorizontalAlignment=HorizontalAlignment.Right;top.VerticalAlignment=VerticalAlignment.Top;top.Margin=new Thickness(8);
        for(int i=0;i<items.Count;i++){int n=i;Menu(playlist,items[i].Title,()=>Load(n));}
        var list=Btn(new SemanticMoreIcon(),()=>{});list.Flyout=playlist;
        var volume=new Slider{Minimum=0,Maximum=150,Value=100,Width=150};
        var speed=new Slider{Minimum=.25,Maximum=3,StepFrequency=.25,Value=1,Width=150};
        var options=Btn("1×",()=>{});
        var panel=new StackPanel();panel.Children.Add(volume);panel.Children.Add(speed);
        options.Flyout=new Flyout{Content=panel};
        var toggle=Btn(play,Toggle);toggle.Width=toggle.Height=44;toggle.CornerRadius=new CornerRadius(22);
        var repeat=Btn(new SemanticRefreshIcon(),()=>{loop=!loop;Repeat();});
        var prev=Btn(new SemanticSkipTrackIcon{IsNext=false},()=>Step(-1));
        var next=Btn(new SemanticSkipTrackIcon(),()=>Step(1));
        var card=new StackPanel{Width=332,Spacing=10,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
        var art=new Grid{Width=200,Height=200,CornerRadius=new CornerRadius(22),Background=(Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"]};
        art.Children.Add(new FontIcon{Glyph="\uE8D6",FontSize=56});art.Children.Add(cover);
        title.HorizontalAlignment=artist.HorizontalAlignment=HorizontalAlignment.Center;
        foreach(var control in new UIElement[]{art,title,artist,seek,clock,Row(repeat,prev,toggle,next,options),list})card.Children.Add(control);
        list.HorizontalAlignment=HorizontalAlignment.Right;
        root.Children.Add(card);
        root.Children.Add(top);
        engine=new MpvEngine(DispatcherQueue,audio);
        engine.Changed+=Changed;
        seek.ValueChanged+=(_,e)=>{if(!updating)engine.Set("time-pos",e.NewValue);};
        volume.ValueChanged+=(_,e)=>engine.Set("volume",e.NewValue);
        speed.ValueChanged+=(_,e)=>{engine.Set("speed",e.NewValue);options.Content=$"{e.NewValue:0.##}×";};
        Loaded+=FirstLoad;
    }
    void FirstLoad(object sender,RoutedEventArgs args){Loaded-=FirstLoad;Load(index);}
    void Repeat()=>engine.Command("set","loop-file",loop?"inf":"no");
    void Toggle(){if(duration>0 && position>=duration-.15)engine.Set("time-pos",0);engine.Command("set","pause",paused?"no":"yes");}
    void Step(int delta)=>Load((index+items.Count+delta)%items.Count);
    async void Load(int n)
    {
        try
        {
            index=n;
            var item=items[n];
            title.Text=item.Title;artist.Text=item.Author;miniTitle.Content=item.Title;
            cover.Source=null;position=duration=0;
            engine.Command("loadfile",File.Exists(item.LocalFilePath)?item.LocalFilePath!:services.ApiClient.BuildAbsoluteUrl($"/api/tasks/{Uri.EscapeDataString(item.Id)}/view"),"replace");
            engine.Command("set","pause","no");
            if(audio)
            {
                var bitmap=await NativeShellHelper.LoadImageAsync(item.ThumbnailUrl,400,taskId:item.Id);
                if(!disposed && index==n)cover.Source=bitmap;
            }
        }
        catch(Exception ex){AppServices.WriteCrashLog("Playback.Load",ex);}
    }
    static string Time(double value)=>TimeSpan.FromSeconds(Math.Clamp(value,0,359999)).ToString(value>=3600?@"hh\:mm\:ss":@"mm\:ss");
    void Changed(string key,double value)
    {
        if(disposed)return;
        switch(key)
        {
            case "time-pos":position=value;break;
            case "duration":duration=value;break;
            case "pause":paused=value!=0;play.IsPlaying=miniPlay.IsPlaying=!paused;return;
            case "eof-reached":if(value==1&&!loop&&index+1<items.Count)Step(1);return;
            case "error":services.MainVm.Notify(services.Loc.T("播放失败"),InfoBarSeverity.Error);return;
            default:return;
        }
        updating=true;
        seek.Maximum=Math.Max(1,duration);seek.Value=Math.Clamp(position,0,seek.Maximum);
        updating=false;
        clock.Text=Time(position)+" / "+Time(duration);
    }
    internal FrameworkElement Mini()
    {
        var row=Row(miniTitle,Btn(miniPlay,Toggle),Btn(new SemanticSkipTrackIcon(),()=>Step(1)),Btn(new SemanticInlineInputActionIcon{HasInput=true},Close));
        miniTitle.Click+=Return;
        return new Border{Child=row,CornerRadius=new CornerRadius(16),Padding=new Thickness(8),Background=(Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"]};
    }
    void Return(object sender,RoutedEventArgs args)
    {
        miniTitle.Click-=Return;
        if(miniTitle.Parent is StackPanel row)row.Children.Clear();
        services.SetMiniPlayback(null);services.ShowWorkspace(this);
    }
    void Popout()
    {
        if(popup!=null)return;
        popup=new Window{Title=title.Text,SystemBackdrop=new MicaBackdrop()};
        services.RegisterSecondaryWindow(popup);
        services.DetachPlayback(this);
        popup.Content=this;root.Background=null;
        popup.AppWindow.Resize(audio?new SizeInt32(400,520):new SizeInt32(1040,680));
        popup.Closed+=(_,_)=>Dispose();popup.Activate();
    }
    void Close()
    {
        if(disposed)return;
        services.DetachPlayback(this);services.SetMiniPlayback(null);
        popup?.Close();Dispose();
    }
    public void Dispose()
    {
        if(disposed)return;
        disposed=true;
        if(active==this)active=null;
        engine.Changed-=Changed;engine.Dispose();
    }
}
