using Microsoft.UI.Xaml;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Controls;

public sealed partial class NativeImageViewerWindow : Window
{
    private readonly AppServices _services;
    private readonly NativeImageGalleryView _gallery;
    private BorderlessWindowChromeHelper? _chrome;
    public NativeImageViewerWindow(AppServices services,string title,IReadOnlyList<NativeImageEntry> entries,int startIndex=0)
    {
        _services=services; InitializeComponent(); Title=title;
        _gallery=new NativeImageGalleryView(services,title,entries,startIndex,this,Close);
        ViewerHost.Children.Add(_gallery); services.RegisterSecondaryWindow(this);
        _chrome=NativeShellHelper.ConfigureWindowChrome(this,_gallery.TitleBar,1120,760,Win10ResizeLayer);
        ApplyTheme(); services.MainVm.ThemeAppearanceChanged+=ThemeChanged;
        Closed+=OnClosed;
    }
    private void ThemeChanged(object? sender,(string Theme,bool PureBlack) args)=>ApplyTheme();
    private void ApplyTheme()
    {
        var state=_services.LocalState.Current;
        NativeShellHelper.ApplyThemeAndTitleBarColors(this,state.Theme,state.UsePureBlackDarkMode,state.AccentColor,
            BackdropStyleLogic.NormalizeVisibleStyle(state.BackdropStyle),enableBackdrop:true);
    }
    private void OnClosed(object sender,WindowEventArgs args)
    {
        Closed-=OnClosed; _services.MainVm.ThemeAppearanceChanged-=ThemeChanged;
        _gallery.Dispose(); _chrome?.Dispose(); _chrome=null;
    }
}
