import SwiftUI
import QuickLook

/// 任务卡片（对齐 Android 1.0：左侧主操作胶囊按钮，右侧源链接复制、分享与删除图标按钮）。
@MainActor
struct TaskCard: View {
    let task: DownloadTask
    @EnvironmentObject private var manager: DownloadManager
    @AppStorage("omni.language") private var language = "system"
    @State private var deleting = false
    @State private var preview = false
    @State private var share = false
    @State private var copied = false

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }
    private var active: Bool { [.pending, .analyzing, .downloading, .processing].contains(task.status) }
    private var hasHttpSource: Bool {
        let lower = task.url.lowercased()
        return lower.hasPrefix("http://") || lower.hasPrefix("https://")
    }

    private var statusText: String {
        switch task.status {
        case .pending: return "等待中"
        case .analyzing: return "解析中"
        case .downloading: return "下载中"
        case .processing: return "处理中"
        case .completed: return "已完成"
        case .failed: return "失败"
        case .paused: return "已暂停"
        case .cancelled: return "已取消"
        case .waitingForAuth: return "等待验证"
        }
    }

    private var statusColor: Color {
        switch task.status {
        case .completed: return OmniPalette.success
        case .failed, .waitingForAuth: return OmniPalette.error
        case .paused: return OmniPalette.warning
        default: return OmniPalette.secondary
        }
    }

    private var typeLabel: String {
        switch task.downloadType {
        case .videoWithAudio, .auto: return "视频"
        case .videoOnly: return "纯画面"
        case .audioOnly: return "音频"
        case .gif: return "GIF"
        case .cover: return "封面"
        case .image: return "原图"
        case .imageZip: return "ZIP"
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 11) {
            // 顶部缩略图 + 标题 + 徽标
            HStack(alignment: .top, spacing: 12) {
                OmniRemoteImage(
                    url: task.thumbnailUrl,
                    site: task.imagePlatform ?? OmniPlatform.detect(task.url)
                )
                .frame(width: 78, height: 54)
                .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
                .overlay {
                    if task.thumbnailUrl.isEmpty && task.downloadType == .gif {
                        Text("GIF")
                            .font(.caption2.bold())
                            .foregroundColor(OmniPalette.primary)
                    }
                }

                VStack(alignment: .leading, spacing: 5) {
                    Text(task.title)
                        .font(.subheadline.weight(.semibold))
                        .foregroundColor(OmniPalette.onSurface)
                        .lineLimit(2)

                    HStack(spacing: 5) {
                        Text(L(typeLabel))
                            .font(.caption2.bold())
                            .foregroundColor(OmniPalette.onPrimaryContainer)
                            .padding(.horizontal, 6)
                            .padding(.vertical, 2)
                            .background(OmniPalette.primaryContainer, in: RoundedRectangle(cornerRadius: 5, style: .continuous))

                        if let container = task.videoContainer, !container.isEmpty, container != "auto" {
                            Text(container.uppercased())
                                .font(.caption2.bold())
                                .foregroundColor(OmniPalette.secondary)
                                .padding(.horizontal, 6)
                                .padding(.vertical, 2)
                                .background(OmniPalette.surfaceVariant, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                        }

                        if !active {
                            Text(L(statusText))
                                .font(.caption2.weight(.semibold))
                                .foregroundColor(statusColor)
                                .padding(.horizontal, 6)
                                .padding(.vertical, 2)
                                .background(statusColor.opacity(0.14), in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                        } else {
                            Text(L(task.selectedResolution))
                                .font(.caption2)
                                .foregroundColor(OmniPalette.secondary)
                                .lineLimit(1)
                        }
                    }
                }
                Spacer(minLength: 0)
            }

            // 进度条（活动任务）
            if active {
                VStack(spacing: 4) {
                    ProgressView(value: Double(max(0, min(100, task.progress))), total: 100)
                        .tint(OmniPalette.primary)
                    HStack {
                        Text(task.eta.isEmpty ? L(statusText) : L(task.eta))
                            .lineLimit(1)
                        Spacer()
                        Text("\(Int(task.progress))%")
                            .monospacedDigit()
                            .omniNumericTransition()
                    }
                    .font(.caption2)
                    .foregroundColor(OmniPalette.secondary)
                }
            }

            // 错误或提示信息
            if let error = task.errorMessage, !error.isEmpty {
                Text(error)
                    .font(.caption)
                    .foregroundColor(task.status == .completed ? OmniPalette.secondary : OmniPalette.error)
                    .lineLimit(3)
                    .textSelection(.enabled)
            }

            // 底部功能栏：左侧主按钮，右侧复制链接/分享/删除
            HStack(spacing: 8) {
                leftPrimaryButton
                if active {
                    Button {
                        OmniHaptics.lightTap()
                        manager.cancelTask(id: task.id)
                    } label: {
                        Image(systemName: "xmark")
                            .font(.subheadline.weight(.semibold))
                            .foregroundColor(OmniPalette.secondary)
                            .frame(width: 34, height: 34)
                            .background(OmniPalette.surfaceVariant, in: Circle())
                    }
                    .buttonStyle(OmniFluidPressStyle())
                    .accessibilityLabel(L("取消"))
                }

                Spacer(minLength: 4)

                if hasHttpSource {
                    Button {
                        UIPasteboard.general.string = task.url
                        OmniHaptics.success()
                        copied = true
                        Task {
                            try? await Task.sleep(nanoseconds: 1_500_000_000)
                            copied = false
                        }
                    } label: {
                        Image(systemName: copied ? "checkmark" : "link")
                            .font(.subheadline.weight(.medium))
                            .foregroundColor(copied ? OmniPalette.success : OmniPalette.secondary)
                            .frame(width: 34, height: 34)
                            .omniSymbolBounce(value: copied)
                    }
                    .buttonStyle(OmniFluidPressStyle())
                    .accessibilityLabel(L("复制源链接"))
                }

                if task.status == .completed, task.localFilePath != nil {
                    Button {
                        share = true
                    } label: {
                        Image(systemName: "square.and.arrow.up")
                            .font(.subheadline.weight(.medium))
                            .foregroundColor(OmniPalette.secondary)
                            .frame(width: 34, height: 34)
                    }
                    .buttonStyle(OmniFluidPressStyle())
                    .accessibilityLabel(L("分享"))
                }

                Button {
                    deleting = true
                } label: {
                    Image(systemName: "trash")
                        .font(.subheadline.weight(.medium))
                        .foregroundColor(OmniPalette.secondary)
                        .frame(width: 34, height: 34)
                }
                .buttonStyle(OmniFluidPressStyle())
                .accessibilityLabel(L("删除任务"))
            }
        }
        .padding(14)
        .omniCard(radius: 18)
        .confirmationDialog(L("删除任务"), isPresented: $deleting, titleVisibility: .visible) {
            Button(L("只删除记录"), role: .destructive) { manager.deleteTask(id: task.id, deleteFile: false) }
            Button(L("同时删除文件"), role: .destructive) { manager.deleteTask(id: task.id, deleteFile: true) }
            Button(L("取消"), role: .cancel) {}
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

    @ViewBuilder
    private var leftPrimaryButton: some View {
        if task.status == .completed, task.localFilePath != nil {
            let isVisual = [.image, .gif, .cover].contains(task.downloadType)
            primaryPill(title: L(isVisual ? "查看" : "播放"), icon: isVisual ? "eye.fill" : "play.fill") {
                preview = true
            }
        } else if active {
            primaryPill(title: L("暂停"), icon: "pause.fill", tonal: true) {
                manager.pauseTask(id: task.id)
            }
        } else if task.status != .completed {
            let titleKey = task.status == .waitingForAuth ? "验证并重试" : (task.status == .paused ? "继续" : "重试")
            let iconName = task.status == .paused ? "play.fill" : "arrow.clockwise"
            primaryPill(title: L(titleKey), icon: iconName) {
                manager.retryTask(id: task.id)
            }
        }
    }

    private func primaryPill(title: String, icon: String, tonal: Bool = false, action: @escaping () -> Void) -> some View {
        Button {
            OmniHaptics.lightTap()
            action()
        } label: {
            HStack(spacing: 6) {
                Image(systemName: icon)
                    .font(.caption.weight(.bold))
                Text(title)
                    .font(.subheadline.weight(.semibold))
                    .lineLimit(1)
            }
            .foregroundColor(tonal ? OmniPalette.onPrimaryContainer : OmniPalette.onPrimary)
            .padding(.horizontal, 14)
            .frame(minHeight: 34)
            .background(tonal ? OmniPalette.primaryContainer : OmniPalette.primary, in: Capsule())
        }
        .buttonStyle(OmniFluidPressStyle(scale: 0.96))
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
