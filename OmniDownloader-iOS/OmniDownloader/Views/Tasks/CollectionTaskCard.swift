import SwiftUI

/// 合集聚合任务卡片（零过冲展开动画 + 数值滚动过渡）。
@MainActor
struct CollectionTaskCard: View {
    let collectionId: String
    let collectionTitle: String
    let tasks: [DownloadTask]
    @EnvironmentObject private var manager: DownloadManager
    @AppStorage("omni.language") private var language = "system"
    @State private var expanded = false
    @State private var deleting = false
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        let totals = tasks.reduce(into: (done: 0, progress: Float(0))) { result, task in
            if task.status == .completed { result.done += 1 }
            result.progress += task.progress
        }
        let done = totals.done
        let averageProgress = totals.progress / Float(max(1, tasks.count))

        VStack(alignment: .leading, spacing: 12) {
            Button {
                OmniHaptics.selection()
                withAnimation(OmniMotion.resolve(OmniMotion.smooth, reduceMotion: reduceMotion)) {
                    expanded.toggle()
                }
            } label: {
                HStack(spacing: 10) {
                    Image(systemName: "square.stack.fill")
                        .foregroundColor(OmniPalette.primary)
                    Text(collectionTitle)
                        .font(.subheadline.weight(.semibold))
                        .foregroundColor(OmniPalette.onSurface)
                        .lineLimit(2)
                    Spacer()
                    Image(systemName: expanded ? "chevron.up" : "chevron.down")
                        .font(.caption.weight(.semibold))
                        .foregroundColor(OmniPalette.secondary)
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)

            HStack {
                Text("\(L("合集")) · \(done)/\(tasks.count)")
                    .omniNumericTransition()
                Spacer()
                Text("\(Int(averageProgress))%")
                    .monospacedDigit()
                    .omniNumericTransition()
            }
            .font(.caption)
            .foregroundColor(OmniPalette.secondary)

            ProgressView(value: Double(averageProgress), total: 100)
                .tint(OmniPalette.primary)

            if let current = tasks.first(where: { [.downloading, .processing].contains($0.status) }) {
                Text(current.title)
                    .font(.caption2)
                    .foregroundColor(OmniPalette.secondary)
                    .lineLimit(1)
            }

            HStack(spacing: 10) {
                Button {
                    OmniHaptics.lightTap()
                    manager.pauseCollection(collectionId: collectionId)
                } label: {
                    Label(L("暂停"), systemImage: "pause.fill")
                        .font(.caption.weight(.semibold))
                        .padding(.horizontal, 12)
                        .padding(.vertical, 6)
                        .background(OmniPalette.primaryContainer, in: Capsule())
                        .foregroundColor(OmniPalette.onPrimaryContainer)
                }
                .buttonStyle(OmniFluidPressStyle())

                Button {
                    OmniHaptics.lightTap()
                    manager.resumeCollection(collectionId: collectionId)
                } label: {
                    Label(L("继续"), systemImage: "play.fill")
                        .font(.caption.weight(.semibold))
                        .padding(.horizontal, 12)
                        .padding(.vertical, 6)
                        .background(OmniPalette.surfaceVariant, in: Capsule())
                        .foregroundColor(OmniPalette.onSurface)
                }
                .buttonStyle(OmniFluidPressStyle())

                Spacer()

                Button {
                    deleting = true
                } label: {
                    Image(systemName: "trash")
                        .font(.subheadline)
                        .foregroundColor(OmniPalette.secondary)
                        .frame(width: 34, height: 34)
                }
                .buttonStyle(OmniFluidPressStyle())
                .accessibilityLabel(L("删除合集"))
            }

            if expanded {
                LazyVStack(spacing: 10) {
                    ForEach(tasks) { TaskCard(task: $0) }
                }
                .transition(reduceMotion ? .opacity : .opacity.combined(with: .move(edge: .top)))
            }
        }
        .padding(14)
        .omniCard(radius: 18)
        .confirmationDialog(L("删除合集"), isPresented: $deleting, titleVisibility: .visible) {
            Button(L("只删除记录"), role: .destructive) { manager.deleteCollection(collectionId: collectionId, deleteFiles: false) }
            Button(L("同时删除文件"), role: .destructive) { manager.deleteCollection(collectionId: collectionId, deleteFiles: true) }
            Button(L("取消"), role: .cancel) {}
        }
    }
}
