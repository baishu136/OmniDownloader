package com.omni.downloader.core.scheduler

import com.omni.downloader.core.network.PluginCancelToken
import com.omni.downloader.core.network.PluginCancelledException
import com.omni.downloader.core.network.PluginExecutionDeadline
import com.omni.downloader.core.network.PluginTimeoutException
import java.util.EnumMap
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong
import java.util.concurrent.locks.ReentrantLock
import kotlin.concurrent.withLock

/** 调度器瞬时诊断快照（供扩展中心按需刷新，不开启后台轮询）。 */
data class SchedulerSnapshot(
    val profileTier: ResourceProfileTier,
    val globalActive: Int,
    val globalLimit: Int,
    val activeByCategory: Map<ResourceCategory, Int>,
    val limitByCategory: Map<ResourceCategory, Int>,
    val waitingCount: Int,
    val pluginCacheBudgetBytes: Long,
    val totalGranted: Long,
    val totalCancelled: Long,
    val totalTimedOut: Long,
)

/**
 * Android 统一扩展资源调度器：
 * 1. 全局槽位 + 分类槽位双重约束（杜绝多类并发同时触顶导致峰值叠加）；
 * 2. 6 级优先级调度 + 等待老化加权（防止低优先级任务永久饥饿）；
 * 3. 线程级嵌套重入保护（ANALYZE -> JS_PLUGIN -> PLUGIN_HTTP 绝不二次争抢全局槽位，零死锁）；
 * 4. 完整支持 PluginCancelToken 即时唤醒取消与 PluginExecutionDeadline 剩余期限继承。
 */
class ExtensionScheduler(
    initialBudget: ResourceBudget = ResourceBudget.DEFAULT_BALANCED,
    private val agingStepMs: Long = 1_500L,
) {
    private val lock = ReentrantLock()
    private val slotAvailable = lock.newCondition()
    private val leaseSeq = AtomicLong(0L)
    private val waiterSeq = AtomicLong(0L)

    @Volatile
    private var budget: ResourceBudget = initialBudget

    private var globalActive: Int = 0
    private val categoryActive = EnumMap<ResourceCategory, Int>(ResourceCategory::class.java).apply {
        ResourceCategory.entries.forEach { put(it, 0) }
    }
    private val waiters = mutableListOf<Waiter>()
    private var totalGranted: Long = 0L
    private var totalCancelled: Long = 0L
    private var totalTimedOut: Long = 0L

    // 跟踪当前线程已持有的全局/分类租约深度，彻底防止同线程嵌套申请发生死锁
    private val threadGlobalDepth = ThreadLocal.withInitial { 0 }
    private val threadCategoryDepth = ThreadLocal.withInitial {
        EnumMap<ResourceCategory, Int>(ResourceCategory::class.java).apply {
            ResourceCategory.entries.forEach { put(it, 0) }
        }
    }

    private data class Waiter(
        val id: Long,
        val category: ResourceCategory,
        val priority: TaskPriority,
        val needGlobal: Boolean,
        val enqueuedNanos: Long,
    ) {
        fun effectiveScore(nowNanos: Long, agingStepMs: Long): Double {
            val waitedMs = TimeUnit.NANOSECONDS.toMillis((nowNanos - enqueuedNanos).coerceAtLeast(0L))
            val ageBonus = if (agingStepMs > 0L) waitedMs.toDouble() / agingStepMs.toDouble() else 0.0
            return priority.rank.toDouble() - ageBonus
        }
    }

    fun currentBudget(): ResourceBudget = budget

    internal fun currentThreadHoldsGlobalSlot(): Boolean = (threadGlobalDepth.get() ?: 0) > 0

    fun updateBudget(newBudget: ResourceBudget) {
        lock.withLock {
            budget = newBudget
            slotAvailable.signalAll()
        }
    }

    fun acquire(
        category: ResourceCategory,
        priority: TaskPriority = TaskPriority.USER_ANALYZE,
        deadline: PluginExecutionDeadline? = null,
        cancelToken: PluginCancelToken? = null,
        timeoutMs: Long = 15_000L,
        requireGlobalSlot: Boolean? = null,
    ): ExecutionLease {
        cancelToken?.throwIfCancelled()
        val effDeadline = deadline ?: PluginExecutionDeadline(timeoutMs)
        effDeadline.check(cancelToken, "scheduler:${category.key}")

        val currentGlobalDepth = threadGlobalDepth.get() ?: 0
        val catDepthMap = threadCategoryDepth.get()!!
        val currentCatDepth = catDepthMap[category] ?: 0

        // 若同一线程已持有同一类别租约，直接授予重入租约（不重复占槽，杜绝自死锁）
        if (currentCatDepth > 0) {
            catDepthMap[category] = currentCatDepth + 1
            return ExecutionLease(
                leaseId = "lease_re_${leaseSeq.incrementAndGet()}",
                category = category,
                priority = priority,
                holdsGlobalSlot = false,
                holdsCategorySlot = false,
                ownerThreadId = Thread.currentThread().id,
                releaseFn = { lease ->
                    if (Thread.currentThread().id == lease.ownerThreadId) {
                        decrementThreadDepth(category, holdsGlobal = false, reentrantCategory = true)
                    }
                },
            )
        }

        // 若同一线程（或受控跨线程合并委托链）已在外层持有全局槽位（如 ANALYZE 内调用 JS_PLUGIN 或 PLUGIN_HTTP），
        // 内层仅受自身类别槽位约束，不再二次竞争 globalActiveSlots（根除嵌套死锁）
        val needGlobal = requireGlobalSlot ?: (currentGlobalDepth == 0)

        val unregisterCancel = cancelToken?.register {
            lock.withLock { slotAvailable.signalAll() }
        } ?: {}

        val waiter = Waiter(
            id = waiterSeq.incrementAndGet(),
            category = category,
            priority = priority,
            needGlobal = needGlobal,
            enqueuedNanos = System.nanoTime(),
        )

        var granted = false
        try {
            lock.withLock {
                waiters.add(waiter)
                try {
                    while (true) {
                        if (cancelToken?.isCancelled == true) {
                            totalCancelled++
                            throw PluginCancelledException("[CANCELLED] ${cancelToken.reason}")
                        }
                        if (canGrantLocked(waiter)) {
                            if (needGlobal) globalActive++
                            categoryActive[category] = (categoryActive[category] ?: 0) + 1
                            totalGranted++
                            granted = true
                            // 若仍存在空闲槽位及其他等待者，立即唤醒次优等待者，避免白等 200ms 轮询片
                            if (waiters.size > 1 && globalActive < budget.globalActiveSlots) {
                                slotAvailable.signalAll()
                            }
                            break
                        }
                        val remMs = effDeadline.remainingMs()
                        if (remMs <= 0L) {
                            totalTimedOut++
                            throw PluginTimeoutException(
                                "[PLUGIN_ERROR] 扩展调度队列繁忙，获取 ${category.key} 租约超时 (${effDeadline.totalMs}ms)"
                            )
                        }
                        val waitNanos = TimeUnit.MILLISECONDS.toNanos(minOf(remMs, 200L))
                        slotAvailable.awaitNanos(waitNanos)
                    }
                } finally {
                    waiters.remove(waiter)
                }
            }
        } catch (ie: InterruptedException) {
            Thread.currentThread().interrupt()
            lock.withLock { totalCancelled++ }
            throw PluginCancelledException("[CANCELLED] 扩展调度等待被中断")
        } finally {
            unregisterCancel()
        }

        if (!granted) {
            throw PluginTimeoutException("[PLUGIN_ERROR] 未能获取 ${category.key} 租约")
        }

        if (needGlobal) threadGlobalDepth.set(currentGlobalDepth + 1)
        catDepthMap[category] = currentCatDepth + 1

        return ExecutionLease(
            leaseId = "lease_${leaseSeq.incrementAndGet()}",
            category = category,
            priority = priority,
            holdsGlobalSlot = needGlobal,
            holdsCategorySlot = true,
            ownerThreadId = Thread.currentThread().id,
            releaseFn = { lease -> releaseLease(lease) },
        )
    }

    inline fun <T> withLease(
        category: ResourceCategory,
        priority: TaskPriority = TaskPriority.USER_ANALYZE,
        deadline: PluginExecutionDeadline? = null,
        cancelToken: PluginCancelToken? = null,
        timeoutMs: Long = 15_000L,
        block: (ExecutionLease) -> T,
    ): T {
        val lease = acquire(category, priority, deadline, cancelToken, timeoutMs)
        return try {
            block(lease)
        } finally {
            lease.release()
        }
    }

    private fun canGrantLocked(candidate: Waiter): Boolean {
        val b = budget
        val catCount = categoryActive[candidate.category] ?: 0
        if (catCount >= b.limitFor(candidate.category)) return false
        if (candidate.needGlobal && globalActive >= b.globalActiveSlots) return false

        // 公平优先级检查：若存在另一个“当下也可被满足且更紧急（含老化加权）”的等待者，则礼让它先执行
        val now = System.nanoTime()
        val myScore = candidate.effectiveScore(now, agingStepMs)
        for (other in waiters) {
            if (other.id == candidate.id) continue
            val otherCatOk = (categoryActive[other.category] ?: 0) < b.limitFor(other.category)
            val otherGlobalOk = !other.needGlobal || globalActive < b.globalActiveSlots
            if (!otherCatOk || !otherGlobalOk) continue
            val otherScore = other.effectiveScore(now, agingStepMs)
            if (otherScore < myScore - 1e-6 || (kotlin.math.abs(otherScore - myScore) <= 1e-6 && other.id < candidate.id)) {
                return false
            }
        }
        return true
    }

    private fun releaseLease(lease: ExecutionLease) {
        if (Thread.currentThread().id == lease.ownerThreadId) {
            decrementThreadDepth(lease.category, holdsGlobal = lease.holdsGlobalSlot, reentrantCategory = false)
        }
        lock.withLock {
            if (lease.holdsGlobalSlot) {
                globalActive = (globalActive - 1).coerceAtLeast(0)
            }
            if (lease.holdsCategorySlot) {
                val cur = categoryActive[lease.category] ?: 0
                categoryActive[lease.category] = (cur - 1).coerceAtLeast(0)
            }
            slotAvailable.signalAll()
        }
    }

    private fun decrementThreadDepth(category: ResourceCategory, holdsGlobal: Boolean, reentrantCategory: Boolean) {
        if (holdsGlobal) {
            threadGlobalDepth.set(((threadGlobalDepth.get() ?: 1) - 1).coerceAtLeast(0))
        }
        val map = threadCategoryDepth.get()
        if (map != null) {
            val cur = map[category] ?: 0
            map[category] = (cur - 1).coerceAtLeast(0)
        }
        // reentrantCategory 仅递减线程深度，不改动全局/分类信号量
        if (reentrantCategory) return
    }

    fun snapshot(): SchedulerSnapshot = lock.withLock {
        val b = budget
        SchedulerSnapshot(
            profileTier = b.tier,
            globalActive = globalActive,
            globalLimit = b.globalActiveSlots,
            activeByCategory = ResourceCategory.entries.associateWith { categoryActive[it] ?: 0 },
            limitByCategory = ResourceCategory.entries.associateWith { b.limitFor(it) },
            waitingCount = waiters.size,
            pluginCacheBudgetBytes = b.pluginCacheBudgetBytes,
            totalGranted = totalGranted,
            totalCancelled = totalCancelled,
            totalTimedOut = totalTimedOut,
        )
    }
}
