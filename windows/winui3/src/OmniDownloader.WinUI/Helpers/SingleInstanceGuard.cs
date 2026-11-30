using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 单实例进程互斥锁与跨进程激活信号协调器：
/// 确保在最小化到系统托盘后再次启动程序时唤醒并前置已有主窗口，绝不生成第二个进程。
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly string _mutexName;
    private readonly string _wakeEventName;
    private Mutex? _mutex;
    private EventWaitHandle? _wakeEvent;
    private RegisteredWaitHandle? _registeredWait;
    private volatile bool _disposed;

    public bool IsPrimaryInstance { get; private set; }

    public SingleInstanceGuard()
    {
        (_mutexName, _wakeEventName) = SingleInstanceNaming.BuildLockKeys();
    }

    public bool TryAcquirePrimary()
    {
        try
        {
            var mutex = new Mutex(initiallyOwned: true, _mutexName, out var createdNew);
            if (!createdNew)
            {
                try
                {
                    if (mutex.WaitOne(0))
                    {
                        // 上一个实例异常终止留下废弃互斥量，当前进程安全接管主实例身份
                        _mutex = mutex;
                        IsPrimaryInstance = true;
                        EnsureWakeEventCreated();
                        return true;
                    }
                }
                catch (AbandonedMutexException)
                {
                    _mutex = mutex;
                    IsPrimaryInstance = true;
                    EnsureWakeEventCreated();
                    return true;
                }

                mutex.Dispose();
                IsPrimaryInstance = false;
                return false;
            }

            _mutex = mutex;
            IsPrimaryInstance = true;
            EnsureWakeEventCreated();
            return true;
        }
        catch
        {
            IsPrimaryInstance = true;
            return true;
        }
    }

    private void EnsureWakeEventCreated()
    {
        try
        {
            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, _wakeEventName);
        }
        catch
        {
        }
    }

    public void SignalPrimaryInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(_wakeEventName, out var existing))
            {
                using (existing)
                {
                    existing.Set();
                }
            }
        }
        catch
        {
        }
    }

    public void StartListening(Action onActivate)
    {
        if (!IsPrimaryInstance || _wakeEvent is null || _disposed) return;
        try
        {
            _registeredWait = ThreadPool.RegisterWaitForSingleObject(
                _wakeEvent,
                (state, timedOut) =>
                {
                    if (timedOut || _disposed) return;
                    if (state is Action cb)
                    {
                        try { cb(); } catch { }
                    }
                },
                onActivate,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _registeredWait?.Unregister(null); } catch { }
        _registeredWait = null;

        try { _wakeEvent?.Dispose(); } catch { }
        _wakeEvent = null;

        if (_mutex is not null)
        {
            try
            {
                if (IsPrimaryInstance) _mutex.ReleaseMutex();
            }
            catch { }
            try { _mutex.Dispose(); } catch { }
            _mutex = null;
        }
    }
}
