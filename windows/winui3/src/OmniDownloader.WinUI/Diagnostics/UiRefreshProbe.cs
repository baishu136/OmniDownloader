#if PERFORMANCE_PROBE
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.Foundation;
using Windows.Graphics;

namespace OmniDownloader.WinUI.Diagnostics;

internal static class UiRefreshProbe
{
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly Dictionary<string, bool> Checks = new();
    private static readonly List<object> Samples = new();
    private static MainWindow _window = null!;
    private static Window? _owner;
    private static string _output = "", _log = "";
    private static long _logLength;
    private static ScreenPoint _cursor;
    private static Window? _pointerWindow;
    private static ScreenPoint _pointerTarget;
    private static FrameworkElement Root => (FrameworkElement)_window.Content;
    private static Grid PageHost => (Grid)Root.FindName("PageCacheHost");
    private static Page CurrentPage => _window.ActiveWorkspacePage!;
    private static AppServices Services => AppServices.Current;

    internal static void Start(string output)
    {
        _output = output;
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var stateDir = Environment.GetEnvironmentVariable("OMNI_STATE_DIR");
        if (string.IsNullOrWhiteSpace(stateDir)) throw new InvalidOperationException("Probe requires an isolated OMNI_STATE_DIR.");
        _log = Path.Combine(stateDir, "winui_crash.log");
        _logLength = File.Exists(_log) ? new FileInfo(_log).Length : 0;
        GetCursorPos(out _cursor);
        var state = Services.LocalState.Current;
        state.HasCompletedOnboarding = true; state.IsMiniMode = false;
        state.AutoCheckAppUpdates = false; state.AutoUpdateEngine = false;
        state.SavedCloseBehavior = "exit"; state.AlwaysRememberCloseBehavior = true;
        NativeShellHelper.InitializeThemeResources(state.AccentColor);
        _window = new MainWindow();
        _window.Activate();
        _window.DispatcherQueue.TryEnqueue(async () =>
        {
            string? error = null;
            try { await Run(); }
            catch (Exception ex) { error = ex.ToString(); }
            finally
            {
                _owner?.Close();
                Motion.SetDiagnosticPreference(null);
                SetCursorPos(_cursor.X, _cursor.Y);
            }
            Checks["no-new-crash-log"] = (File.Exists(_log) ? new FileInfo(_log).Length : 0) == _logLength;
            File.WriteAllText(_output + ".json", JsonSerializer.Serialize(new { error, checks = Checks, samples = Samples }, new JsonSerializerOptions { WriteIndented = true }));
            _window.Vm.PrepareShutdown();
            await Task.Delay(150);
            Environment.Exit(error is null && Checks.Values.All(x => x) ? 0 : 2);
        });
    }

    private static async Task Run()
    {
        await _window.SplashCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(600);
        Checks["startup-completed"] = _window.SplashCompletion.IsCompletedSuccessfully && _window.SplashRemoved;
        Checks["startup-hit-test-restored"] = ((FrameworkElement)Root.FindName("ShellContent")).IsHitTestVisible;
        Samples.Add(new { phase = "system", highContrast = GlassEnvironment.HighContrast, motion = Motion.Enabled, quality = Motion.QualityLevel.ToString() });
        Samples.Add(Resources("initial"));
        await Navigation();
        await InputAndNavigationPointer();
        await Menus();
        await WindowStress();
        Samples.Add(Resources("final"));
        await Shot("main-final", _window);
    }

    private static async Task Navigation()
    {
        var routes = new[] { "home", "batch", "tasks", "rules", "settings" };
        var cached = new Dictionary<string, object>();
        foreach (var route in routes) { _window.Vm.NavigateTo(route); await Task.Delay(70); cached[route] = CurrentPage; }
        var clock = Stopwatch.StartNew();
        var opacity = true; var identities = true; var backstack = true;
        for (var i = 0; i < 100; i++)
        {
            var route = routes[i % routes.Length];
            _window.Vm.NavigateTo(route);
            // 景深接管从 0.15 起手并在 100ms 内到达 1.0，此处只断言切页瞬间不出现全黑帧
            opacity &= ElementCompositionPreview.GetElementVisual((UIElement)CurrentPage).Opacity >= .14f;
            identities &= ReferenceEquals(cached[route], CurrentPage);
            // 退场页在 ≤95ms 接管窗口内仍 Visible 但不可命中，这里只统计活跃页
            backstack &= PageHost.Children.OfType<Page>().Count(p => p.Visibility == Visibility.Visible && p.IsHitTestVisible) == 1;
        }
        Samples.Add(new { phase = "rapid-navigation", count = 100, elapsedMs = clock.Elapsed.TotalMilliseconds });
        Checks["navigation-readable-immediately"] = opacity;
        Checks["navigation-cached-identity"] = identities;
        Checks["navigation-backstack-empty"] = backstack;
        await Task.Delay(400);
        var page = (FrameworkElement)CurrentPage;
        var visual = ElementCompositionPreview.GetElementVisual(page);
        visual.Properties.TryGetVector3("Translation", out var translation);
        Checks["navigation-final-settled"] = visual.Opacity >= .999f && Vector3.Distance(translation, Vector3.Zero) < .01f;
        var outgoing = Root.FindName("OutgoingPageHost") as ContentPresenter;
        Checks["navigation-no-outgoing-content"] = outgoing is null || outgoing.Content is null && outgoing.Visibility == Visibility.Collapsed;
        Checks["navigation-root-responsive"] = page.IsLoaded && page.ActualWidth > 100 && page.ActualHeight > 100;
        Motion.SetDiagnosticPreference(false);
        try
        {
            _window.Vm.NavigateTo("home");
            var reduced = ElementCompositionPreview.GetElementVisual((UIElement)CurrentPage);
            reduced.Properties.TryGetVector3("Translation", out var t);
            Checks["reduced-motion-immediate"] = reduced.Opacity >= .999f && t.Length() < .01f;
        }
        finally { Motion.SetDiagnosticPreference(null); }
        await Shot("rapid-navigation", _window);
    }

    private static async Task InputAndNavigationPointer()
    {
        _window.Vm.NavigateTo("home");
        _window.Activate(); SetForegroundWindow(Handle(_window));
        await Task.Delay(300);
        var box = Find<TextBox>(CurrentPage, x => x.IsEnabled && x.ActualWidth > 100)!;
        Checks["input-found"] = box is not null;
        if (box is null) return;
        MovePointer(_window, Root, new Point(Root.ActualWidth / 2, 20));
        await Task.Delay(200);
        var entered = 0; var moved = 0;
        Microsoft.UI.Xaml.Input.PointerEventHandler enter = (_, _) => entered++;
        Microsoft.UI.Xaml.Input.PointerEventHandler move = (_, _) => moved++;
        box.AddHandler(UIElement.PointerEnteredEvent, enter, true);
        box.AddHandler(UIElement.PointerMovedEvent, move, true);
        try { MovePointer(_window, box); await Task.Delay(320); }
        finally { box.RemoveHandler(UIElement.PointerEnteredEvent, enter); box.RemoveHandler(UIElement.PointerMovedEvent, move); }
        var highlight = Find<Border>(box, x => x.Name == "InputInnerHighlight");
        var ring = Find<Border>(box, x => x.Name == "StaticFocusBorder");
        var hover = LivingInputBehavior.ProbeInspect(box);
        Checks["input-real-pointer-entered"] = entered > 0;
        Checks["input-uniform-highlight"] = highlight?.Background is SolidColorBrush && highlight.ActualWidth > box.ActualWidth - 12 &&
            (GlassEnvironment.HighContrast ? hover.HaloOpacity < .01f : hover.HaloOpacity > .99f);
        Samples.Add(new { phase = "input-hover", entered, moved, snapshot = InputSnapshot(box, highlight, ring), native = PointerSnapshot("input-hover") });
        await Shot("input-hover", _window);
        MouseClick(); await Task.Delay(330);
        var focus = LivingInputBehavior.ProbeInspect(box);
        var ink = (ring?.BorderBrush as SolidColorBrush)?.Color;
        Checks["input-real-focus"] = box.FocusState != FocusState.Unfocused;
        Checks["input-full-focus-ring"] = ring is not null && ElementCompositionPreview.GetElementVisual(ring).Opacity > .99f &&
            ring.BorderThickness == new Thickness(GlassEnvironment.HighContrast ? 2 : 1.5);
        Checks["input-focus-ink"] = ink is { } color && (GlassEnvironment.HighContrast ? color == GlassEnvironment.Foreground : color.R == 255 && color.G == 255 && color.B == 255);
        Checks["input-native-caret-no-extra-effects"] = !focus.RippleAnimating && !focus.CaretAnimating && !focus.UnderlineVisible && focus.LastCaretInfo.Contains("native-caret") &&
            Find<FrameworkElement>(box, e => e.Name is "InputHalo" or "InputRipple" or "FocusUnderline" or "CustomCaret") is null;
        Samples.Add(new { phase = "input-focus", snapshot = InputSnapshot(box, highlight, ring), native = PointerSnapshot("input-focus") });
        await Shot("input-focused", _window);

        var batch = (NavigationViewItem)Root.FindName("NavBatch");
        var navEntered = 0; var navMoved = 0;
        Microsoft.UI.Xaml.Input.PointerEventHandler navEnter = (_, _) => navEntered++;
        Microsoft.UI.Xaml.Input.PointerEventHandler navMove = (_, _) => navMoved++;
        batch.AddHandler(UIElement.PointerEnteredEvent, navEnter, true);
        batch.AddHandler(UIElement.PointerMovedEvent, navMove, true);
        try { MovePointer(_window, batch); await Task.Delay(330); }
        finally { batch.RemoveHandler(UIElement.PointerEnteredEvent, navEnter); batch.RemoveHandler(UIElement.PointerMovedEvent, navMove); }
        var spread = NavSurface(batch);
        Checks["nav-real-pointer-entered"] = navEntered > 0;
        Checks["nav-hover-stable-95-percent"] = spread is not null && Math.Abs(spread.Scale.X - .95f) < .015f && Math.Abs(spread.Scale.Y - .95f) < .015f && spread.Opacity > .99f;
        Samples.Add(new { phase = "nav-hover", navEntered, navMoved, scale = spread?.Scale.ToString(), opacity = spread?.Opacity, native = PointerSnapshot("nav-hover") });
        await Shot("navigation-hover", _window);
        MovePointer(_window, Root, new Point(Root.ActualWidth / 2, 20));
        await Task.Delay(140);
        Checks["nav-exit-cleared"] = NavSurface(batch)?.Opacity < .01f;
        MovePointer(_window, batch); await Task.Delay(280); MouseClick(); await Task.Delay(320);
        spread = NavSurface(batch);
        Checks["nav-real-click-selected"] = batch.IsSelected && spread is not null && Math.Abs(spread.Scale.X - 1) < .01f && spread.Opacity > .99f;
        await Shot("navigation-selected", _window);
    }

    private static object InputSnapshot(TextBox box, Border? highlight, Border? ring)
    {
        var s = LivingInputBehavior.ProbeInspect(box);
        var expectedInk = WindowMaterialPalette.ResolveThemeBrush(box, "TextControlBorderBrushFocused");
        return new { s.HasHalo, s.HaloVisible, s.HaloOpacity, s.RippleAnimating, s.CaretAnimating, s.UnderlineVisible, s.LastCaretInfo,
            focus = box.FocusState.ToString(), highlightBrush = highlight?.Background?.GetType().FullName,
            focusBrushType = ring?.BorderBrush?.GetType().FullName, expectedFocusBrushType = expectedInk?.GetType().FullName,
            sameFocusBrush = ReferenceEquals(ring?.BorderBrush, expectedInk),
            focusBrush = (ring?.BorderBrush as SolidColorBrush)?.Color.ToString(),
            expectedFocusColor = (expectedInk as SolidColorBrush)?.Color.ToString(), stroke = ring?.BorderThickness.ToString() };
    }

    private static Visual? NavSurface(Control control)
    {
        var table = typeof(Motion).GetField("NavHoverSpreadStates", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        object?[] args = { control, null };
        if (!(bool)table.GetType().GetMethod("TryGetValue")!.Invoke(table, args)!) return null;
        var surface = args[1]!.GetType().GetField("_spreadSurface", Private)!.GetValue(args[1]) as UIElement;
        return surface is null ? null : ElementCompositionPreview.GetElementVisual(surface);
    }

    private static async Task Menus()
    {
        var canvas = new Canvas();
        var root = new Grid(); root.Children.Add(canvas);
        _owner = new Window { Content = root, Title = "Omni isolated popup verification" };
        _owner.AppWindow.Resize(new SizeInt32(1120, 820));
        NativeShellHelper.ApplyThemeAndTitleBarColors(_owner, Services.LocalState.Current.Theme, Services.LocalState.Current.UsePureBlackDarkMode,
            Services.LocalState.Current.AccentColor, Services.LocalState.Current.BackdropStyle, enableBackdrop: true);
        _owner.Activate();
        await Task.Delay(350);
        for (var i = 0; i < 4; i++)
        {
            var combo = new ComboBox { Width = 190, Height = 36, SelectedIndex = 0, ItemsSource = Enumerable.Range(1, 8).Select(n => "菜单选项 " + n).ToArray() };
            Canvas.SetLeft(combo, i % 2 == 0 ? 12 : Math.Max(12, root.ActualWidth - 202));
            Canvas.SetTop(combo, i < 2 ? 12 : Math.Max(12, root.ActualHeight - 48));
            canvas.Children.Add(combo);
            await Task.Delay(100);
            combo.IsDropDownOpen = true;
            await Task.Delay(420);
            var popup = VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).FirstOrDefault(p => p.IsOpen);
            var border = popup?.Child is { } child ? Find<Border>(child, b => b.Name == "PopupBorder") : null;
            Checks["menu-open-" + i] = border is { ActualHeight: > 1, ActualWidth: > 1 };
            if (border is not null)
            {
                var anchor = combo.TransformToVisual(root).TransformBounds(new Rect(0, 0, combo.ActualWidth, combo.ActualHeight));
                var bounds = border.TransformToVisual(root).TransformBounds(new Rect(0, 0, border.ActualWidth, border.ActualHeight));
                var area = Viewport(_owner, root);
                var overlap = Math.Max(0, Math.Min(anchor.Right, bounds.Right) - Math.Max(anchor.Left, bounds.Left)) * Math.Max(0, Math.Min(anchor.Bottom, bounds.Bottom) - Math.Max(anchor.Top, bounds.Top));
                var brush = WindowMaterialPalette.ResolveThemeBrush(root, "ComboBoxDropDownBackground");
                Checks["menu-no-trigger-overlap-" + i] = overlap < .5;
                Checks["menu-within-root-and-workarea-" + i] = bounds.Left >= area.Left - .5 && bounds.Top >= area.Top - .5 && bounds.Right <= area.Right + .5 && bounds.Bottom <= area.Bottom + .5;
                // 树内弹窗使用专属 AcrylicBrush（FallbackColor 与资源纯色一致），
                // 窗口化弹窗使用半透明 Tint 面板叠加 DesktopAcrylicBackdrop，允许 alpha < 255。
                var ownerColorMatches = WindowMaterialPalette.TryGetBrushColor(brush, out var ownerColor)
                    && WindowMaterialPalette.TryGetBrushColor(border.Background, out var surfaceColor)
                    && (surfaceColor == ownerColor || surfaceColor.A < 255);
                Checks["menu-owner-material-brush-" + i] = GlassEnvironment.HighContrast
                    ? border.Background is SolidColorBrush b && b.Color == GlassEnvironment.Background
                    : ownerColorMatches;
                Checks["menu-outline-" + i] = border.BorderThickness == new Thickness(1);
                Samples.Add(new { phase = "popup", corner = i, anchor, bounds, area, overlap, sameBrush = ReferenceEquals(border.Background, brush), color = (border.Background as SolidColorBrush)?.Color.ToString() });
                await Shot("popup-corner-" + i, _owner);
            }
            combo.IsDropDownOpen = false; await Task.Delay(80);
            canvas.Children.Remove(combo);
        }
        _owner.Close(); _owner = null;
        _window.Activate();
    }

    private static async Task WindowStress()
    {
        var backend = Services.BackendManager;
        var managedField = backend.GetType().GetField("_managedProcess", Private)!;
        var managed = managedField.GetValue(backend);
        var presenter = (OverlappedPresenter)_window.AppWindow.Presenter;
        var geometry = _window.AppWindow.Size;
        for (var i = 0; i < 20; i++)
        {
            presenter.Minimize(); await Task.Delay(55);
            presenter.Restore(); _window.AppWindow.Show(); await Task.Delay(75);
            _window.AppWindow.Hide(); await Task.Delay(55);
            _window.AppWindow.Show(); _window.Activate(); await Task.Delay(75);
            Checks["window-restored-" + i] = _window.AppWindow.IsVisible && presenter.State == OverlappedPresenterState.Restored &&
                _window.AppWindow.Size.Width == geometry.Width && _window.AppWindow.Size.Height == geometry.Height;
        }
        await Task.Delay(250);
        Checks["window-backend-reused"] = ReferenceEquals(backend, Services.BackendManager) && ReferenceEquals(managed, managedField.GetValue(backend));
        Checks["window-no-startup-reentry"] = _window.SplashRemoved && Root.IsHitTestVisible && ElementCompositionPreview.GetElementVisual(Root).Opacity > .99f;
        Checks["window-still-connected"] = _window.Vm.IsBackendConnected;
    }

    private static Rect Viewport(Window window, FrameworkElement root)
    {
        var origin = new ScreenPoint(); ClientToScreen(Handle(window), ref origin);
        var work = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var s = root.XamlRoot.RasterizationScale;
        var left = Math.Max(0, (work.X - origin.X) / s); var top = Math.Max(0, (work.Y - origin.Y) / s);
        var right = Math.Min(root.ActualWidth, (work.X + work.Width - origin.X) / s); var bottom = Math.Min(root.ActualHeight, (work.Y + work.Height - origin.Y) / s);
        return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private static T? Find<T>(DependencyObject root, Func<T, bool> match) where T : DependencyObject
    {
        if (root is T found && match(found)) return found;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (Find(VisualTreeHelper.GetChild(root, i), match) is { } child) return child;
        return null;
    }

    private static object Resources(string phase)
    {
        using var p = Process.GetCurrentProcess(); p.Refresh();
        return new { phase, p.HandleCount, p.WorkingSet64, p.PrivateMemorySize64, managedBytes = GC.GetTotalMemory(false), activeAnimations = Motion.ActiveAnimationCount };
    }

    private static async Task Shot(string name, Window window)
    {
        var request = _output + "-snapshot-request.json";
        File.WriteAllText(request, JsonSerializer.Serialize(new { name, hwnd = Handle(window).ToInt64(), pid = Environment.ProcessId }));
        for (var n = 0; n < 300 && File.Exists(request); n++) await Task.Delay(30);
        Checks["captured-" + name] = !File.Exists(request);
    }

    private static IntPtr Handle(Window w) => WinRT.Interop.WindowNative.GetWindowHandle(w);
    private static void MovePointer(Window window, FrameworkElement target, Point? local = null)
    {
        var root = (FrameworkElement)window.Content;
        var point = target.TransformToVisual(root).TransformPoint(local ?? new Point(target.ActualWidth / 2, target.ActualHeight / 2));
        var origin = new ScreenPoint();
        if (!ClientToScreen(Handle(window), ref origin)) throw new InvalidOperationException("Cannot resolve owned window client origin.");
        var screen = new ScreenPoint { X = origin.X + (int)Math.Round(point.X * root.XamlRoot.RasterizationScale), Y = origin.Y + (int)Math.Round(point.Y * root.XamlRoot.RasterizationScale) };
        GuardOwnedPoint(window, screen);
        // SetCursorPos can relocate a cursor without a WinUI pointer transition on
        // some desktop/input configurations. SendInput goes through the OS input
        // queue; NOCOALESCE preserves the two actual moves within our own HWND.
        var adjacent = new ScreenPoint { X = screen.X + 2, Y = screen.Y };
        GuardOwnedPoint(window, adjacent);
        var moves = new[] { MouseMoveInput(adjacent), MouseMoveInput(screen) };
        var sent = SendInput((uint)moves.Length, moves, Marshal.SizeOf<NativeInput>());
        if (sent != moves.Length) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Cannot inject owned-window mouse movement.");
        _pointerWindow = window; _pointerTarget = screen;
        Samples.Add(new { phase = "native-pointer-move", target = target.Name, localX = point.X, localY = point.Y,
            originX = origin.X, originY = origin.Y, targetX = screen.X, targetY = screen.Y,
            rasterScale = root.XamlRoot.RasterizationScale, windowDpi = GetDpiForWindow(Handle(window)), sent,
            hitElements = VisualTreeHelper.FindElementsInHostCoordinates(point, root).OfType<FrameworkElement>()
                .Take(12).Select(e => e.GetType().Name + ":" + e.Name).ToArray(),
            native = PointerSnapshot("move-queued") });
    }
    private static void MouseClick()
    {
        GetCursorPos(out var point);
        GetWindowThreadProcessId(WindowFromPoint(point), out var owner);
        if (owner != Environment.ProcessId) throw new InvalidOperationException("Owned target is obscured; refusing native click.");
        var window = _pointerWindow ?? throw new InvalidOperationException("No owned pointer target established.");
        GuardOwnedPoint(window, point);
        if (Math.Abs(point.X - _pointerTarget.X) > 2 || Math.Abs(point.Y - _pointerTarget.Y) > 2)
            throw new InvalidOperationException("Pointer moved away from the owned test target; refusing native click.");
        if (GetAncestor(GetForegroundWindow(), 2) != Handle(window) || NativeHitTest(window, point) != 1)
            throw new InvalidOperationException("Owned target is not the foreground client area; refusing native click.");
        Samples.Add(new { phase = "native-click-guard", native = PointerSnapshot("before-click") });
        mouse_event(2, 0, 0, 0, UIntPtr.Zero); mouse_event(4, 0, 0, 0, UIntPtr.Zero);
    }
    private static void GuardOwnedPoint(Window window, ScreenPoint point)
    {
        var under = WindowFromPoint(point);
        GetWindowThreadProcessId(under, out var process);
        if (process != Environment.ProcessId || GetAncestor(under, 2) != Handle(window))
            throw new InvalidOperationException("Owned target is obscured; refusing native pointer operation.");
    }
    private static NativeInput MouseMoveInput(ScreenPoint point)
    {
        var left = GetSystemMetrics(76); var top = GetSystemMetrics(77);
        var width = Math.Max(1, GetSystemMetrics(78)); var height = Math.Max(1, GetSystemMetrics(79));
        return new NativeInput { Type = 0, Mouse = new MouseInput {
            X = Math.Clamp((int)Math.Round((point.X - left + .5) * 65536 / width), 0, 65535),
            Y = Math.Clamp((int)Math.Round((point.Y - top + .5) * 65536 / height), 0, 65535),
            Flags = 0x0001 | 0x2000 | 0x4000 | 0x8000 } };
    }
    private static int NativeHitTest(Window window, ScreenPoint point) => SendMessage(Handle(window), 0x0084, IntPtr.Zero,
        new IntPtr(unchecked((point.Y << 16) | (point.X & 0xffff)))).ToInt32();
    private static object PointerSnapshot(string stage)
    {
        GetCursorPos(out var point);
        var under = WindowFromPoint(point); GetWindowThreadProcessId(under, out var process);
        var foreground = GetForegroundWindow();
        return new { stage, cursorX = point.X, cursorY = point.Y, under = under.ToInt64(),
            rootUnder = GetAncestor(under, 2).ToInt64(), process, foreground = foreground.ToInt64(),
            expectedWindow = _pointerWindow is null ? 0 : Handle(_pointerWindow).ToInt64(),
            expectedX = _pointerTarget.X, expectedY = _pointerTarget.Y,
            hitTest = _pointerWindow is null ? 0 : NativeHitTest(_pointerWindow, point) };
    }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeInput { public uint Type; public MouseInput Mouse; }
    [StructLayout(LayoutKind.Sequential)] private struct ScreenPoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out ScreenPoint point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref ScreenPoint point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(ScreenPoint point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint owner);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, [In] NativeInput[] inputs, int size);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);
}
#endif
