using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

public static partial class NativeShellHelper
{
    private static readonly object FrostedLock = new();
    private static readonly Dictionary<IntPtr, FrostedWindowEntry> ManagedFrostedWindows = new();
    private static readonly ConditionalWeakTable<Grid, Border> FrostedDragVeils = new();
    private static readonly ConditionalWeakTable<Window, FrostedVeilSync> FrostedVeilSyncs = new();

    private sealed class FrostedWindowEntry
    {
        public required WeakReference<Window> WindowRef { get; init; }
        public EffectiveBackdropKind Kind { get; set; }
        public bool IsDark { get; set; }
        public bool IsDragging { get; set; }
    }

    private sealed class FrostedVeilSync
    {
        public int Queued;
    }

    /// <summary>记录当前窗口的玻璃通道类型与明暗状态，供拖拽降级与临时色罩状态查询。</summary>
    internal static void RegisterManagedGlassWindow(Window window, IntPtr hwnd, EffectiveBackdropKind kind, bool isDark)
    {
        if (hwnd == IntPtr.Zero) return;
        var updateVeil = false;
        lock (FrostedLock)
        {
            if (kind is not (EffectiveBackdropKind.Aero or EffectiveBackdropKind.FrostedGlass))
            {
                if (ManagedFrostedWindows.Remove(hwnd, out var removed) && removed.IsDragging)
                {
                    updateVeil = true;
                }
            }
            else if (ManagedFrostedWindows.TryGetValue(hwnd, out var entry))
            {
                if (entry.Kind != kind && entry.IsDragging) updateVeil = true;
                if (entry.IsDragging && entry.IsDark != isDark) updateVeil = true;
                entry.Kind = kind;
                entry.IsDark = isDark;
                if (kind == EffectiveBackdropKind.Aero) entry.IsDragging = false;
            }
            else
            {
                ManagedFrostedWindows[hwnd] = new FrostedWindowEntry
                {
                    WindowRef = new WeakReference<Window>(window),
                    Kind = kind,
                    IsDark = isDark
                };
            }
        }
        if (updateVeil) QueueFrostedDragVeilUpdate(window, hwnd);
    }

    /// <summary>窗口销毁时移除玻璃拖拽状态登记。</summary>
    internal static void UnregisterManagedGlassWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        lock (FrostedLock)
        {
            ManagedFrostedWindows.Remove(hwnd);
        }
    }

    /// <summary>
    /// 计算窗口当前实际应生效的原生 accent：Win10 上磨砂窗口拖拽期间固定使用轻量 BlurBehind（State=3），
    /// 避免后台重绑/主题刷新把重型系统亚克力（State=4）重新写回导致拖拽粘滞。
    /// </summary>
    internal static GhostAccentSpec EffectiveGhostAccent(IntPtr hwnd, GhostAccentSpec desired)
    {
        if (hwnd == IntPtr.Zero || desired.State == 0 || OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return desired;
        lock (FrostedLock)
        {
            if (ManagedFrostedWindows.TryGetValue(hwnd, out var entry) &&
                entry.Kind == EffectiveBackdropKind.FrostedGlass && entry.IsDragging)
            {
                return GhostAccentSpec.Aero;
            }
        }
        return desired;
    }

    /// <summary>在 DwmExtendFrameIntoClientArea 执行后恢复 Win10 DWM 玻璃通道状态。</summary>
    internal static void ReapplyGhostAccentAfterDwm(Window window, IntPtr hwnd, EffectiveBackdropKind kind, bool isDark)
    {
        if (hwnd == IntPtr.Zero) return;
        RegisterManagedGlassWindow(window, hwnd, kind, isDark);

        if (kind == EffectiveBackdropKind.FrostedGlass)
        {
            SetGhostAccent(hwnd, EffectiveGhostAccent(hwnd, GhostAccentSpec.FrostedGlass(isDark)));
        }
        else if (kind == EffectiveBackdropKind.Aero)
        {
            RefreshTransparentComposition(hwnd);
        }
    }

    /// <summary>
    /// 在 Win10 上拖拽或缩放“磨砂（玻璃）”窗口期间，临时切换为轻量的原生 BlurBehind（State=3）并由透明色罩补偿色调，
    /// 拖拽结束后立即恢复原生亚克力（State=4），消除 DWM ACCENT_ENABLE_ACRYLICBLURBEHIND 拖拽掉帧与边缘黑屏。
    /// Native 切换在调用线程同步完成，XAML 色罩更新合并调度到 UI 线程执行，避免在 WndProc 中同步改动视觉树。
    /// </summary>
    internal static void SetWindowDraggingFrostedGlass(Window? window, IntPtr hwnd, bool dragging)
    {
        if (hwnd == IntPtr.Zero || OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;

        var resolvedKind = EffectiveBackdropKind.Solid;
        var resolvedDark = false;
        if (window is not null && AppliedWindowBackdrops.TryGetValue(window, out var state))
        {
            resolvedKind = state.Kind;
            resolvedDark = state.IsDark;
        }

        FrostedWindowEntry? entry;
        lock (FrostedLock)
        {
            ManagedFrostedWindows.TryGetValue(hwnd, out entry);
            if (resolvedKind == EffectiveBackdropKind.Solid && entry is not null)
            {
                resolvedKind = entry.Kind;
                resolvedDark = entry.IsDark;
                if (window is null) entry.WindowRef.TryGetTarget(out window);
            }
        }

        if (resolvedKind == EffectiveBackdropKind.Solid)
        {
            if (HasGhostAccent(hwnd, GhostAccentSpec.FrostedGlass(true)))
            {
                resolvedKind = EffectiveBackdropKind.FrostedGlass;
                resolvedDark = true;
            }
            else if (HasGhostAccent(hwnd, GhostAccentSpec.FrostedGlass(false)))
            {
                resolvedKind = EffectiveBackdropKind.FrostedGlass;
                resolvedDark = false;
            }
        }

        if (resolvedKind != EffectiveBackdropKind.FrostedGlass)
        {
            QueueFrostedDragVeilUpdate(window, hwnd);
            return;
        }

        var changed = false;
        var effectiveDark = resolvedDark;
        lock (FrostedLock)
        {
            if (!ManagedFrostedWindows.TryGetValue(hwnd, out entry))
            {
                if (window is null) return;
                entry = new FrostedWindowEntry
                {
                    WindowRef = new WeakReference<Window>(window),
                    Kind = EffectiveBackdropKind.FrostedGlass,
                    IsDark = resolvedDark
                };
                ManagedFrostedWindows[hwnd] = entry;
            }
            else
            {
                entry.Kind = EffectiveBackdropKind.FrostedGlass;
                entry.IsDark = resolvedDark;
            }

            if (entry.IsDragging != dragging)
            {
                entry.IsDragging = dragging;
                changed = true;
            }
            effectiveDark = entry.IsDark;
        }

        if (changed)
        {
            // 先同步切到轻量 BlurBehind（State=3）或恢复亚克力（State=4），色罩随后在 UI 线程合并更新，保证亮度接近稳态
            try
            {
                SetGhostAccent(hwnd, dragging ? GhostAccentSpec.Aero : GhostAccentSpec.FrostedGlass(effectiveDark));
            }
            catch (Exception error)
            {
                Services.AppServices.WriteCrashLog("FrostedGlass.DragAccent", error);
            }
        }
        QueueFrostedDragVeilUpdate(window, hwnd);
    }

    private static void QueueFrostedDragVeilUpdate(Window? window, IntPtr hwnd)
    {
        if (window is null || hwnd == IntPtr.Zero) return;
        var sync = FrostedVeilSyncs.GetValue(window, _ => new FrostedVeilSync());
        if (Interlocked.Exchange(ref sync.Queued, 1) != 0) return;
        var queue = window.DispatcherQueue;
        if (queue is null)
        {
            Volatile.Write(ref sync.Queued, 0);
            return;
        }
        try
        {
            if (!queue.TryEnqueue(() =>
            {
                Volatile.Write(ref sync.Queued, 0);
                ApplyFrostedDragVeil(window, hwnd);
            }))
            {
                Volatile.Write(ref sync.Queued, 0);
            }
        }
        catch (Exception error)
        {
            Volatile.Write(ref sync.Queued, 0);
            Services.AppServices.WriteCrashLog("FrostedGlass.DragVeilQueue", error);
        }
    }

    private static void ApplyFrostedDragVeil(Window window, IntPtr hwnd)
    {
        try
        {
            if (window.Content is not Grid root) return;
            bool show;
            bool dark;
            lock (FrostedLock)
            {
                if (ManagedFrostedWindows.TryGetValue(hwnd, out var entry) &&
                    entry.Kind == EffectiveBackdropKind.FrostedGlass && entry.IsDragging)
                {
                    show = true;
                    dark = entry.IsDark;
                }
                else
                {
                    show = false;
                    dark = false;
                }
            }

            if (!FrostedDragVeils.TryGetValue(root, out var veil))
            {
                if (!show) return;
                veil = new Border { IsHitTestVisible = false, Opacity = 0, Visibility = Visibility.Visible };
                Grid.SetRowSpan(veil, Math.Max(1, root.RowDefinitions.Count));
                Grid.SetColumnSpan(veil, Math.Max(1, root.ColumnDefinitions.Count));
                root.Children.Insert(0, veil);
                FrostedDragVeils.AddOrUpdate(root, veil);
            }

            if (show)
            {
                var tint = dark
                    ? Color.FromArgb(0x62, 0x18, 0x19, 0x1B)
                    : Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF);
                if (veil.Background is SolidColorBrush brush)
                {
                    if (brush.Color != tint) brush.Color = tint;
                }
                else
                {
                    veil.Background = new SolidColorBrush(tint);
                }
                veil.Opacity = 1;
            }
            else
            {
                veil.Opacity = 0;
            }
        }
        catch (Exception error)
        {
            Services.AppServices.WriteCrashLog("FrostedGlass.DragVeil", error);
        }
    }
}
