using System.Runtime.CompilerServices;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 全局动画状态协调器：集中管理多窗口可见性抑制、系统动画首选项同步与诊断覆盖状态，
/// 防止窗口隐藏/最小化恢复、系统设置切换或线程竞态导致全局动画永久失活。
/// </summary>
public sealed class MotionCoordinator
{
    private readonly object _lock = new();
    private readonly Dictionary<object, bool> _windowVisibility = new(ReferenceEqualityComparer.Instance);
    private bool _osEnabled = true;
    private bool? _overrideSuppressed;
    private bool? _diagnosticPreference;

    /// <summary>系统级客户端区域动画开关当前缓存值</summary>
    public bool OsAnimationsEnabled
    {
        get { lock (_lock) return _osEnabled; }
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

    /// <summary>当前有效动画启用状态（综合诊断覆盖、系统偏好与窗口可见性）</summary>
    public bool EffectiveEnabled
    {
        get
        {
            lock (_lock)
            {
                var sys = _diagnosticPreference ?? _osEnabled;
                if (!sys) return false;
                if (_windowVisibility.Count > 0)
                {
                    foreach (var visible in _windowVisibility.Values)
                    {
                        if (visible) return true;
                    }
                    return false;
                }
                return !(_overrideSuppressed ?? false);
            }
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

    /// <summary>窗口关闭或销毁后移除其可见性记录</summary>
    public (bool SuppressedChanged, bool EffectiveChanged, bool EffectiveEnabled) RemoveWindow(object window)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (_lock)
        {
            var prevSuppressed = ComputeSuppressedLocked();
            var prevEffective = ComputeEffectiveLocked();
            _windowVisibility.Remove(window);
            var nextSuppressed = ComputeSuppressedLocked();
            var nextEffective = ComputeEffectiveLocked();
            return (prevSuppressed != nextSuppressed, prevEffective != nextEffective, nextEffective);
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

    private bool ComputeEffectiveLocked()
    {
        var sys = _diagnosticPreference ?? _osEnabled;
        return sys && !ComputeSuppressedLocked();
    }
}
