using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace OmniDownloader.WinUI.Controls;

/// <summary>画布底板模式：支持自动棋盘格、强制棋盘格、深色暗房与浅色画布一键循环切换。</summary>
public enum GalleryCanvasBackdropMode
{
    AutoCheckerboard = 0,
    ForceCheckerboard = 1,
    DarkRoom = 2,
    LightCanvas = 3
}

/// <summary>
/// 图集/图片缩略图公共视图模型：同时驱动底部胶片带、主区图集网格概览与右侧协同边栏图集双列卡片。
/// </summary>
public sealed class GalleryThumbItem : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;
    private bool _isSelected;
    private bool _isLoading;

    public int Index { get; init; }
    public string DisplayNumber => $"{Index + 1:00}";
    public string Label { get; init; } = string.Empty;
    public NativeImageEntry Entry { get; init; } = null!;

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (SetField(ref _thumbnail, value))
            {
                OnPropertyChanged(nameof(PlaceholderVisibility));
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetField(ref _isSelected, value))
            {
                OnPropertyChanged(nameof(SelectionBorderThickness));
                OnPropertyChanged(nameof(SelectedBadgeVisibility));
            }
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        set => SetField(ref _isLoading, value);
    }

    public Thickness SelectionBorderThickness => _isSelected ? new Thickness(2) : new Thickness(1);
    public Visibility PlaceholderVisibility => _thumbnail is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SelectedBadgeVisibility => _isSelected ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
