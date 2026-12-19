using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Controls;
using OmniDownloader.WinUI.Controls.Settings;
using OmniDownloader.WinUI.Core.Services;
using System.Runtime.CompilerServices;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 显式 UI 本地化附加属性与视觉树刷新器：直接从 WinUI 原生依赖属性槽位读取原文并应用翻译，避免 CsWinRT 弱引用回收导致的匿名 TextBlock/ComboBoxItem 漏译。
/// </summary>
public static class Localized
{
    private sealed record BindingSpec(
        string AttachedName,
        DependencyProperty AttachedProperty,
        DependencyProperty DefaultTargetProperty,
        Func<DependencyObject, DependencyProperty>? TargetResolver = null);

    private static readonly object SyncLock = new();
    private static readonly ConditionalWeakTable<DependencyObject, Dictionary<DependencyProperty, string>> Sources = new();
    private static readonly List<WeakReference<DependencyObject>> Targets = new();
    private static readonly List<WeakReference<DependencyObject>> Roots = new();
    private static readonly ConditionalWeakTable<DependencyObject, object> RegisteredRoots = new();
    private static readonly ConditionalWeakTable<FrameworkElement, object> HookedLoaded = new();
    private static readonly List<BindingSpec> Specs = new();
    private static DispatcherQueue? _uiDispatcher;

    /// <summary>
    /// 指示正在刷新 ComboBox 本地化展示文本；页面 SelectionChanged 事件应忽略此期间的内部索引复位
    /// </summary>
    public static bool IsRefreshingSelection { get; private set; }

    static Localized() => LocalizationService.Instance.LanguageChanged += (_, _) => ScheduleRefresh();

    private static DependencyProperty Register(
        string name,
        DependencyProperty destination,
        Func<DependencyObject, DependencyProperty>? resolver = null)
    {
        var attached = DependencyProperty.RegisterAttached(name, typeof(string), typeof(Localized), new PropertyMetadata(null, (target, args) =>
        {
            if (target is null) return;
            var property = resolver?.Invoke(target) ?? destination;

            lock (SyncLock)
            {
                if (_uiDispatcher is null && target is UIElement ui)
                {
                    _uiDispatcher = ui.DispatcherQueue;
                }
                if (!Sources.TryGetValue(target, out var values))
                {
                    values = new();
                    Sources.Add(target, values);
                    if (Targets.Count >= 256 && Targets.Count % 64 == 0)
                    {
                        Targets.RemoveAll(w => !w.TryGetTarget(out _));
                    }
                    Targets.Add(new(target));
                }
                values[property] = (string?)args.NewValue ?? string.Empty;
            }

            if (target is FrameworkElement fe && !HookedLoaded.TryGetValue(fe, out _))
            {
                HookedLoaded.Add(fe, new object());
                fe.Loaded += (s, _) =>
                {
                    if (s is DependencyObject dep)
                    {
                        RegisterRootFor(dep);
                        ApplyTarget(dep);
                    }
                };
            }

            ApplySingleProperty(target, property, (string?)args.NewValue ?? string.Empty);
        }));

        Specs.Add(new BindingSpec(name, attached, destination, resolver));
        return attached;
    }

    private static DependencyProperty ResolveTextProperty(DependencyObject target) => target switch
    {
        SelectorBarItem => SelectorBarItem.TextProperty,
        // MenuFlyoutItem 已自动覆盖子类 ToggleMenuFlyoutItem，避免下拉菜单项文字丢失。
        MenuFlyoutItem => MenuFlyoutItem.TextProperty,
        _ => TextBlock.TextProperty
    };

    private static DependencyProperty ResolveHeaderProperty(DependencyObject target) => target switch
    {
        TextBox => TextBox.HeaderProperty,
        NumberBox => NumberBox.HeaderProperty,
        ComboBox => ComboBox.HeaderProperty,
        ToggleSwitch => ToggleSwitch.HeaderProperty,
        _ => Expander.HeaderProperty
    };

    private static DependencyProperty ResolveTitleProperty(DependencyObject target) => target switch
    {
        ContentDialog => ContentDialog.TitleProperty,
        OmniSettingsCard => OmniSettingsCard.TitleProperty,
        SettingsGroup => SettingsGroup.TitleProperty,
        SettingsRow => SettingsRow.TitleProperty,
        SettingsExpander => SettingsExpander.TitleProperty,
        _ => InfoBar.TitleProperty
    };

    private static DependencyProperty ResolveDescriptionProperty(DependencyObject target) => target switch
    {
        SettingsGroup => SettingsGroup.DescriptionProperty,
        SettingsRow => SettingsRow.DescriptionProperty,
        SettingsExpander => SettingsExpander.DescriptionProperty,
        _ => OmniSettingsCard.DescriptionProperty
    };

    /// <summary>
    /// 注册需要跟随语言切换整棵刷新的根容器（例如 Page / Window.Content / ContentDialog）
    /// </summary>
    public static void RegisterRoot(DependencyObject? root)
    {
        if (root is null) return;
        lock (SyncLock)
        {
            if (_uiDispatcher is null && root is UIElement ui)
            {
                _uiDispatcher = ui.DispatcherQueue;
            }
            if (RegisteredRoots.TryGetValue(root, out _)) return;
            RegisteredRoots.Add(root, new object());
            Roots.Add(new(root));
        }
    }

    private static void RegisterRootFor(DependencyObject dep)
    {
#if PERFORMANCE_PROBE
        var motionStart=System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
#endif

        try
        {
            // Loaded controls already expose their window root. Avoid walking the
            // same cached page ancestry for every label on each navigation.
            // Refresh() also applies every registered target, including popups.
            if (dep is FrameworkElement element && element.XamlRoot?.Content is DependencyObject windowRoot)
            {
                RegisterRoot(windowRoot);
                return;
            }
            DependencyObject current = dep;
            DependencyObject? bestRoot = null;
            for (var depth = 0; depth < 64; depth++)
            {
                if (current is Page or ContentDialog)
                {
                    bestRoot = current;
                }
                var parent = VisualTreeHelper.GetParent(current);
                if (parent is null)
                {
                    bestRoot ??= current;
                    break;
                }
                current = parent;
            }
            if (bestRoot is not null)
            {
                RegisterRoot(bestRoot);
            }
        }
        catch
        {
        }

#if PERFORMANCE_PROBE
        }
        finally { Diagnostics.MotionProbe.LocalizationRootTicks += System.Diagnostics.Stopwatch.GetTimestamp()-motionStart; }
#endif
    }

    /// <summary>
    /// 递归遍历指定根节点的视觉树与常见子集合（ComboBoxItem、SelectorBarItem、Flyout 等）并重新应用当前语言文本
    /// </summary>
    public static void RefreshTree(DependencyObject? root)
    {
        if (root is null) return;
        RegisterRoot(root);
        RefreshSubtree(root, new HashSet<DependencyObject>());
    }

    private static void RefreshSubtree(DependencyObject root, HashSet<DependencyObject> visited)
    {
        var initialCount = visited.Count;
        var queue = new Queue<DependencyObject>();
        var dirtyCombos = new HashSet<ComboBox>();
        var comboAncestors = new Dictionary<DependencyObject, ComboBox>();
        queue.Enqueue(root);

        while (queue.Count > 0 && visited.Count - initialCount < 16384)
        {
            var node = queue.Dequeue();
            if (!visited.Add(node)) continue;

            try
            {
                comboAncestors.TryGetValue(node, out var ownerCombo);
                if (node is ComboBox cb)
                {
                    ownerCombo = cb;
                    // 子项只要是本地化附加属性承载的文案，无论本轮是否恰好发生文本变化，
                    // 都要重刷一次折叠态展示，避免「已提前翻译 -> 相等 -> 不刷新」的滞留。
                    if (HasLocalizedItems(cb)) dirtyCombos.Add(cb);
                }

                foreach (var spec in Specs)
                {
                    if (node.GetValue(spec.AttachedProperty) is string src && !string.IsNullOrEmpty(src))
                    {
                        var targetProp = spec.TargetResolver?.Invoke(node) ?? spec.DefaultTargetProperty;
                        if (ApplySingleProperty(node, targetProp, src) && ownerCombo is not null)
                        {
                            dirtyCombos.Add(ownerCombo);
                        }
                    }
                }

                try
                {
                    var childCount = VisualTreeHelper.GetChildrenCount(node);
                    for (var i = 0; i < childCount; i++)
                    {
                        var child = VisualTreeHelper.GetChild(node, i);
                        if (child is not null)
                        {
                            if (ownerCombo is not null) comboAncestors[child] = ownerCombo;
                            queue.Enqueue(child);
                        }
                    }
                }
                catch
                {
                }

                if (node is ItemsControl itemsCtrl)
                {
                    foreach (var item in itemsCtrl.Items)
                    {
                        if (item is DependencyObject itemDep)
                        {
                            if (ownerCombo is not null) comboAncestors[itemDep] = ownerCombo;
                            queue.Enqueue(itemDep);
                        }
                    }
                }

                if (node is SelectorBar selBar)
                {
                    foreach (var item in selBar.Items)
                    {
                        if (item is DependencyObject itemDep) queue.Enqueue(itemDep);
                    }
                }

                if (node is NavigationView navView)
                {
                    foreach (var item in navView.MenuItems)
                    {
                        if (item is DependencyObject itemDep) queue.Enqueue(itemDep);
                    }
                    foreach (var item in navView.FooterMenuItems)
                    {
                        if (item is DependencyObject itemDep) queue.Enqueue(itemDep);
                    }
                }

                if (node is ContentControl contentCtrl && contentCtrl.Content is DependencyObject contentDep)
                {
                    if (ownerCombo is not null) comboAncestors[contentDep] = ownerCombo;
                    queue.Enqueue(contentDep);
                }

                if (node is Expander exp && exp.Header is DependencyObject expHeader)
                {
                    queue.Enqueue(expHeader);
                }

                if (node is Button button && button.Flyout is DependencyObject flyoutDep)
                {
                    EnqueueFlyout(flyoutDep, queue);
                }

                if (node is FrameworkElement fe && fe.ContextFlyout is DependencyObject ctxFlyout)
                {
                    EnqueueFlyout(ctxFlyout, queue);
                }
            }
            catch
            {
            }
        }

        foreach (var cb in dirtyCombos)
        {
            RefreshComboSelection(cb);
        }
    }

    private static void EnqueueFlyout(DependencyObject flyoutDep, Queue<DependencyObject> queue)
    {
        queue.Enqueue(flyoutDep);
        if (flyoutDep is Flyout flyout && flyout.Content is DependencyObject fc)
        {
            queue.Enqueue(fc);
        }
        else if (flyoutDep is MenuFlyout mf)
        {
            EnqueueMenuItems(mf.Items, queue);
        }
    }

    /// <summary>递归展开菜单项，覆盖 MenuFlyoutSubItem 的二级/三级子菜单。</summary>
    private static void EnqueueMenuItems(IList<MenuFlyoutItemBase> items, Queue<DependencyObject> queue)
    {
        foreach (var item in items)
        {
            queue.Enqueue(item);
            if (item is MenuFlyoutSubItem sub && sub.Items.Count > 0)
            {
                EnqueueMenuItems(sub.Items, queue);
            }
        }
    }

    private static bool HasLocalizedItems(ComboBox box)
    {
        foreach (var item in box.Items)
        {
            if (item is not DependencyObject dep) continue;
            foreach (var spec in Specs)
            {
                if (dep.GetValue(spec.AttachedProperty) is string src && !string.IsNullOrEmpty(src))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// 刷新指定子树内所有承载本地化子项的 ComboBox 折叠态展示（设置页子面板切换回来时使用）。
    /// </summary>
    public static void RefreshComboBoxes(DependencyObject? root)
    {
        if (root is null) return;
        var visited = new HashSet<DependencyObject>();
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        var combos = new List<ComboBox>();
        while (queue.Count > 0 && visited.Count < 16384)
        {
            var node = queue.Dequeue();
            if (!visited.Add(node)) continue;
            try
            {
                if (node is ComboBox cb && HasLocalizedItems(cb)) combos.Add(cb);
                var count = VisualTreeHelper.GetChildrenCount(node);
                for (var i = 0; i < count; i++)
                {
                    var child = VisualTreeHelper.GetChild(node, i);
                    if (child is not null) queue.Enqueue(child);
                }
                if (node is ItemsControl itemsCtrl)
                {
                    foreach (var item in itemsCtrl.Items)
                    {
                        if (item is DependencyObject itemDep) queue.Enqueue(itemDep);
                    }
                }
                if (node is ContentControl contentCtrl && contentCtrl.Content is DependencyObject contentDep)
                {
                    queue.Enqueue(contentDep);
                }
            }
            catch
            {
            }
        }
        foreach (var cb in combos) RefreshComboSelection(cb);
    }

    /// <summary>
    /// 平滑刷新 ComboBox 折叠态选中文本展示（直接同步呈现器，避免置空闪烁与无谓索引重设）
    /// </summary>
    private static readonly HashSet<ComboBox> PendingComboRefresh = new();

    public static void RefreshComboSelection(ComboBox? box)
    {
        if (box is null) return;
        try
        {
            var idx = box.SelectedIndex;
            if (idx < 0) return;
            if (box.IsDropDownOpen)
            {
                // 下拉尚未收起时改写 SelectedItem 会被原生弹层吞掉，折叠态保留旧语言。
                // 登记一次性 DropDownClosed 回调，关闭后补做同一刷新。
                DeferComboRefreshUntilClosed(box);
                return;
            }

            IsRefreshingSelection = true;
            try
            {
                var current = box.SelectedItem;
                box.SelectedIndex = -1;
                if (current is not null && box.Items.Contains(current)) box.SelectedItem = current;
                else box.SelectedIndex = idx;
            }
            finally
            {
                IsRefreshingSelection = false;
            }
        }
        catch
        {
            IsRefreshingSelection = false;
        }
    }

    private static void DeferComboRefreshUntilClosed(ComboBox box)
    {
        if (!PendingComboRefresh.Add(box)) return;

        void OnClosed(object? sender, object e)
        {
            box.DropDownClosed -= OnClosed;
            PendingComboRefresh.Remove(box);
            RefreshComboSelection(box);
        }

        try
        {
            box.DropDownClosed += OnClosed;
            // 兜底：若关闭事件因页面切换被吞掉，低优先级回调在下拉确已关闭时补刷一次。
            box.DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (box.IsDropDownOpen) return;
                if (!PendingComboRefresh.Remove(box)) return;
                try { box.DropDownClosed -= OnClosed; } catch { }
                RefreshComboSelection(box);
            });
        }
        catch
        {
            PendingComboRefresh.Remove(box);
        }
    }

    private static bool ApplySingleProperty(DependencyObject target, DependencyProperty property, string source)
    {
        try
        {
            var translated = LocalizationService.Instance.T(source);

            if (target is TextBlock tb && Equals(property, TextBlock.TextProperty))
            {
                if (string.Equals(tb.Text, translated, StringComparison.Ordinal)) return false;
                tb.Text = translated;
                return true;
            }
            if (target is SelectorBarItem sbi && Equals(property, SelectorBarItem.TextProperty))
            {
                if (string.Equals(sbi.Text, translated, StringComparison.Ordinal)) return false;
                sbi.Text = translated;
                return true;
            }
            if (target is MenuFlyoutItem mfi && Equals(property, MenuFlyoutItem.TextProperty))
            {
                if (string.Equals(mfi.Text, translated, StringComparison.Ordinal)) return false;
                mfi.Text = translated;
                return true;
            }
            if (target is OmniSettingsCard osc)
            {
                if (Equals(property, OmniSettingsCard.TitleProperty))
                {
                    if (string.Equals(osc.Title, translated, StringComparison.Ordinal)) return false;
                    osc.Title = translated;
                    return true;
                }
                if (Equals(property, OmniSettingsCard.DescriptionProperty))
                {
                    if (string.Equals(osc.Description, translated, StringComparison.Ordinal)) return false;
                    osc.Description = translated;
                    return true;
                }
            }
            if (target is SettingsGroup sgroup)
            {
                if (Equals(property, SettingsGroup.TitleProperty))
                {
                    if (string.Equals(sgroup.Title, translated, StringComparison.Ordinal)) return false;
                    sgroup.Title = translated;
                    return true;
                }
                if (Equals(property, SettingsGroup.DescriptionProperty))
                {
                    if (string.Equals(sgroup.Description, translated, StringComparison.Ordinal)) return false;
                    sgroup.Description = translated;
                    return true;
                }
            }
            if (target is SettingsRow srow)
            {
                if (Equals(property, SettingsRow.TitleProperty))
                {
                    if (string.Equals(srow.Title, translated, StringComparison.Ordinal)) return false;
                    srow.Title = translated;
                    return true;
                }
                if (Equals(property, SettingsRow.DescriptionProperty))
                {
                    if (string.Equals(srow.Description, translated, StringComparison.Ordinal)) return false;
                    srow.Description = translated;
                    return true;
                }
            }
            if (target is SettingsExpander sexp)
            {
                if (Equals(property, SettingsExpander.TitleProperty))
                {
                    if (string.Equals(sexp.Title, translated, StringComparison.Ordinal)) return false;
                    sexp.Title = translated;
                    return true;
                }
                if (Equals(property, SettingsExpander.DescriptionProperty))
                {
                    if (string.Equals(sexp.Description, translated, StringComparison.Ordinal)) return false;
                    sexp.Description = translated;
                    return true;
                }
            }
            if (target is ContentControl cc && Equals(property, ContentControl.ContentProperty))
            {
                if (string.Equals(cc.Content as string, translated, StringComparison.Ordinal)) return false;
                cc.Content = translated;
                return true;
            }
            if (target is TextBox tbox)
            {
                if (Equals(property, TextBox.HeaderProperty))
                {
                    if (string.Equals(tbox.Header as string, translated, StringComparison.Ordinal)) return false;
                    tbox.Header = translated;
                    return true;
                }
                if (Equals(property, TextBox.PlaceholderTextProperty))
                {
                    if (string.Equals(tbox.PlaceholderText, translated, StringComparison.Ordinal)) return false;
                    tbox.PlaceholderText = translated;
                    return true;
                }
            }
            if (target is ComboBox cbox && Equals(property, ComboBox.HeaderProperty))
            {
                if (string.Equals(cbox.Header as string, translated, StringComparison.Ordinal)) return false;
                cbox.Header = translated;
                return true;
            }
            if (target is NumberBox nbox && Equals(property, NumberBox.HeaderProperty))
            {
                if (string.Equals(nbox.Header as string, translated, StringComparison.Ordinal)) return false;
                nbox.Header = translated;
                return true;
            }
            if (target is ToggleSwitch tsw)
            {
                if (Equals(property, ToggleSwitch.HeaderProperty))
                {
                    if (string.Equals(tsw.Header as string, translated, StringComparison.Ordinal)) return false;
                    tsw.Header = translated;
                    return true;
                }
                if (Equals(property, ToggleSwitch.OnContentProperty))
                {
                    if (string.Equals(tsw.OnContent as string, translated, StringComparison.Ordinal)) return false;
                    tsw.OnContent = translated;
                    return true;
                }
                if (Equals(property, ToggleSwitch.OffContentProperty))
                {
                    if (string.Equals(tsw.OffContent as string, translated, StringComparison.Ordinal)) return false;
                    tsw.OffContent = translated;
                    return true;
                }
            }
            if (target is InfoBar ibar)
            {
                if (Equals(property, InfoBar.TitleProperty))
                {
                    if (string.Equals(ibar.Title, translated, StringComparison.Ordinal)) return false;
                    ibar.Title = translated;
                    return true;
                }
                if (Equals(property, InfoBar.MessageProperty))
                {
                    if (string.Equals(ibar.Message, translated, StringComparison.Ordinal)) return false;
                    ibar.Message = translated;
                    return true;
                }
            }
            if (target is ContentDialog cdlg)
            {
                if (Equals(property, ContentDialog.TitleProperty))
                {
                    if (string.Equals(cdlg.Title as string, translated, StringComparison.Ordinal)) return false;
                    cdlg.Title = translated;
                    return true;
                }
                if (Equals(property, ContentDialog.CloseButtonTextProperty))
                {
                    if (string.Equals(cdlg.CloseButtonText, translated, StringComparison.Ordinal)) return false;
                    cdlg.CloseButtonText = translated;
                    return true;
                }
                if (Equals(property, ContentDialog.PrimaryButtonTextProperty))
                {
                    if (string.Equals(cdlg.PrimaryButtonText, translated, StringComparison.Ordinal)) return false;
                    cdlg.PrimaryButtonText = translated;
                    return true;
                }
                if (Equals(property, ContentDialog.SecondaryButtonTextProperty))
                {
                    if (string.Equals(cdlg.SecondaryButtonText, translated, StringComparison.Ordinal)) return false;
                    cdlg.SecondaryButtonText = translated;
                    return true;
                }
            }
            if (Equals(property, ToolTipService.ToolTipProperty))
            {
                if (string.Equals(ToolTipService.GetToolTip(target) as string, translated, StringComparison.Ordinal)) return false;
                ToolTipService.SetToolTip(target, translated);
                return true;
            }
            if (Equals(property, AutomationProperties.NameProperty))
            {
                if (string.Equals(AutomationProperties.GetName(target), translated, StringComparison.Ordinal)) return false;
                AutomationProperties.SetName(target, translated);
                return true;
            }

            if (Equals(target.GetValue(property) as string, translated)) return false;
            target.SetValue(property, translated);
            return true;
        }
        catch
        {
            // 忽略已卸载、关闭或跨窗口释放的控件，避免阻断后续其他控件的多语言刷新
            return false;
        }
    }

    private static void ApplyTarget(DependencyObject target)
    {
#if PERFORMANCE_PROBE
        var motionStart=System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
#endif

        KeyValuePair<DependencyProperty, string>[] pairs;
        lock (SyncLock)
        {
            if (!Sources.TryGetValue(target, out var values)) return;
            pairs = values.ToArray();
        }
        foreach (var (property, source) in pairs)
        {
            ApplySingleProperty(target, property, source);
        }

#if PERFORMANCE_PROBE
        }
        finally { Diagnostics.MotionProbe.LocalizationApplyTicks += System.Diagnostics.Stopwatch.GetTimestamp()-motionStart; }
#endif
    }

    private static void ScheduleRefresh()
    {
        var dq = _uiDispatcher;
        if (dq is not null && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(Refresh);
            return;
        }
        Refresh();
    }

    private static void Refresh()
    {
        List<DependencyObject> aliveTargets;
        List<DependencyObject> aliveRoots;
        lock (SyncLock)
        {
            aliveTargets = new List<DependencyObject>(Targets.Count);
            for (var i = Targets.Count - 1; i >= 0; i--)
            {
                if (!Targets[i].TryGetTarget(out var target))
                {
                    Targets.RemoveAt(i);
                    continue;
                }
                aliveTargets.Add(target);
            }

            aliveRoots = new List<DependencyObject>(Roots.Count);
            for (var i = Roots.Count - 1; i >= 0; i--)
            {
                if (!Roots[i].TryGetTarget(out var root))
                {
                    Roots.RemoveAt(i);
                    continue;
                }
                aliveRoots.Add(root);
            }
        }

        // 先走视觉树，再补刷已登记但可能不在当前树上的节点（弹窗内容、Popup、已折叠面板）。
        // 反过来先 ApplyTarget 会把已有节点提前写成新语言，RefreshTree 里的相等判断就再也
        // 发现不了「ComboBoxItem 文本刚被翻译过」，dirtyCombos 永远为空、折叠态展示滞留旧文案。
        using var timing = new UiHangWatchdog.WorkSample("language");
        var visited = new HashSet<DependencyObject>();
        foreach (var root in aliveRoots)
        {
            if (visited.Contains(root)) continue;
            if (root is UIElement ui && ui.DispatcherQueue is not null && !ui.DispatcherQueue.HasThreadAccess)
            {
                ui.DispatcherQueue.TryEnqueue(() => RefreshTree(root));
                continue;
            }
            RefreshSubtree(root, visited);
        }

        foreach (var target in aliveTargets)
        {
            if (visited.Contains(target)) continue;
            if (target is UIElement ui && ui.DispatcherQueue is not null && !ui.DispatcherQueue.HasThreadAccess)
            {
                ui.DispatcherQueue.TryEnqueue(() => ApplyTarget(target));
                continue;
            }
            ApplyTarget(target);
        }
    }

    public static readonly DependencyProperty CloseButtonTextProperty = Register("CloseButtonText", ContentDialog.CloseButtonTextProperty);
    public static string GetCloseButtonText(DependencyObject target) => (string)target.GetValue(CloseButtonTextProperty);
    public static void SetCloseButtonText(DependencyObject target, string value) => target.SetValue(CloseButtonTextProperty, value);
    public static readonly DependencyProperty PrimaryButtonTextProperty = Register("PrimaryButtonText", ContentDialog.PrimaryButtonTextProperty);
    public static string GetPrimaryButtonText(DependencyObject target) => (string)target.GetValue(PrimaryButtonTextProperty);
    public static void SetPrimaryButtonText(DependencyObject target, string value) => target.SetValue(PrimaryButtonTextProperty, value);
    public static readonly DependencyProperty SecondaryButtonTextProperty = Register("SecondaryButtonText", ContentDialog.SecondaryButtonTextProperty);
    public static string GetSecondaryButtonText(DependencyObject target) => (string)target.GetValue(SecondaryButtonTextProperty);
    public static void SetSecondaryButtonText(DependencyObject target, string value) => target.SetValue(SecondaryButtonTextProperty, value);
    public static readonly DependencyProperty DescriptionProperty = Register("Description", OmniSettingsCard.DescriptionProperty, ResolveDescriptionProperty);
    public static string GetDescription(DependencyObject target) => (string)target.GetValue(DescriptionProperty);
    public static void SetDescription(DependencyObject target, string value) => target.SetValue(DescriptionProperty, value);
    public static readonly DependencyProperty TextProperty = Register("Text", TextBlock.TextProperty, ResolveTextProperty);
    public static string GetText(DependencyObject target) => (string)target.GetValue(TextProperty);
    public static void SetText(DependencyObject target, string value) => target.SetValue(TextProperty, value);
    public static readonly DependencyProperty ContentProperty = Register("Content", ContentControl.ContentProperty);
    public static string GetContent(DependencyObject target) => (string)target.GetValue(ContentProperty);
    public static void SetContent(DependencyObject target, string value) => target.SetValue(ContentProperty, value);
    public static readonly DependencyProperty HeaderProperty = Register("Header", Expander.HeaderProperty, ResolveHeaderProperty);
    public static string GetHeader(DependencyObject target) => (string)target.GetValue(HeaderProperty);
    public static void SetHeader(DependencyObject target, string value) => target.SetValue(HeaderProperty, value);
    public static readonly DependencyProperty PlaceholderTextProperty = Register("PlaceholderText", TextBox.PlaceholderTextProperty);
    public static string GetPlaceholderText(DependencyObject target) => (string)target.GetValue(PlaceholderTextProperty);
    public static void SetPlaceholderText(DependencyObject target, string value) => target.SetValue(PlaceholderTextProperty, value);
    public static readonly DependencyProperty TitleProperty = Register("Title", InfoBar.TitleProperty, ResolveTitleProperty);
    public static string GetTitle(DependencyObject target) => (string)target.GetValue(TitleProperty);
    public static void SetTitle(DependencyObject target, string value) => target.SetValue(TitleProperty, value);
    public static readonly DependencyProperty MessageProperty = Register("Message", InfoBar.MessageProperty);
    public static string GetMessage(DependencyObject target) => (string)target.GetValue(MessageProperty);
    public static void SetMessage(DependencyObject target, string value) => target.SetValue(MessageProperty, value);
    public static readonly DependencyProperty OffContentProperty = Register("OffContent", ToggleSwitch.OffContentProperty);
    public static string GetOffContent(DependencyObject target) => (string)target.GetValue(OffContentProperty);
    public static void SetOffContent(DependencyObject target, string value) => target.SetValue(OffContentProperty, value);
    public static readonly DependencyProperty OnContentProperty = Register("OnContent", ToggleSwitch.OnContentProperty);
    public static string GetOnContent(DependencyObject target) => (string)target.GetValue(OnContentProperty);
    public static void SetOnContent(DependencyObject target, string value) => target.SetValue(OnContentProperty, value);
    public static readonly DependencyProperty ToolTipProperty = Register("ToolTip", ToolTipService.ToolTipProperty);
    public static string GetToolTip(DependencyObject target) => (string)target.GetValue(ToolTipProperty);
    public static void SetToolTip(DependencyObject target, string value) => target.SetValue(ToolTipProperty, value);
    public static readonly DependencyProperty NameProperty = Register("Name", AutomationProperties.NameProperty);
    public static string GetName(DependencyObject target) => (string)target.GetValue(NameProperty);
    public static void SetName(DependencyObject target, string value) => target.SetValue(NameProperty, value);
}
