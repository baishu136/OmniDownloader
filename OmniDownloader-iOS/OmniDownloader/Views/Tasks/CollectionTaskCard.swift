import SwiftUI

/// 合集聚合任务卡片（对齐 Android 聚合布局 × FlClash 细线视觉 + 零过冲内嵌分集抽屉 + 单集独立重试/取消）。
@MainActor
struct CollectionTaskCard: View {
    let collectionId: String
    let collectionTitle: String
    let tasks: [DownloadTask]
    var isSelecting: Bool = false
    var isSelected: Bool = false
    var onToggleSelect: (() -> Void)? = nil
    var onDirectRemove: (([DownloadTask]) -> Void)? = nil

    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @AppStorage("omni.language") private var language = "system"
    @State private var expanded = false
    @State private var confirmPermanentDelete = false
    @State private var previewTask: DownloadTask?

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    private var doneCount: Int {
        tasks.filter { $0.status == .completed }.count
    }

    private var hasActive: Bool {
        tasks.contains { [.pending, .analyzing, .downloading, .processing].contains($0.status) }
    }

    private var hasFailed: Bool {
        tasks.contains { [.failed, .waitingForAuth].contains($0.status) }
    }

    private var allCompleted: Bool {
        !tasks.isEmpty && doneCount == tasks.count
    }

    private var coverUrl: String {
        tasks.first(where: { !$0.thumbnailUrl.isEmpty })?.thumbnailUrl ?? ""
    }

    private var platformLabel: String {
        guard let first = tasks.first else { return "" }
        return first.imagePlatform ?? OmniPlatform.detect(first.url)
    }

    private var isImageCollection: Bool {
        tasks.first.map { [.image, .imageZip, .cover].contains($0.downloadType) } ?? false
    }

    var body: some View {
        HStack(alignment: .top, spacing: 10) {
            if isSelecting {
                Button {
                    OmniHaptics.selection()
                    onToggleSelect?()
                } label: {
                    ZStack {
                        Circle()
                            .fill(isSelected ? OmniPalette.primary : Color.clear)
                            .frame(width: 22, height: 22)
                        Circle()
                            .stroke(isSelected ? OmniPalette.primary : OmniPalette.outline, lineWidth: 1.5)
                            .frame(width: 22, height: 22)
                        if isSelected {
                            Image(systemName: "checkmark")
                                .font(.system(size: 11, weight: .bold))
                                .foregroundColor(OmniPalette.onPrimary)
                        }
                    }
                    .frame(width: 28, height: 48)
                }
                .buttonStyle(.plain)
                .transition(reduceMotion ? .opacity : .scale(scale: 0.75).combined(with: .opacity))
            }

            VStack(alignment: .leading, spacing: 10) {
                // 1. 顶部合集信息行（轻触整行可平滑展开/收起分集抽屉）
                Button {
                    if isSelecting {
                        OmniHaptics.selection()
                        onToggleSelect?()
                    } else {
                        toggleDrawer()
                    }
                } label: {
                    HStack(alignment: .top, spacing: 11) {
                        ZStack(alignment: .bottomTrailing) {
                            if !coverUrl.isEmpty {
                                OmniRemoteImage(url: coverUrl, site: platformLabel, maxPixelSize: 220)
                            } else {
                                ZStack {
                                    OmniPalette.surfaceVariant
                                    Image(systemName: isImageCollection ? "photo.on.rectangle" : "square.stack")
                                        .font(.system(size: 17, weight: .light))
                                        .foregroundColor(OmniPalette.secondary)
                                }
                            }

                            Text(isImageCollection ? "\(tasks.count)P" : OmniLocalization.fmt("%d集", tasks.count))
                                .font(.system(size: 9, weight: .bold).monospacedDigit())
                                .foregroundColor(.white)
                                .padding(.horizontal, 4.5)
                                .padding(.vertical, 1.5)
                                .background(Color.black.opacity(0.72), in: RoundedRectangle(cornerRadius: 4, style: .continuous))
                                .padding(4)
                        }
                        .frame(width: 66, height: 48)
                        .clipShape(RoundedRectangle(cornerRadius: OmniRadius.inner, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: OmniRadius.inner, style: .continuous)
                                .stroke(OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline))
                        )

                        VStack(alignment: .leading, spacing: 4) {
                            HStack(alignment: .firstTextBaseline, spacing: 8) {
                                Text(collectionTitle)
                                    .font(.subheadline.weight(.semibold))
                                    .foregroundColor(OmniPalette.onSurface)
                                    .lineLimit(1)
                                    .truncationMode(.tail)

                                Spacer(minLength: 4)

                                statusPill
                            }

                            Text("\(L(platformLabel)) · \(L("合集")) · \(OmniLocalization.fmt("%d 项", tasks.count))")
                                .font(.caption2.monospacedDigit())
                                .foregroundColor(OmniPalette.secondary)
                                .lineLimit(1)
                        }
                    }
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)

                // 2. 合集加权总进度与当前子集速率（隔离刷新）
                if !allCompleted {
                    CollectionProgressMicroView(tasks: tasks, language: language)
                }

                // 3. 底部细线操作栏
                if !isSelecting {
                    Rectangle()
                        .fill(OmniPalette.hairline)
                        .frame(height: max(0.5, OmniRadius.hairline))

                    HStack(spacing: 6) {
                        // 展开/收起分集抽屉胶囊
                        Button {
                            toggleDrawer()
                        } label: {
                            HStack(spacing: 4) {
                                Text(expanded ? L("收起分集") : OmniLocalization.fmt("展开分集 (%d)", tasks.count))
                                    .font(.caption2.weight(.semibold).monospacedDigit())
                                Image(systemName: "chevron.down")
                                    .font(.system(size: 9.5, weight: .bold))
                                    .rotationEffect(.degrees(expanded ? 180 : 0))
                            }
                            .foregroundColor(OmniPalette.onSurface)
                            .padding(.horizontal, 9)
                            .frame(minHeight: 28)
                            .background(OmniPalette.surfaceVariant, in: RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous))
                            .overlay(
                                RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous)
                                    .stroke(OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline))
                            )
                        }
                        .buttonStyle(OmniFluidPressStyle())

                        if hasActive {
                            actionPill(title: L("暂停"), icon: "pause.fill", prominent: false) {
                                DownloadManager.shared.pauseCollection(collectionId: collectionId)
                            }
                        } else if !allCompleted {
                            actionPill(title: L("继续下载"), icon: "play.fill", prominent: true) {
                                DownloadManager.shared.resumeCollection(collectionId: collectionId)
                            }
                        }

                        Spacer(minLength: 4)

                        Button {
                            OmniHaptics.lightTap()
                            if let onDirectRemove = onDirectRemove {
                                onDirectRemove(tasks)
                            } else {
                                DownloadManager.shared.deleteCollection(collectionId: collectionId, deleteFiles: false)
                            }
                        } label: {
                            HStack(spacing: 4) {
                                Image(systemName: "trash")
                                    .font(.system(size: 10.5, weight: .semibold))
                                Text(L("删除"))
                                    .font(.caption2.weight(.semibold))
                            }
                            .foregroundColor(OmniPalette.error)
                            .padding(.horizontal, 9)
                            .frame(minHeight: 28)
                            .background(OmniPalette.error.opacity(0.08), in: RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous))
                            .overlay(
                                RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous)
                                    .stroke(OmniPalette.error.opacity(0.18), lineWidth: max(0.5, OmniRadius.hairline))
                            )
                        }
                        .buttonStyle(OmniFluidPressStyle())
                    }
                }

                // 4. 内嵌平滑分集抽屉（零过冲展开，支持每集独立重试/取消/预览）
                if expanded && !isSelecting {
                    VStack(spacing: 0) {
                        ForEach(Array(tasks.enumerated()), id: \.element.id) { idx, ep in
                            if idx > 0 {
                                Rectangle()
                                    .fill(OmniPalette.hairline)
                                    .frame(height: max(0.5, OmniRadius.hairline))
                            }
                            episodeDrawerRow(index: idx + 1, episode: ep)
                        }
                    }
                    .padding(.horizontal, 10)
                    .padding(.vertical, 4)
                    .background(OmniPalette.background.opacity(0.6), in: RoundedRectangle(cornerRadius: OmniRadius.inner, style: .continuous))
                    .overlay(
                        RoundedRectangle(cornerRadius: OmniRadius.inner, style: .continuous)
                            .stroke(OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline))
                    )
                    .transition(reduceMotion ? .opacity : .opacity.combined(with: .offset(y: -4)))
                }
            }
        }
        .padding(12)
        .omniCard(radius: OmniRadius.card)
        .contextMenu {
            if tasks.contains(where: { $0.localFilePath != nil }) {
                Button(role: .destructive) {
                    confirmPermanentDelete = true
                } label: {
                    Label(L("永久删除合集本地文件"), systemImage: "trash.slash")
                }
            }
        }
        .confirmationDialog(L("永久删除合集本地文件后无法撤销"), isPresented: $confirmPermanentDelete, titleVisibility: .visible) {
            Button(L("删除文件与记录"), role: .destructive) {
                DownloadManager.shared.deleteCollection(collectionId: collectionId, deleteFiles: true)
            }
            Button(L("取消"), role: .cancel) {}
        }
        .sheet(item: $previewTask) { ep in
            if let path = ep.localFilePath {
                FilePreviewSheet(url: URL(fileURLWithPath: path), downloadType: ep.downloadType)
            }
        }
    }

    private var statusPill: some View {
        let fg: Color = allCompleted ? OmniPalette.success : (hasFailed && !hasActive ? OmniPalette.error : OmniPalette.onSurface)
        let bg: Color = allCompleted ? OmniPalette.success.opacity(0.12) : (hasFailed && !hasActive ? OmniPalette.error.opacity(0.12) : OmniPalette.surfaceVariant)
        return Text("\(doneCount)/\(tasks.count)")
            .font(.caption2.weight(.semibold).monospacedDigit())
            .foregroundColor(fg)
            .padding(.horizontal, 7)
            .padding(.vertical, 3)
            .background(bg, in: Capsule())
            .omniNumericTransition()
    }

    private func episodeDrawerRow(index: Int, episode: DownloadTask) -> some View {
        let epActive = [.pending, .analyzing, .downloading, .processing].contains(episode.status)
        return HStack(spacing: 8) {
            Text(String(format: "%02d", episode.episodeIndex > 0 ? episode.episodeIndex : index))
                .font(.caption2.monospacedDigit().weight(.semibold))
                .foregroundColor(OmniPalette.secondary)
                .frame(width: 20, alignment: .leading)

            VStack(alignment: .leading, spacing: 2) {
                Text(episode.title)
                    .font(.caption.weight(.medium))
                    .foregroundColor(OmniPalette.onSurface)
                    .lineLimit(1)
                    .truncationMode(.tail)

                EpisodeProgressMicroLabel(task: episode, language: language)
            }

            Spacer(minLength: 4)

            if episode.status == .completed, episode.localFilePath != nil {
                miniEpisodeButton(title: L("预览"), prominent: false) {
                    previewTask = episode
                }
            } else if epActive {
                miniEpisodeButton(title: L("取消"), prominent: false, destructive: true) {
                    DownloadManager.shared.cancelTask(id: episode.id)
                }
            } else {
                miniEpisodeButton(title: L("重试"), prominent: true) {
                    DownloadManager.shared.retryTask(id: episode.id)
                }
            }
        }
        .padding(.vertical, 7)
    }

    private func miniEpisodeButton(title: String, prominent: Bool, destructive: Bool = false, action: @escaping () -> Void) -> some View {
        Button {
            OmniHaptics.lightTap()
            action()
        } label: {
            Text(title)
                .font(.caption2.weight(.semibold))
                .foregroundColor(
                    prominent ? OmniPalette.onPrimary : (destructive ? OmniPalette.error : OmniPalette.onSurface)
                )
                .padding(.horizontal, 8)
                .frame(minHeight: 24)
                .background(
                    prominent ? OmniPalette.primary : (destructive ? OmniPalette.error.opacity(0.08) : OmniPalette.surface),
                    in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                )
                .overlay(
                    RoundedRectangle(cornerRadius: 6, style: .continuous)
                        .stroke(prominent ? Color.clear : OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline))
                )
        }
        .buttonStyle(OmniFluidPressStyle())
    }

    private func actionPill(title: String, icon: String, prominent: Bool, action: @escaping () -> Void) -> some View {
        Button {
            OmniHaptics.lightTap()
            action()
        } label: {
            HStack(spacing: 4) {
                Image(systemName: icon)
                    .font(.system(size: 10.5, weight: .semibold))
                Text(title)
                    .font(.caption2.weight(.semibold))
            }
            .foregroundColor(prominent ? OmniPalette.onPrimary : OmniPalette.onSurface)
            .padding(.horizontal, 9)
            .frame(minHeight: 28)
            .background(
                prominent ? OmniPalette.primary : OmniPalette.surfaceVariant,
                in: RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous)
            )
            .overlay(
                RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous)
                    .stroke(prominent ? Color.clear : OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline))
            )
        }
        .buttonStyle(OmniFluidPressStyle())
    }

    private func toggleDrawer() {
        OmniHaptics.selection()
        withAnimation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion)) {
            expanded.toggle()
        }
    }
}
