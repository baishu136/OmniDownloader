using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using WinRT.Interop;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 共享文件剪贴板通知与跨应用安全文件拖拽辅助（使用非阻塞 WinUI 原生 DragStarting，不在输入事件中进入同步 DoDragDrop 模态循环）
/// </summary>
public static class FileTransferUiHelper
{
    public static IntPtr GetOwnerWindowHandle(AppServices services)
    {
        var owner = services.Dialogs.OwnerWindow;
        return owner is null ? IntPtr.Zero : WindowNative.GetWindowHandle(owner);
    }

    /// <summary>
    /// 使用 WinUI 原生异步 DragDeferral 填充 StorageItems，避免 PointerMoved 中同步 DoDragDrop 引发的 UI 线程卡死。
    /// </summary>
    public static async Task PrepareNativeDragFilesAsync(
        DragStartingEventArgs args,
        IReadOnlyList<DownloadTask> tasks,
        bool isComponentEnabled)
    {
        if (!isComponentEnabled || tasks.Count == 0)
        {
            args.Cancel = true;
            return;
        }

        var resolved = FileTransferPathHelper.ResolveExistingLocalFiles(tasks);
        if (!resolved.HasValidFiles)
        {
            args.Cancel = true;
            return;
        }

        var deferral = args.GetDeferral();
        try
        {
            var items = new List<IStorageItem>(resolved.ValidPaths.Count);
            foreach (var path in resolved.ValidPaths)
            {
                try
                {
                    var file = await StorageFile.GetFileFromPathAsync(path);
                    if (file is not null)
                    {
                        items.Add(file);
                    }
                }
                catch
                {
                }
            }

            if (items.Count == 0)
            {
                args.Cancel = true;
                return;
            }

            args.Data.RequestedOperation = DataPackageOperation.Copy;
            args.Data.SetStorageItems(items, readOnly: true);
        }
        catch
        {
            args.Cancel = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    public static bool CopyTasksFilesWithNotice(AppServices services, IReadOnlyList<DownloadTask> tasks)
    {
        var result = NativeFileTransferService.CopyTaskFilesToClipboard(tasks, GetOwnerWindowHandle(services));
        if (!result.Success)
        {
            var code = ResolveTransferCode(result.ErrorCode, OmniDownloader.WinUI.Core.Services.OmniErrorCode.FileNotFound);
            services.MainVm.Notify(
                OmniDownloader.WinUI.Core.Services.OmniErrorCatalog.Format(
                    code,
                    string.IsNullOrWhiteSpace(result.ErrorMessage) ? "本地文件不存在或已被移动" : result.ErrorMessage),
                InfoBarSeverity.Warning);
            return false;
        }

        if (result.CopiedCount == 1 && result.MissingCount == 0)
        {
            services.MainVm.Notify("已复制文件到剪贴板，可直接粘贴至其他应用", InfoBarSeverity.Success);
        }
        else if (result.MissingCount > 0)
        {
            services.MainVm.Notify("已复制 %d 个文件到剪贴板（另有 %d 个文件已缺失）", InfoBarSeverity.Success, result.CopiedCount, result.MissingCount);
        }
        else
        {
            services.MainVm.Notify("已复制 %d 个文件到剪贴板，可直接粘贴至其他应用", InfoBarSeverity.Success, result.CopiedCount);
        }
        return true;
    }

    public static bool CopyTasksPathsWithNotice(AppServices services, IReadOnlyList<DownloadTask> tasks)
    {
        var result = NativeFileTransferService.CopyTaskFilePathsToClipboard(tasks, GetOwnerWindowHandle(services));
        if (!result.Success)
        {
            var code = ResolveTransferCode(result.ErrorCode, OmniDownloader.WinUI.Core.Services.OmniErrorCode.PathEmpty);
            services.MainVm.Notify(
                OmniDownloader.WinUI.Core.Services.OmniErrorCatalog.Format(
                    code,
                    string.IsNullOrWhiteSpace(result.ErrorMessage) ? "未找到有效的本地文件路径" : result.ErrorMessage),
                InfoBarSeverity.Warning);
            return false;
        }

        if (result.CopiedCount <= 1)
        {
            services.MainVm.Notify("已复制文件路径到剪贴板", InfoBarSeverity.Informational);
        }
        else
        {
            services.MainVm.Notify("已复制 %d 条文件路径到剪贴板", InfoBarSeverity.Informational, result.CopiedCount);
        }
        return true;
    }

    /// <summary>把拖拽/剪贴板子系统的旧字符串码映射为 5xxx 数字码，未知时用调用方兜底码。</summary>
    private static int ResolveTransferCode(string? legacyCode, int fallbackCode)
    {
        var mapped = OmniDownloader.WinUI.Core.Services.OmniErrorCatalog.MapLegacyStringCode(legacyCode);
        return mapped != 0 ? mapped : fallbackCode;
    }
}

/// <summary>
/// 历史拖拽阈值控制器占位（已由 WinUI 原生非阻塞 CanDrag + DragStarting 取代，避免 PointerMoved 中同步 DoDragDrop 卡死 UI）。
/// </summary>
public sealed class OleDragThresholdController
{
    public bool TryArm(FrameworkElement hostElement, PointerRoutedEventArgs e, IReadOnlyList<DownloadTask> tasks) => false;

    public void HandlePointerMoved(object sender, PointerRoutedEventArgs e)
    {
    }

    public void HandlePointerEnded(object sender)
    {
    }

    public void Reset()
    {
    }
}
