import Foundation
import Combine

/// 单条任务的独立轻量进度观察模型（仅被单卡内的 TaskProgressMicroView 订阅，隔离高频 250ms 刷新）。
@MainActor
final class TaskProgressModel: ObservableObject {
    fileprivate struct Values: Equatable {
        var progress: Float = 0
        var downloadedBytes: Int64 = 0
        var totalBytes: Int64 = 0
        var speedBytesPerSec: Double = 0
        var etaSeconds: Double? = nil
        var stageText = ""
    }

    @Published private var values = Values()
    var progress: Float { values.progress }
    var downloadedBytes: Int64 { values.downloadedBytes }
    var totalBytes: Int64 { values.totalBytes }
    var speedBytesPerSec: Double { values.speedBytesPerSec }
    var etaSeconds: Double? { values.etaSeconds }
    var stageText: String { values.stageText }

    // 一次采样只发布一个完整状态，避免卡片短暂显示新字节数和旧速率。
    fileprivate func update(_ change: (inout Values) -> Void) {
        var next = values
        change(&next)
        if next != values { values = next }
    }

    fileprivate var lastSampleTime: TimeInterval = 0
    fileprivate var lastSampleBytes: Int64 = 0
    fileprivate var lastPublishTime: TimeInterval = 0

    func reset(progress initialProgress: Float = 0, stage: String = "") {
        update { $0 = Values(progress: initialProgress, stageText: stage) }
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
    private var runningStatuses: [String: TaskStatus] = [:]

    func runningStatus(for id: String) -> TaskStatus? {
        runningStatuses[id]
    }

    private var lastAggregatePublish: TimeInterval = 0

    func model(for taskId: String, initialProgress: Float = 0, initialStage: String = "") -> TaskProgressModel {
        if let existing = models[taskId] {
            return existing
        }
        let created = TaskProgressModel()
        created.reset(progress: initialProgress, stage: initialStage)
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
        entry.update {
            $0.progress = clamped
            $0.stageText = stage
            if clamped >= 85 {
                $0.speedBytesPerSec = 0
                $0.etaSeconds = nil
            }
        }
        refreshAggregateSpeed(force: false)
    }

    /// 由 BackgroundTransfer 在 URLSession 真实字节回调中触发，计算 EWMA 速率与剩余 ETA。
    func recordTransfer(taskId: String, totalBytesWritten: Int64, totalBytesExpected: Int64) {
        let entry = model(for: taskId)
        let now = ProcessInfo.processInfo.systemUptime
        let written = max(0, totalBytesWritten)
        let total = max(0, totalBytesExpected)
        var speed = entry.speedBytesPerSec
        if entry.lastSampleTime > 0 {
            let dt = now - entry.lastSampleTime
            guard dt >= 0.25 || (total > 0 && written >= total) || written < entry.lastSampleBytes else { return }
            if written < entry.lastSampleBytes {
                speed = 0
            } else if dt >= 0.25 {
                let instant = Double(written - entry.lastSampleBytes) / dt
                speed = speed > 0 ? speed * 0.65 + instant * 0.35 : instant
            }
        }
        entry.lastSampleTime = now
        entry.lastSampleBytes = written
        entry.update {
            $0.downloadedBytes = written
            $0.totalBytes = total
            $0.speedBytesPerSec = speed
            $0.etaSeconds = total > written && speed > 512 ? Double(total - written) / speed : nil
        }
        refreshAggregateSpeed(force: false)
    }

    func finish(taskId: String, progress: Float, stage: String = "") {
        guard let entry = models[taskId] else { return }
        entry.update {
            $0.progress = max(0, min(100, progress))
            $0.speedBytesPerSec = 0
            $0.etaSeconds = nil
            $0.stageText = stage
        }
        refreshAggregateSpeed(force: true)
    }

    func syncTasks(_ tasks: [DownloadTask]) {
        var liveIds = Set<String>()
        liveIds.reserveCapacity(tasks.count)
        var activeCount = 0
        runningStatuses.removeAll(keepingCapacity: true)
        for task in tasks {
            guard liveIds.insert(task.id).inserted else { continue }
            switch task.status {
            case .pending, .analyzing:
                activeCount += 1
            case .downloading, .processing:
                activeCount += 1
                runningStatuses[task.id] = task.status
            default:
                models[task.id]?.update {
                    $0.speedBytesPerSec = 0
                    $0.etaSeconds = nil
                    if task.status == .completed { $0.progress = 100 }
                }
            }
        }
        for key in models.keys where !liveIds.contains(key) {
            models.removeValue(forKey: key)
        }
        if aggregate.activeCount != activeCount {
            aggregate.activeCount = activeCount
        }
        refreshAggregateSpeed(force: true)
    }

    private func refreshAggregateSpeed(force: Bool) {
        let now = ProcessInfo.processInfo.systemUptime
        if !force && now - lastAggregatePublish < 0.25 { return }
        lastAggregatePublish = now
        let total = runningStatuses.keys.reduce(0.0) { partial, id in
            partial + (models[id]?.speedBytesPerSec ?? 0)
        }
        if abs(aggregate.totalSpeedBytesPerSec - total) > 512 || (total == 0 && aggregate.totalSpeedBytesPerSec != 0) {
            aggregate.totalSpeedBytesPerSec = total
        }
    }
}
