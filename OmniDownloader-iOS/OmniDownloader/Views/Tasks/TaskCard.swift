import SwiftUI
import QuickLook

/// 任务卡片（对齐 Android 版结构 × FlClash 极简无彩色视觉）：
/// 66×48pt 同心圆角封面 + 规格角标、独立 4pt 微组件进度区、细线分隔底部胶囊操作行。
@MainActor
struct TaskCard: View {
    let task: DownloadTask
    var isSelecting: Bool = false
    var isSelected: Bool = false
    var onToggleSelect: (() -> Void)? = nil
    var onDirectRemove: (([DownloadTask]) -> Void)? = nil
    var onNotice: ((String) -> Void)? = nil

    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @AppStorage("omni.language") private var language = "system"
    @State private var confirmPermanentDelete = false
    @State private var preview = false
    @State private var share = false
    @State private var copied = false
    @State private var savingAlbum = false
    @State private var cachedFile: (path: String, bytes: Int64)?

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }
    private var isActive: Bool { [.pending, .analyzing, .downloading, .processing].contains(task.status) }
    private var hasHttpSource: Bool {
        let lower = task.url.lowercased()
        return lower.hasPrefix("http://") || lower.hasPrefix("https://")
    }
    private var canSaveToAlbum: Bool {
        task.status == .completed && task.localFilePath != nil && ![.audioOnly, .imageZip].contains(task.downloadType)
    }

    private var specCornerBadge: String {
        switch task.downloadType {
        case .gif: return "GIF"
        case .audioOnly: return task.audioFormat.rawValue.uppercased()
        case .imageZip:
            let n = task.selectedImageIds?.count ?? 0
            return n > 1 ? "\(n)P" : "ZIP"
        case .image: return "IMG"
        case .cover: return "JPG"
        default:
            if let h = task.selectedHeight, let w = task.selectedWidth, min(w, h) > 0 {
                let short = min(w, h)
                if short >= 4320 { return "8K" }
                if short >= 2160 { return "4K" }
                return "\(short)p"
            }
            let upper = task.selectedResolution.uppercased()
            if upper.contains("8K") || upper.contains("4320") { return "8K" }
            if upper.contains("4K") || upper.contains("2160") { return "4K" }
            if upper.contains("1440") { return "2K" }
            if upper.contains("1080") { return "1080p" }
            if upper.contains("720") { return "720p" }
            return task.videoContainer?.uppercased() ?? "MP4"
        }
    }

    private var fallbackMediaIcon: String {
        switch task.downloadType {
        case .audioOnly: return "music.note"
        case .gif: return "sparkles.rectangle.stack"
        case .image, .cover: return "photo"
        case .imageZip: return "doc.zipper"
        default: return "film"
        }
    }

    private var metaLine: String {
        var parts: [String] = []
        let site = task.imagePlatform ?? OmniPlatform.detect(task.url)
        if !site.isEmpty { parts.append(L(site)) }
        if task.downloadType == .audioOnly {
            parts.append(task.audioFormat.rawValue.uppercased())
        } else if task.downloadType == .gif {
            parts.append("GIF")
        } else if let container = task.videoContainer, !container.isEmpty, container != "auto" {
            parts.append(container.uppercased())
        } else if task.downloadType == .imageZip {
            parts.append("ZIP")
        }
        let size = task.localFilePath.flatMap { path in
            cachedFile?.path == path ? cachedFile?.bytes : TaskFileSizeCache.shared.cachedSize(for: path)
        }
        if let size = size, size > 0 {
            parts.append(TaskProgressModel.formatBytes(size))
        } else if !task.selectedResolution.isEmpty && task.selectedResolution != "自适应最高画质 (推荐)" {
            parts.append(L(task.selectedResolution))
        }
        return parts.joined(separator: " · ")
    }

    var body: some View {
        HStack(alignment: .center, spacing: 10) {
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
                    .frame(width: 28, height: 28)
                }
                .buttonStyle(.plain)
                .transition(reduceMotion ? .opacity : .scale(scale: 0.75).combined(with: .opacity))
            }

            VStack(alignment: .leading, spacing: 10) {
                // 1. 顶部信息区：66×48pt 同心圆角封面 + 单行标题与元信息 + 右上角状态胶囊
                HStack(alignment: .top, spacing: 11) {
                    thumbnailView

                    VStack(alignment: .leading, spacing: 4) {
                        HStack(alignment: .firstTextBaseline, spacing: 8) {
                            Text(task.title)
                                .font(.subheadline.weight(.semibold))
                                .foregroundColor(OmniPalette.onSurface)
                                .lineLimit(1)
                                .truncationMode(.tail)

                            Spacer(minLength: 4)

                            TaskStatusBadgeMicroView(task: task, language: language)
                        }

                        Text(metaLine)
                            .font(.caption2.monospacedDigit())
                            .foregroundColor(OmniPalette.secondary)
                            .lineLimit(1)
                    }
                }

                // 2. 独立线性进度区（仅未完成态展示，内部微组件隔离高频刷新）
                if task.status != .completed {
                    TaskProgressMicroView(task: task, language: language)
                }

                // 3. 底部细线分隔胶囊操作行
                if !isSelecting {
                    Rectangle()
                        .fill(OmniPalette.hairline)
                        .frame(height: max(0.5, OmniRadius.hairline))

                    actionRow
                }
            }
        }
        .padding(12)
        .omniCard(radius: OmniRadius.card)
        .contentShape(RoundedRectangle(cornerRadius: OmniRadius.card, style: .continuous))
        .onTapGesture {
            if isSelecting {
                OmniHaptics.selection()
                onToggleSelect?()
            }
        }
        .contextMenu {
            if task.status == .completed, task.localFilePath != nil {
                Button(role: .destructive) {
                    confirmPermanentDelete = true
                } label: {
                    Label(L("永久删除本地文件"), systemImage: "trash.slash")
                }
            }
            if hasHttpSource {
                Button {
                    copySourceLink()
                } label: {
                    Label(L("复制链接"), systemImage: "link")
                }
            }
        }
        .confirmationDialog(L("永久删除本地文件后无法撤销"), isPresented: $confirmPermanentDelete, titleVisibility: .visible) {
            Button(L("删除文件与记录"), role: .destructive) {
                DownloadManager.shared.deleteTask(id: task.id, deleteFile: true)
            }
            Button(L("取消"), role: .cancel) {}
        }
        .task(id: task.localFilePath) {
            guard let path = task.localFilePath, !path.isEmpty else {
                cachedFile = nil
                return
            }
            let bytes = await TaskFileSizeCache.shared.resolve(path: path)
            guard !Task.isCancelled else { return }
            cachedFile = bytes.map { (path, $0) }
        }
        .sheet(isPresented: $preview) {
            if let path = task.localFilePath {
                FilePreviewSheet(url: URL(fileURLWithPath: path), downloadType: task.downloadType)
            }
        }
        .sheet(isPresented: $share) {
            if let path = task.localFilePath {
                MediaShareSheet(items: [URL(fileURLWithPath: path)])
            }
        }
    }

    private var thumbnailView: some View {
        ZStack(alignment: .bottomTrailing) {
            if !task.thumbnailUrl.isEmpty {
                OmniRemoteImage(
                    url: task.thumbnailUrl,
                    site: task.imagePlatform ?? OmniPlatform.detect(task.url),
                    maxPixelSize: 220
                )
            } else {
                ZStack {
                    OmniPalette.surfaceVariant
                    Image(systemName: fallbackMediaIcon)
                        .font(.system(size: 18, weight: .light))
                        .foregroundColor(OmniPalette.secondary)
                }
            }

            Text(specCornerBadge)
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
    }

    @ViewBuilder
    private var actionRow: some View {
        HStack(spacing: 6) {
            if isActive {
                pillButton(title: L("暂停"), icon: "pause.fill", style: .secondary) {
                    DownloadManager.shared.pauseTask(id: task.id)
                }
                if hasHttpSource {
                    copyLinkPill
                }
                Spacer(minLength: 4)
                pillButton(title: L("取消"), icon: "xmark", style: .subtle) {
                    DownloadManager.shared.cancelTask(id: task.id)
                }
            } else if task.status == .paused {
                pillButton(title: L("继续下载"), icon: "play.fill", style: .primary) {
                    DownloadManager.shared.resumeTask(id: task.id)
                }
                if hasHttpSource {
                    copyLinkPill
                }
                Spacer(minLength: 4)
                pillButton(title: L("取消"), icon: "xmark", style: .subtle) {
                    DownloadManager.shared.cancelTask(id: task.id)
                }
            } else if task.status == .completed {
                if task.localFilePath != nil {
                    let isVisual = [.image, .gif, .cover].contains(task.downloadType)
                    pillButton(title: L(isVisual ? "预览" : "播放"), icon: isVisual ? "eye.fill" : "play.fill", style: .primary) {
                        preview = true
                    }
                    if canSaveToAlbum {
                        pillButton(title: L(savingAlbum ? "保存中" : "保存相册"), icon: "square.and.arrow.down", style: .secondary) {
                            saveToPhotos()
                        }
                        .disabled(savingAlbum)
                    }
                    pillButton(title: L("分享"), icon: "square.and.arrow.up", style: .secondary) {
                        share = true
                    }
                }
                Spacer(minLength: 4)
                pillButton(title: L("删除"), icon: "trash", style: .destructive) {
                    triggerDirectRemove()
                }
            } else {
                // 失败 / 等待验证 / 已取消
                pillButton(title: L(task.status == .waitingForAuth ? "验证重试" : "重试下载"), icon: "arrow.clockwise", style: .primary) {
                    DownloadManager.shared.retryTask(id: task.id)
                }
                if hasHttpSource {
                    copyLinkPill
                }
                Spacer(minLength: 4)
                pillButton(title: L("删除"), icon: "trash", style: .destructive) {
                    triggerDirectRemove()
                }
            }
        }
    }

    private var copyLinkPill: some View {
        pillButton(title: L(copied ? "已复制" : "复制链接"), icon: copied ? "checkmark" : "link", style: .secondary) {
            copySourceLink()
        }
    }

    private enum PillStyle { case primary, secondary, subtle, destructive }

    private func pillButton(title: String, icon: String, style: PillStyle, action: @escaping () -> Void) -> some View {
        let fg: Color
        let bg: Color
        let border: Color
        switch style {
        case .primary:
            fg = OmniPalette.onPrimary
            bg = OmniPalette.primary
            border = .clear
        case .secondary:
            fg = OmniPalette.onSurface
            bg = OmniPalette.surfaceVariant
            border = OmniPalette.hairline
        case .subtle:
            fg = OmniPalette.secondary
            bg = .clear
            border = OmniPalette.hairline
        case .destructive:
            fg = OmniPalette.error
            bg = OmniPalette.error.opacity(0.08)
            border = OmniPalette.error.opacity(0.18)
        }

        return Button {
            OmniHaptics.lightTap()
            action()
        } label: {
            HStack(spacing: 4) {
                Image(systemName: icon)
                    .font(.system(size: 10.5, weight: .semibold))
                Text(title)
                    .font(.caption2.weight(.semibold))
                    .lineLimit(1)
            }
            .foregroundColor(fg)
            .padding(.horizontal, 9)
            .frame(minHeight: 28)
            .background(bg, in: RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous)
                    .stroke(border, lineWidth: max(0.5, OmniRadius.hairline))
            )
        }
        .buttonStyle(OmniFluidPressStyle(scale: 0.95))
    }

    private func copySourceLink() {
        UIPasteboard.general.string = task.url
        OmniHaptics.success()
        copied = true
        Task {
            try? await Task.sleep(nanoseconds: 1_500_000_000)
            copied = false
        }
    }

    private func saveToPhotos() {
        guard !savingAlbum, let path = task.localFilePath else { return }
        savingAlbum = true
        let fileUrl = URL(fileURLWithPath: path)
        let isImage = [.image, .gif, .cover].contains(task.downloadType)
        Task {
            defer { savingAlbum = false }
            do {
                if isImage {
                    try await MediaSaver.shared.saveImageToAlbum(fileUrl: fileUrl)
                } else {
                    try await MediaSaver.shared.saveVideoToAlbum(fileUrl: fileUrl)
                }
                OmniHaptics.success()
                onNotice?(L("已保存到系统相册"))
            } catch {
                OmniHaptics.warning()
                onNotice?(error.localizedDescription)
            }
        }
    }

    private func triggerDirectRemove() {
        if let onDirectRemove = onDirectRemove {
            onDirectRemove([task])
        } else {
            DownloadManager.shared.deleteTask(id: task.id, deleteFile: false)
        }
    }
}

struct FilePreview: UIViewControllerRepresentable {
    let url: URL
    var downloadType: DownloadType = .videoWithAudio

    func makeCoordinator() -> Coordinator { Coordinator(url, downloadType: downloadType) }
    func makeUIViewController(context: Context) -> QLPreviewController {
        let view = QLPreviewController()
        view.dataSource = context.coordinator
        return view
    }
    func updateUIViewController(_ view: QLPreviewController, context: Context) {}
    static func dismantleUIViewController(_ controller: QLPreviewController, coordinator: Coordinator) {
        coordinator.folder?.stopAccessingSecurityScopedResource()
    }

    final class Coordinator: NSObject, QLPreviewControllerDataSource {
        let url: URL
        var folder: URL?
        init(_ url: URL, downloadType: DownloadType) {
            self.url = url
            super.init()
            let resolved = AppSettings.resolveExportBookmark(for: downloadType)
            if let data = resolved.data {
                var stale = false
                if let root = try? URL(resolvingBookmarkData: data, options: [], relativeTo: nil, bookmarkDataIsStale: &stale),
                   root.startAccessingSecurityScopedResource() {
                    folder = root
                }
            }
        }
        func numberOfPreviewItems(in controller: QLPreviewController) -> Int { 1 }
        func previewController(_ controller: QLPreviewController, previewItemAt index: Int) -> QLPreviewItem { url as NSURL }
    }
}

struct FilePreviewSheet: View {
    let url: URL
    var downloadType: DownloadType = .videoWithAudio
    @Environment(\.presentationMode) private var presentation

    var body: some View {
        FilePreview(url: url, downloadType: downloadType)
            .overlay(alignment: .topTrailing) {
                Button {
                    presentation.wrappedValue.dismiss()
                } label: {
                    Image(systemName: "xmark.circle.fill")
                        .font(.title2)
                        .foregroundColor(OmniPalette.onSurface)
                        .padding(8)
                        .background(.ultraThinMaterial, in: Circle())
                }
                .padding(12)
                .accessibilityLabel(OmniLocalization.text("关闭"))
            }
    }
}
