using System.Runtime.CompilerServices;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 全局动画状态协调器：集中管理多窗口可见性抑制、系统动画首选项同步、用户动效等级与诊断覆盖状态，
/// 防止窗口隐藏/最小化恢复、系统设置切换或线程竞态导致全局动画永久失活。
/// </summary>
public sealed class MotionCoordinator
{
    private readonly object _lock = new();
    private readonly Dictionary<object, bool> _windowVisibility = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<object> _draggingWindows = new(ReferenceEqualityComparer.Instance);
    private bool _osEnabled = true;
    private bool? _overrideSuppressed;
    private bool? _diagnosticPreference;
    private MotionQualityLevel _userQualityLevel = MotionQualityLevel.Full;

    /// <summary>系统级客户端区域动画开关当前缓存值</summary>
    public bool OsAnimationsEnabled
    {
        get { lock (_lock) return _osEnabled; }
    }

    /// <summary>用户期望的交互动效等级（默认 Full）；实际生效值会受系统关闭动画优先约束</summary>
    public MotionQualityLevel UserQualityLevel
    {
        get { lock (_lock) return _userQualityLevel; }
    }

    /// <summary>当前实际生效的动效等级：系统关闭动画或全部窗口隐藏时自动退化为 Off</summary>
    public MotionQualityLevel EffectiveQuality
    {
        get
        {
            lock (_lock)
            {
                if (!ComputeEffectiveLocked()) return MotionQualityLevel.Off;
                return _userQualityLevel;
            }
        }
    }

    /// <summary>是否因全部窗口不可见或外部抑制而暂停非必要动画</summary>
    public bool IsSuppressed
    {
        get
        {
            lock (_lock)
            {
                if (_windowVisibility.Count > 0)
                {
                    var anyVisible = false;
                    foreach (var visible in _windowVisibility.Values)
                    {
                        if (visible) { anyVisible = true; break; }
                    }
                    // 只要存在任一可见且未最小化的界面窗口，绝不允许停留在全局抑制状态
                    if (anyVisible) return false;
                    return true;
                }
                return _overrideSuppressed ?? false;
            }
        }
    }

    /// <summary>持久动效偏好启用状态（仅反映系统动画设置与用户动效等级，不受窗口显隐抑制影响）</summary>
    public bool PreferenceEnabled
    {
        get
        {
            lock (_lock) return ComputePreferenceEnabledLocked();
        }
    }

    /// <summary>当前有效动画启用状态（综合诊断覆盖、系统偏好、用户动效等级与窗口可见性）</summary>
    public bool EffectiveEnabled
    {
        get
        {
            lock (_lock) return ComputeEffectiveLocked();
        }
    }

    /// <summary>当前跟踪的可见窗口数量</summary>
    public int VisibleWindowCount
    {
        get
        {
            lock (_lock)
            {
                var count = 0;
                foreach (var v in _windowVisibility.Values) if (v) count++;
                return count;
            }
        }
    }

    /// <summary>同步系统动画开关状态，返回（系统开关是否变化, 有效动画状态是否变化, 当前有效状态）</summary>
    public (bool SystemChanged, bool EffectiveChanged, bool EffectiveEnabled) UpdateOsPreference(bool enabled)
    {
        lock (_lock)
        {
            var prevEffective = ComputeEffectiveLocked();
            var sysChanged = _osEnabled != enabled;
            _osEnabled = enabled;
            var nextEffective = ComputeEffectiveLocked();
            return (sysChanged, prevEffective != nextEffective, nextEffective);
        }
    }

    /// <summary>设置显式抑制标记（用于无窗口跟踪上下文或停机收尾）</summary>
    public (bool SuppressedChanged, bool EffectiveChanged, bool EffectiveEnabled) SetExplicitSuppress(bool suppressed)
    {
        lock (_lock)
        {
            var prevSuppressed = ComputeSuppressedLocked();
            var prevEffective = ComputeEffectiveLocked();
            _overrideSuppressed = suppressed;
            if (!suppressed && _windowVisibility.Count > 0 && !AnyWindowVisibleLocked())
            {
                // 仅当调用方显式要求解除抑制且尚无窗口状态记录时清除过期阻断
                _overrideSuppressed = false;
            }
            var nextSuppressed = ComputeSuppressedLocked();
            var nextEffective = ComputeEffectiveLocked();
            return (prevSuppressed != nextSuppressed, prevEffective != nextEffective, nextEffective);
        }
    }

    /// <summary>更新指定窗口的可见状态；一旦存在任一可见窗口立即解除抑制</summary>
    public (bool SuppressedChanged, bool EffectiveChanged, bool EffectiveEnabled) SetWindowVisibility(object window, bool visible)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (_lock)
        {
            var prevSuppressed = ComputeSuppressedLocked();
            var prevEffective = ComputeEffectiveLocked();
            _windowVisibility[window] = visible;
            if (visible) _overrideSuppressed = false;
            var nextSuppressed = ComputeSuppressedLocked();
            var nextEffective = ComputeEffectiveLocked();
            return (prevSuppressed != nextSuppressed, prevEffective != nextEffective, nextEffective);
        }
    }

    /// <summary>记录指定窗口是否处于拖拽或尺寸调整会话中（绝不借此全局禁用动效）</summary>
    public bool SetWindowDragging(object window, bool dragging)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (_lock)
        {
            return dragging ? _draggingWindows.Add(window) : _draggingWindows.Remove(window);
        }
    }

    /// <summary>查询指定窗口当前是否处于拖拽/缩放会话</summary>
    public bool IsWindowDragging(object window)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (_lock)
        {
            return _draggingWindows.Contains(window);
        }
    }

    /// <summary>查询是否存在任意窗口正在被拖拽或调整尺寸</summary>
    public bool IsAnyWindowDragging
    {
        get { lock (_lock) return _draggingWindows.Count > 0; }
    }

    /// <summary>窗口关闭或销毁后移除其可见性记录</summary>
    public (bool SuppressedChanged, bool EffectiveChanged, bool EffectiveEnabled) RemoveWindow(object window)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (_lock)
        {
            var prevSuppressed = ComputeSuppressedLocked();
            var prevEffective = ComputeEffectiveLocked();
            _windowVisibility.Remove(window);
            _draggingWindows.Remove(window);
            var nextSuppressed = ComputeSuppressedLocked();
            var nextEffective = ComputeEffectiveLocked();
            return (prevSuppressed != nextSuppressed, prevEffective != nextEffective, nextEffective);
        }
    }

    /// <summary>设置用户期望动效等级（Full / Light / Off）；系统停用动画时仍优先遵守系统偏好</summary>
    public (bool QualityChanged, bool EffectiveChanged, bool EffectiveEnabled, MotionQualityLevel EffectiveQuality) SetUserQualityLevel(MotionQualityLevel level)
    {
        lock (_lock)
        {
            var prevEffective = ComputeEffectiveLocked();
            var prevQuality = prevEffective ? _userQualityLevel : MotionQualityLevel.Off;
            var changed = _userQualityLevel != level;
            _userQualityLevel = level;
            var nextEffective = ComputeEffectiveLocked();
            var nextQuality = nextEffective ? _userQualityLevel : MotionQualityLevel.Off;
            return (changed, prevEffective != nextEffective, nextEffective, nextQuality);
        }
    }

    /// <summary>设置或清除诊断用动画偏好覆盖</summary>
    public (bool EffectiveChanged, bool EffectiveEnabled) SetDiagnosticPreference(bool? value)
    {
        lock (_lock)
        {
            var prevEffective = ComputeEffectiveLocked();
            _diagnosticPreference = value;
            var nextEffective = ComputeEffectiveLocked();
            return (prevEffective != nextEffective, nextEffective);
        }
    }

    /// <summary>重置所有窗口注册状态（用于关闭或测试隔离）</summary>
    public void Reset(bool suppressed = false)
    {
        lock (_lock)
        {
            _windowVisibility.Clear();
            _draggingWindows.Clear();
            _overrideSuppressed = suppressed;
            _diagnosticPreference = null;
        }
    }

    private bool AnyWindowVisibleLocked()
    {
        foreach (var v in _windowVisibility.Values)
        {
            if (v) return true;
        }
        return false;
    }

    private bool ComputeSuppressedLocked()
    {
        if (_windowVisibility.Count > 0) return !AnyWindowVisibleLocked();
        return _overrideSuppressed ?? false;
    }

    private bool ComputePreferenceEnabledLocked()
    {
        var sys = _diagnosticPreference ?? _osEnabled;
        return sys && _userQualityLevel != MotionQualityLevel.Off;
    }

    private bool ComputeEffectiveLocked()
    {
        return ComputePreferenceEnabledLocked() && !ComputeSuppressedLocked();
    }

    /// <summary>
    /// 判定由窗口显隐或后台抑制状态变化触发的最小化响应级别：
    /// 仅在进入抑制态时结算在途动画与背景渐变；恢复可见时不重建视觉反馈也不翻转材质键。
    /// </summary>
    public static MotionNotificationKind ResolveVisibilitySuppressionNotification(
        bool suppressedChanged,
        bool effectiveChanged,
        bool isSuppressed)
    {
        if (!suppressedChanged && !effectiveChanged) return MotionNotificationKind.None;
        return isSuppressed
            ? MotionNotificationKind.VisibilitySuppressionOnly
            : MotionNotificationKind.None;
    }
}

/// <summary>动效状态变化时的通知与刷新级别。</summary>
public enum MotionNotificationKind
{
    None,
    /// <summary>仅结算在途动画与背景渐变，不重写控件反馈或触发 PreferencesChanged。</summary>
    VisibilitySuppressionOnly,
    /// <summary>持久偏好实质变更，需更新控件视觉反馈并触发 PreferencesChanged。</summary>
    FullPreferenceRefresh
}
