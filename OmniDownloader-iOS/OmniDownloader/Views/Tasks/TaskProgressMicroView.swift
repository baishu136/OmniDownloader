import SwiftUI

/// 单任务独立进度微组件：仅订阅单条 TaskProgressModel，250ms 刷新绝不触发整页列表重绘。
@MainActor
struct TaskProgressMicroView: View {
    let task: DownloadTask
    let language: String
    @ObservedObject private var model: TaskProgressModel
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    init(task: DownloadTask, language: String) {
        self.task = task
        self.language = language
        self._model = ObservedObject(
            wrappedValue: TaskProgressStore.shared.model(
                for: task.id,
                initialProgress: task.progress,
                initialStage: task.eta
            )
        )
    }

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }
    private var isActive: Bool { [.pending, .analyzing, .downloading, .processing].contains(task.status) }
    private var isFailed: Bool { [.failed, .waitingForAuth].contains(task.status) }

    private var effectiveProgress: Float {
        isActive ? max(task.progress, model.progress) : task.progress
    }

    private var fraction: CGFloat {
        CGFloat(max(0, min(100, effectiveProgress))) / 100.0
    }

    private var barFillColor: Color {
        if isFailed { return OmniPalette.error }
        if task.status == .paused { return OmniPalette.warning }
        return OmniPalette.primary
    }

    private var leftReadout: String {
        if isFailed {
            return cleanedErrorText(task.errorMessage ?? L("下载失败"))
        }
        if isActive {
            let summary = model.bytesSummary
            if !summary.isEmpty { return summary }
            if !model.stageText.isEmpty { return L(model.stageText) }
            if !task.eta.isEmpty { return L(task.eta) }
            return L(task.status == .processing ? "处理中" : (task.status == .pending ? "等待中" : "下载中"))
        }
        return L(task.status == .paused ? "已暂停" : "已取消")
    }

    private var rightReadout: String {
        if isFailed {
            return extractErrorCode(task.errorMessage) ?? L("失败")
        }
        if isActive {
            let speed = model.speedText
            let eta = model.etaText
            if !speed.isEmpty && !eta.isEmpty {
                return "\(speed) · \(eta)"
            }
            if !speed.isEmpty { return speed }
            return "\(Int(effectiveProgress))%"
        }
        return "\(Int(effectiveProgress))%"
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 5) {
            // 4pt 圆角水平进度条（纯 GPU scaleEffect 避免 GeometryReader 布局抖动）
            ZStack(alignment: .leading) {
                Capsule()
                    .fill(OmniPalette.surfaceVariant)
                Capsule()
                    .fill(barFillColor)
                    .scaleEffect(x: max(0.001, fraction), y: 1.0, anchor: .leading)
                    .opacity(fraction > 0 ? 1 : 0)
                    .animation(reduceMotion ? nil : .linear(duration: 0.24), value: fraction)
            }
            .frame(height: 4)
            .clipped()

            HStack(spacing: 8) {
                Text(leftReadout)
                    .font(.caption2.monospacedDigit())
                    .foregroundColor(isFailed ? OmniPalette.error : OmniPalette.secondary)
                    .lineLimit(1)
                    .truncationMode(.tail)

                Spacer(minLength: 4)

                Text(rightReadout)
                    .font(.caption2.monospacedDigit().weight(.medium))
                    .foregroundColor(isFailed ? OmniPalette.error : OmniPalette.secondary)
                    .lineLimit(1)
                    .omniNumericTransition()
            }
        }
    }

    private func extractErrorCode(_ message: String?) -> String? {
        guard let message = message, !message.isEmpty else { return nil }
        guard let open = message.firstIndex(of: "["),
              let close = message[open...].firstIndex(of: "]"),
              close > open else { return nil }
        let code = String(message[message.index(after: open)..<close]).trimmingCharacters(in: .whitespaces)
        return code.isEmpty || code.count > 26 ? nil : code
    }

    private func cleanedErrorText(_ message: String) -> String {
        if let open = message.firstIndex(of: "["),
           let close = message[open...].firstIndex(of: "]"),
           close > open {
            let trimmed = message[message.index(after: close)...].trimmingCharacters(in: .whitespacesAndNewlines)
            if !trimmed.isEmpty { return trimmed }
        }
        return message
    }
}

/// 单卡右上角状态胶囊（活跃下载态仅观察单条 TaskProgressModel，避免百分比变化重绘整张卡片）。
@MainActor
struct TaskStatusBadgeMicroView: View {
    let task: DownloadTask
    let language: String
    @ObservedObject private var model: TaskProgressModel

    init(task: DownloadTask, language: String) {
        self.task = task
        self.language = language
        self._model = ObservedObject(
            wrappedValue: TaskProgressStore.shared.model(
                for: task.id,
                initialProgress: task.progress,
                initialStage: task.eta
            )
        )
    }

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }
    private var isActive: Bool { [.pending, .analyzing, .downloading, .processing].contains(task.status) }

    var body: some View {
        let label: String
        let fg: Color
        let bg: Color

        switch task.status {
        case .completed:
            label = L("已完成")
            fg = OmniPalette.success
            bg = OmniPalette.success.opacity(0.12)
        case .failed, .waitingForAuth:
            label = L("失败")
            fg = OmniPalette.error
            bg = OmniPalette.error.opacity(0.12)
        case .paused:
            label = L("已暂停")
            fg = OmniPalette.warning
            bg = OmniPalette.warning.opacity(0.13)
        case .cancelled:
            label = L("已取消")
            fg = OmniPalette.secondary
            bg = OmniPalette.surfaceVariant
        case .pending, .analyzing, .downloading, .processing:
            let pct = Int(max(task.progress, model.progress))
            label = "\(pct)%"
            fg = OmniPalette.onSurface
            bg = OmniPalette.surfaceVariant
        }

        return Text(label)
            .font(.caption2.weight(.semibold).monospacedDigit())
            .foregroundColor(fg)
            .padding(.horizontal, 7)
            .padding(.vertical, 3)
            .background(bg, in: Capsule())
            .omniNumericTransition()
    }
}

struct CollectionProgressSummary {
    let activeEpisode: DownloadTask?
    let failedCount: Int
    private let base: Float
    private let count: Int

    init(_ tasks: [DownloadTask]) {
        let current = tasks.first { $0.status == .downloading || $0.status == .processing }
            ?? tasks.first { $0.status == .pending }
        var sum: Float = 0
        var failures = 0
        for task in tasks {
            if task.status == .failed || task.status == .waitingForAuth { failures += 1 }
            if task.id != current?.id {
                sum += task.status == .completed ? 100 : task.progress
            }
        }
        activeEpisode = current
        failedCount = failures
        base = sum
        count = tasks.count
    }

    func progress(live: Float) -> Float {
        guard count > 0 else { return 0 }
        return (base + (activeEpisode.map { max($0.progress, live) } ?? 0)) / Float(count)
    }
}

@MainActor
struct CollectionProgressMicroView: View {
    private let summary: CollectionProgressSummary
    private var activeEpisode: DownloadTask? { summary.activeEpisode }
    let language: String
    @ObservedObject private var activeModel: TaskProgressModel
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    init(tasks: [DownloadTask], language: String) {
        let summary = CollectionProgressSummary(tasks)
        self.summary = summary
        self.language = language
        if let current = summary.activeEpisode {
            self._activeModel = ObservedObject(
                wrappedValue: TaskProgressStore.shared.model(
                    for: current.id,
                    initialProgress: current.progress,
                    initialStage: current.eta
                )
            )
        } else {
            self._activeModel = ObservedObject(wrappedValue: TaskProgressModel())
        }
    }

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        let pct = summary.progress(live: activeModel.progress)
        let hasFailure = summary.failedCount > 0
        let fraction = CGFloat(max(0, min(100, pct))) / 100.0
        let leftText: String = {
            if let ep = activeEpisode {
                return ep.title
            }
            let failedCount = summary.failedCount
            if failedCount > 0 {
                return OmniLocalization.fmt("%d 项失败，展开可单集重试", failedCount)
            }
            return L("已暂停")
        }()

        let rightText: String = {
            if activeEpisode != nil {
                let speed = activeModel.speedText
                let eta = activeModel.etaText
                if !speed.isEmpty && !eta.isEmpty { return "\(speed) · \(eta)" }
                if !speed.isEmpty { return speed }
            }
            return "\(Int(pct))%"
        }()

        VStack(alignment: .leading, spacing: 5) {
            ZStack(alignment: .leading) {
                Capsule()
                    .fill(OmniPalette.surfaceVariant)
                Capsule()
                    .fill(activeEpisode != nil ? OmniPalette.primary : (hasFailure ? OmniPalette.error : OmniPalette.warning))
                    .scaleEffect(x: max(0.001, fraction), y: 1.0, anchor: .leading)
                    .opacity(fraction > 0 ? 1 : 0)
                    .animation(reduceMotion ? nil : .linear(duration: 0.24), value: fraction)
            }
            .frame(height: 4)
            .clipped()

            HStack(spacing: 8) {
                Text(leftText)
                    .font(.caption2)
                    .foregroundColor(activeEpisode == nil && hasFailure ? OmniPalette.error : OmniPalette.secondary)
                    .lineLimit(1)
                    .truncationMode(.tail)

                Spacer(minLength: 4)

                Text(rightText)
                    .font(.caption2.monospacedDigit().weight(.medium))
                    .foregroundColor(OmniPalette.secondary)
                    .lineLimit(1)
                    .omniNumericTransition()
            }
        }
    }
}

/// 分集抽屉内的单行微进度读数（仅观察单个子集模型）。
@MainActor
struct EpisodeProgressMicroLabel: View {
    let task: DownloadTask
    let language: String
    @ObservedObject private var model: TaskProgressModel

    init(task: DownloadTask, language: String) {
        self.task = task
        self.language = language
        self._model = ObservedObject(
            wrappedValue: TaskProgressStore.shared.model(
                for: task.id,
                initialProgress: task.progress,
                initialStage: task.eta
            )
        )
    }

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        let isActive = [.pending, .analyzing, .downloading, .processing].contains(task.status)
        let text: String
        let color: Color

        switch task.status {
        case .completed:
            text = L("已完成")
            color = OmniPalette.success
        case .failed, .waitingForAuth:
            text = L("失败")
            color = OmniPalette.error
        case .paused:
            text = "\(L("已暂停")) \(Int(task.progress))%"
            color = OmniPalette.warning
        case .cancelled:
            text = L("已取消")
            color = OmniPalette.secondary
        default:
            let pct = Int(max(task.progress, model.progress))
            let speed = model.speedText
            text = speed.isEmpty ? "\(pct)%" : "\(pct)% · \(speed)"
            color = OmniPalette.onSurface
        }

        return Text(text)
            .font(.caption2.monospacedDigit().weight(isActive ? .semibold : .medium))
            .foregroundColor(color)
            .lineLimit(1)
            .omniNumericTransition()
    }
}
