import Foundation
import Combine

/// 单条任务的独立轻量进度观察模型（仅被单卡内的 TaskProgressMicroView 订阅，隔离高频 250ms 刷新）。
@MainActor
final class TaskProgressModel: ObservableObject {
    @Published var progress: Float = 0
    @Published var downloadedBytes: Int64 = 0
    @Published var totalBytes: Int64 = 0
    @Published var speedBytesPerSec: Double = 0
    @Published var etaSeconds: Double? = nil
    @Published var stageText: String = ""

    fileprivate var lastSampleTime: TimeInterval = 0
    fileprivate var lastSampleBytes: Int64 = 0
    fileprivate var lastPublishTime: TimeInterval = 0

    func reset(progress initialProgress: Float = 0, stage: String = "") {
        progress = initialProgress
        downloadedBytes = 0
        totalBytes = 0
        speedBytesPerSec = 0
        etaSeconds = nil
        stageText = stage
        lastSampleTime = 0
        lastSampleBytes = 0
        lastPublishTime = 0
    }

    var bytesSummary: String {
        guard totalBytes > 0 else {
            return downloadedBytes > 0 ? Self.formatBytes(downloadedBytes) : ""
        }
        return "\(Self.formatBytes(downloadedBytes)) / \(Self.formatBytes(totalBytes))"
    }

    var speedText: String {
        guard speedBytesPerSec > 1024 else { return "" }
        return Self.formatSpeed(speedBytesPerSec)
    }

    var etaText: String {
        guard let seconds = etaSeconds, seconds.isFinite, seconds >= 1, seconds < 86_400 else { return "" }
        let total = Int(seconds.rounded())
        let h = total / 3600
        let m = (total % 3600) / 60
        let s = total % 60
        if h > 0 { return String(format: "%d:%02d:%02d", h, m, s) }
        if m > 0 { return String(format: "%d:%02d", m, s) }
        return "\(s)s"
    }

    static func formatBytes(_ bytes: Int64) -> String {
        let mb = Double(max(0, bytes)) / (1024.0 * 1024.0)
        if mb >= 1024.0 {
            return String(format: "%.2f GB", mb / 1024.0)
        }
        if mb >= 10.0 {
            return String(format: "%.1f MB", mb)
        }
        if mb >= 0.1 {
            return String(format: "%.2f MB", mb)
        }
        let kb = Double(max(0, bytes)) / 1024.0
        return String(format: "%.0f KB", kb)
    }

    static func formatSpeed(_ bytesPerSec: Double) -> String {
        let mb = bytesPerSec / (1024.0 * 1024.0)
        if mb >= 1.0 {
            return String(format: "%.1f MB/s", mb)
        }
        return String(format: "%.0f KB/s", max(1.0, bytesPerSec / 1024.0))
    }
}

/// 聚合活跃下载摘要（仅被首页条件速率条与底栏徽标观察，避免速率变化触发表单或任务列表重绘）。
@MainActor
final class ActiveTransferSummary: ObservableObject {
    @Published var activeCount: Int = 0
    @Published var totalSpeedBytesPerSec: Double = 0

    var formattedSpeed: String {
        totalSpeedBytesPerSec > 1024 ? TaskProgressModel.formatSpeed(totalSpeedBytesPerSec) : ""
    }
}

/// 全局任务进度局部刷新调度器（250ms 节流窗口 + EWMA 实时速率估算 + 内存自动清理）。
@MainActor
final class TaskProgressStore {
    static let shared = TaskProgressStore()

    let aggregate = ActiveTransferSummary()
    private var models: [String: TaskProgressModel] = [:]
    private var activeTaskIds = Set<String>()
    private var lastAggregatePublish: TimeInterval = 0

    func model(for taskId: String, initialProgress: Float = 0, initialStage: String = "") -> TaskProgressModel {
        if let existing = models[taskId] {
            return existing
        }
        let created = TaskProgressModel()
        created.progress = initialProgress
        created.stageText = initialStage
        models[taskId] = created
        return created
    }

    func updateStage(taskId: String, progress: Float, stage: String) {
        let entry = model(for: taskId)
        let now = ProcessInfo.processInfo.systemUptime
        let clamped = max(0, min(100, progress))
        if clamped < 98, now - entry.lastPublishTime < 0.25, abs(clamped - entry.progress) < 1.5, entry.stageText == stage {
            return
        }
        entry.lastPublishTime = now
        entry.progress = clamped
        entry.stageText = stage
        if clamped >= 85 {
            entry.speedBytesPerSec = 0
            entry.etaSeconds = nil
        }
        refreshAggregateSpeed(force: false)
    }

    /// 由 BackgroundTransfer 在 URLSession 真实字节回调中触发，计算 EWMA 速率与剩余 ETA。
    func recordTransfer(taskId: String, totalBytesWritten: Int64, totalBytesExpected: Int64) {
        let entry = model(for: taskId)
        let now = ProcessInfo.processInfo.systemUptime
        if entry.lastSampleTime > 0 {
            let dt = now - entry.lastSampleTime
            if dt >= 0.25 {
                let delta = max(0, totalBytesWritten - entry.lastSampleBytes)
                let instant = Double(delta) / dt
                entry.speedBytesPerSec = entry.speedBytesPerSec > 0
                    ? entry.speedBytesPerSec * 0.65 + instant * 0.35
                    : instant
                entry.lastSampleTime = now
                entry.lastSampleBytes = totalBytesWritten
            } else {
                return
            }
        } else {
            entry.lastSampleTime = now
            entry.lastSampleBytes = totalBytesWritten
        }

        entry.downloadedBytes = max(0, totalBytesWritten)
        entry.totalBytes = max(0, totalBytesExpected)
        if totalBytesExpected > 0, entry.speedBytesPerSec > 512 {
            let remaining = max(0, totalBytesExpected - totalBytesWritten)
            entry.etaSeconds = Double(remaining) / entry.speedBytesPerSec
        } else {
            entry.etaSeconds = nil
        }
        refreshAggregateSpeed(force: false)
    }

    func finish(taskId: String, progress: Float, stage: String = "") {
        guard let entry = models[taskId] else { return }
        entry.progress = max(0, min(100, progress))
        entry.speedBytesPerSec = 0
        entry.etaSeconds = nil
        entry.stageText = stage
        refreshAggregateSpeed(force: true)
    }

    func syncTasks(_ tasks: [DownloadTask]) {
        let liveIds = Set(tasks.map(\.id))
        activeTaskIds = Set(tasks.compactMap { task in
            [.pending, .analyzing, .downloading, .processing].contains(task.status) ? task.id : nil
        })
        // 清理已移除任务的孤立进度模型，防止长期运行内存泄漏。
        for key in models.keys where !liveIds.contains(key) {
            models.removeValue(forKey: key)
        }
        for task in tasks where !activeTaskIds.contains(task.id) {
            if let entry = models[task.id] {
                if entry.speedBytesPerSec != 0 { entry.speedBytesPerSec = 0 }
                if entry.etaSeconds != nil { entry.etaSeconds = nil }
                if task.status == .completed && entry.progress != 100 {
                    entry.progress = 100
                }
            }
        }
        if aggregate.activeCount != activeTaskIds.count {
            aggregate.activeCount = activeTaskIds.count
        }
        refreshAggregateSpeed(force: true)
    }

    private func refreshAggregateSpeed(force: Bool) {
        let now = ProcessInfo.processInfo.systemUptime
        if !force && now - lastAggregatePublish < 0.25 { return }
        lastAggregatePublish = now
        let total = activeTaskIds.reduce(0.0) { partial, id in
            partial + (models[id]?.speedBytesPerSec ?? 0)
        }
        if abs(aggregate.totalSpeedBytesPerSec - total) > 512 || (total == 0 && aggregate.totalSpeedBytesPerSec != 0) {
            aggregate.totalSpeedBytesPerSec = total
        }
    }
}
