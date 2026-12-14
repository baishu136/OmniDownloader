using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.Foundation;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// 原生图片查看器统一数据源项：同时支持在线图文解析结果、本地已完成图片、图集 ZIP 内部条目与服务端流预览
/// </summary>
public sealed class NativeImageEntry
{
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string LocalFilePath { get; init; } = string.Empty;
    public string ZipArchivePath { get; init; } = string.Empty;
    public string ZipEntryName { get; init; } = string.Empty;
    public string RemoteUrl { get; init; } = string.Empty;
    public string TaskId { get; init; } = string.Empty;

    // 仅在线图文解析预览时支持单独保存原图
    public bool AllowDownloadSingle { get; init; }
    public string ImageResourceId { get; init; } = string.Empty;
    public string PostUrl { get; init; } = string.Empty;
    public string Platform { get; init; } = string.Empty;
    public string Author { get; init; } = string.Empty;
    public string ContentId { get; init; } = string.Empty;
}

/// <summary>
/// 统一托管应用内原生视频播放窗口与原生图片查看窗口的创建、清单构造与销毁协调
/// </summary>
public static class MediaWindowCoordinator
{
    public static async Task OpenTaskMediaAsync(
        AppServices services,
        DownloadTask task,
        IReadOnlyList<DownloadTask>? siblingTasks = null,
        Action<string, InfoBarSeverity>? notify = null,
        FrameworkElement? sourceCard = null,
        ImageSource? sourcePreviewImage = null)
    {
        if (task is null || services.IsShuttingDown) return;
        try
        {
            var kind = OmniDomainLogic.ResolveMediaViewKind(task);
            var hasLocalFile = !string.IsNullOrWhiteSpace(task.LocalFilePath) && File.Exists(task.LocalFilePath);
            var videoFirstFrameTask = kind == MediaViewKind.Video && hasLocalFile
                ? TryResolveVideoFirstFrameAsync(task.LocalFilePath!)
                : null;
            var zipEntriesTask = kind == MediaViewKind.ImageArchive && hasLocalFile
                ? Task.Run(() => OmniDomainLogic.ListZipImageEntries(task.LocalFilePath!))
                : null;
            var transitionOrigin = CaptureTransitionOrigin(services, sourceCard, sourcePreviewImage);
            if (transitionOrigin is not null && videoFirstFrameTask is not null &&
                videoFirstFrameTask.IsCompletedSuccessfully &&
                videoFirstFrameTask.Result is { } cachedFirstFrame)
            {
                transitionOrigin = transitionOrigin.WithPreviewImage(cachedFirstFrame);
            }

            if (kind == MediaViewKind.ImageArchive)
            {
                await OpenImageZipTaskAsync(services, task, notify, transitionOrigin, zipEntriesTask);
                return;
            }

            if (kind == MediaViewKind.Image)
            {
                var imageTasks = (siblingTasks ?? Array.Empty<DownloadTask>())
                    .Where(t => t.Status == "COMPLETED" && OmniDomainLogic.ResolveMediaViewKind(t) == MediaViewKind.Image)
                    .ToList();
                if (!imageTasks.Any(t => t.Id == task.Id))
                {
                    imageTasks = new List<DownloadTask> { task };
                }

                var startIdx = Math.Max(0, imageTasks.FindIndex(t => t.Id == task.Id));
                var entries = imageTasks.Select(t => new NativeImageEntry
                {
                    Title = string.IsNullOrWhiteSpace(t.Title) ? services.Loc.T("图片查看") : t.Title,
                    Subtitle = string.IsNullOrWhiteSpace(t.FileSizeText) ? services.Loc.T("本地图片") : t.FileSizeText,
                    LocalFilePath = t.LocalFilePath ?? string.Empty,
                    RemoteUrl = services.ApiClient.BuildAbsoluteUrl($"/api/tasks/{Uri.EscapeDataString(t.Id)}/view"),
                    TaskId = t.Id
                }).ToList();

                OpenImageWindow(services, string.IsNullOrWhiteSpace(task.CollectionTitle) ? task.Title : task.CollectionTitle!, entries, startIdx, transitionOrigin);
                return;
            }

            var playable = (siblingTasks ?? Array.Empty<DownloadTask>())
                .Where(t => t.Status == "COMPLETED" && OmniDomainLogic.ResolveMediaViewKind(t) == kind)
                .ToList();
            if (!playable.Any(t => t.Id == task.Id))
            {
                playable = new List<DownloadTask> { task };
            }

            var mediaIndex = Math.Max(0, playable.FindIndex(t => t.Id == task.Id));
            PlaybackView.Open(services, playable, mediaIndex, transitionOrigin);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("MediaWindowCoordinator", ex);
            notify?.Invoke(services.Loc.T("无法打开原生媒体窗口: %s", services.Loc.TranslateBackendText(ex.Message)), InfoBarSeverity.Error);
        }
    }

    public static Task OpenImagePostAsync(
        AppServices services,
        ImagePost post,
        int startIndex,
        FrameworkElement? sourceCard = null,
        ImageSource? sourcePreviewImage = null)
    {
        if (post is null || post.Resources.Count == 0 || services.IsShuttingDown) return Task.CompletedTask;
        var origin = CaptureTransitionOrigin(services, sourceCard, sourcePreviewImage);
        OpenImagePostCore(services, post, startIndex, origin);
        return Task.CompletedTask;
    }

    public static void OpenImagePost(AppServices services, ImagePost post, int startIndex)
    {
        if (post is null || post.Resources.Count == 0 || services.IsShuttingDown) return;
        OpenImagePostCore(services, post, startIndex, null);
    }

    private static void OpenImagePostCore(
        AppServices services,
        ImagePost post,
        int startIndex,
        WorkspaceTransitionOrigin? transitionOrigin)
    {
        var entries = post.Resources.Select((res, idx) =>
        {
            var dim = res.Width > 0 && res.Height > 0 ? $"{res.Width}×{res.Height}" : string.Empty;
            var tag = services.Loc.T(res.Kind == "UGOIRA" ? "动图封面" : (res.Original ? "原图" : "高清预览"));
            var subtitle = string.IsNullOrWhiteSpace(dim) ? tag : $"{dim} · {tag}";
            return new NativeImageEntry
            {
                Title = string.IsNullOrWhiteSpace(post.Title) ? services.Loc.T("图片 %d", idx + 1) : post.Title,
                Subtitle = subtitle,
                RemoteUrl = services.ApiClient.BuildAbsoluteUrl(string.IsNullOrWhiteSpace(res.PreviewUrl) ? res.Url : res.PreviewUrl),
                AllowDownloadSingle = true,
                ImageResourceId = res.Id,
                PostUrl = post.Url,
                Platform = post.Platform,
                Author = post.Author,
                ContentId = post.ContentId
            };
        }).ToList();

        OpenImageWindow(services, string.IsNullOrWhiteSpace(post.Title) ? services.Loc.T("图片预览") : post.Title, entries, startIndex, transitionOrigin);
    }

    internal readonly record struct CardThumbnailCaptureInfo(
        FrameworkElement? TargetElement,
        Rect? Bounds,
        CornerRadius CornerRadius,
        ImageSource? ImageSource);

    private static WorkspaceTransitionOrigin? CaptureTransitionOrigin(
        AppServices services,
        FrameworkElement? sourceCard,
        ImageSource? previewImage)
    {
        if (sourceCard is null || services.MainWorkspaceHostArea is not { } hostArea)
            return null;
        return WorkspaceTransitionOrigin.TryCapture(sourceCard, hostArea, previewImage);
    }

    private static readonly Dictionary<string, Microsoft.UI.Xaml.Media.Imaging.BitmapImage> s_videoFirstFrameCache = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<ImageSource?> TryResolveVideoFirstFrameAsync(string path)
    {
        if (s_videoFirstFrameCache.TryGetValue(path, out var cached))
        {
            return cached;
        }
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            using var thumb = await file.GetThumbnailAsync(
                Windows.Storage.FileProperties.ThumbnailMode.SingleItem,
                640,
                Windows.Storage.FileProperties.ThumbnailOptions.UseCurrentScale);
            if (thumb is null || thumb.Size == 0) return null;

            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            await bmp.SetSourceAsync(thumb);
            if (s_videoFirstFrameCache.Count >= 16)
            {
                s_videoFirstFrameCache.Clear();
            }
            s_videoFirstFrameCache[path] = bmp;
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static Image? FindLoadedThumbnailImage(DependencyObject? root, int maxDepth = 24)
    {
        if (root is null || maxDepth <= 0) return null;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Image img && img.Source is not null && img.Visibility == Visibility.Visible)
            {
                var visualOpacity = 1f;
                try { visualOpacity = ElementCompositionPreview.GetElementVisual(img).Opacity; }
                catch { }
                if (img.Opacity > 0.05 || visualOpacity > 0.05f)
                {
                    return img;
                }
            }
            var nested = FindLoadedThumbnailImage(child, maxDepth - 1);
            if (nested is not null) return nested;
        }
        return null;
    }

    internal static ImageSource? ExtractLoadedCardThumbnail(DependencyObject? root, int maxDepth = 24)
        => FindLoadedThumbnailImage(root, maxDepth)?.Source;

    internal static CardThumbnailCaptureInfo ExtractLoadedCardThumbnailInfo(
        FrameworkElement? sourceCard,
        FrameworkElement? hostArea,
        ImageSource? fallbackPreviewImage = null)
    {
        var img = FindLoadedThumbnailImage(sourceCard);
        var preview = img?.Source ?? fallbackPreviewImage;
        if (sourceCard is null || hostArea is null || img is null ||
            !img.IsLoaded || !hostArea.IsLoaded)
        {
            return new CardThumbnailCaptureInfo(null, null, new CornerRadius(6), preview);
        }

        FrameworkElement target = img;
        var corner = new CornerRadius(6);
        var cursor = VisualTreeHelper.GetParent(img);
        for (var step = 0; step < 4 && cursor is not null && !ReferenceEquals(cursor, sourceCard); step++)
        {
            if (cursor is Border border &&
                border.IsLoaded &&
                border.ActualWidth >= 16 &&
                border.ActualHeight >= 16 &&
                border.ActualWidth <= sourceCard.ActualWidth * 0.72)
            {
                target = border;
                corner = border.CornerRadius;
                break;
            }
            cursor = VisualTreeHelper.GetParent(cursor);
        }

        if (target.ActualWidth < 12 || target.ActualHeight < 12)
        {
            return new CardThumbnailCaptureInfo(null, null, corner, preview);
        }

        try
        {
            var pt = target.TransformToVisual(hostArea).TransformPoint(new Point(0, 0));
            if (!double.IsNaN(pt.X) && !double.IsNaN(pt.Y))
            {
                return new CardThumbnailCaptureInfo(target, new Rect(pt.X, pt.Y, target.ActualWidth, target.ActualHeight), corner, preview);
            }
        }
        catch { }

        return new CardThumbnailCaptureInfo(null, null, corner, preview);
    }

    private static async Task OpenImageZipTaskAsync(
        AppServices services,
        DownloadTask task,
        Action<string, InfoBarSeverity>? notify,
        WorkspaceTransitionOrigin? transitionOrigin,
        Task<IReadOnlyList<string>>? preloadedZipEntries = null)
    {
        var entries = new List<NativeImageEntry>();

        if (!string.IsNullOrWhiteSpace(task.LocalFilePath) && File.Exists(task.LocalFilePath))
        {
            var names = preloadedZipEntries is not null
                ? await preloadedZipEntries
                : await Task.Run(() => OmniDomainLogic.ListZipImageEntries(task.LocalFilePath));
            foreach (var entryName in names)
            {
                entries.Add(new NativeImageEntry
                {
                    Title = string.IsNullOrWhiteSpace(task.Title) ? Path.GetFileName(entryName) : task.Title,
                    Subtitle = Path.GetFileName(entryName),
                    ZipArchivePath = task.LocalFilePath,
                    ZipEntryName = entryName,
                    TaskId = task.Id
                });
            }
        }
        else
        {
            try
            {
                var remote = await services.ApiClient.GetTaskZipEntriesAsync(task.Id);
                foreach (var entryName in remote.Entries)
                {
                    entries.Add(new NativeImageEntry
                    {
                        Title = string.IsNullOrWhiteSpace(task.Title) ? Path.GetFileName(entryName) : task.Title,
                        Subtitle = Path.GetFileName(entryName),
                        RemoteUrl = services.ApiClient.BuildZipEntryViewUrl(task.Id, entryName),
                        TaskId = task.Id
                    });
                }
            }
            catch (Exception ex)
            {
                notify?.Invoke(services.Loc.T("读取图集压缩包失败: %s", services.Loc.TranslateBackendText(ex.Message)), InfoBarSeverity.Error);
                return;
            }
        }

        if (entries.Count == 0)
        {
            notify?.Invoke(services.Loc.T("压缩包内未找到可直接预览的图片文件，正在改用系统打开"), InfoBarSeverity.Warning);
            if (!string.IsNullOrWhiteSpace(task.LocalFilePath) && File.Exists(task.LocalFilePath))
            {
                NativeShellHelper.OpenWithShell(task.LocalFilePath);
            }
            return;
        }

        OpenImageWindow(services, string.IsNullOrWhiteSpace(task.Title) ? services.Loc.T("图集浏览") : task.Title, entries, 0, transitionOrigin);
    }

    private static void OpenImageWindow(
        AppServices services,
        string windowTitle,
        IReadOnlyList<NativeImageEntry> entries,
        int startIndex,
        WorkspaceTransitionOrigin? transitionOrigin = null)
    {
        var gallery = new NativeImageGalleryView(services, windowTitle, entries, startIndex);
        if (!services.ShowWorkspace(gallery, transitionOrigin)) gallery.Dispose();
    }
}
