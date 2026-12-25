package com.omni.downloader.core.scheduler

import java.util.concurrent.atomic.AtomicBoolean

/**
 * 代表一次受 Android 全局资源预算约束的扩展执行租约。
 * 释放逻辑幂等，确保正常返回、取消或异常路径均准确归还槽位。
 */
class ExecutionLease internal constructor(
    val leaseId: String,
    val category: ResourceCategory,
    val priority: TaskPriority,
    internal val holdsGlobalSlot: Boolean,
    internal val holdsCategorySlot: Boolean,
    internal val ownerThreadId: Long = Thread.currentThread().id,
    val acquiredAtMs: Long = System.currentTimeMillis(),
    private val releaseFn: (ExecutionLease) -> Unit,
) : AutoCloseable {
    private val released = AtomicBoolean(false)

    val isReleased: Boolean get() = released.get()

    fun release() {
        if (released.compareAndSet(false, true)) {
            releaseFn(this)
        }
    }

    override fun close() {
        release()
    }
}
