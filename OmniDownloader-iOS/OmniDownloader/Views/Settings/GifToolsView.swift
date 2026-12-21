import SwiftUI
import UniformTypeIdentifiers

/// 批量本地视频转 GIF 工具页（对齐 Android 1.0 GifToolsPage）。
@MainActor
struct GifToolsView: View {
    @EnvironmentObject private var manager: DownloadManager
    @ObservedObject private var settings = AppSettings.shared
    @AppStorage("omni.language") private var language = "system"
    @State private var importing = false
    @State private var notice = ""

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    private var gifTasks: [DownloadTask] {
        manager.tasks.filter { $0.downloadType == .gif }
    }

    private var hasActive: Bool {
        gifTasks.contains { [.pending, .downloading, .processing].contains($0.status) }
    }

    private var hasRetryable: Bool {
        gifTasks.contains { [.failed, .cancelled, .paused].contains($0.status) }
    }

    var body: some View {
        List {
            // 导入与说明
            Section(
                footer: Text(L("可同时选择多个本地视频文件，转换将在应用私有目录执行并导出到默认/图片目录。"))
            ) {
                Button {
                    importing = true
                } label: {
                    HStack {
                        Image(systemName: "plus.rectangle.on.folder.fill")
                            .font(.title3)
                            .foregroundColor(OmniPalette.primary)
                        VStack(alignment: .leading, spacing: 2) {
                            Text(L("选择多个本地视频"))
                                .font(.body.weight(.semibold))
                                .foregroundColor(OmniPalette.onSurface)
                            Text(L("支持 MP4 / MOV / MKV / WebM"))
                                .font(.caption)
                                .foregroundColor(OmniPalette.secondary)
                        }
                        Spacer()
                        Image(systemName: "chevron.right")
                            .font(.caption.weight(.semibold))
                            .foregroundColor(OmniPalette.secondary)
                    }
                    .padding(.vertical, 4)
                }
                .buttonStyle(.plain)

                if !notice.isEmpty {
                    Text(notice)
                        .font(.caption)
                        .foregroundColor(OmniPalette.primary)
                }
            }

            // 转换参数
            Section(header: Text(L("转换参数"))) {
                Picker(L("帧率 (FPS)"), selection: $settings.gifFps) {
                    ForEach(AppSettings.gifFpsOptions, id: \.self) { fps in
                        Text("\(fps) FPS").tag(fps)
                    }
                }
                .onChange(of: settings.gifFps) { _ in OmniHaptics.selection() }

                Picker(L("最大宽度"), selection: $settings.gifMaxWidth) {
                    ForEach(AppSettings.gifWidthOptions, id: \.self) { width in
                        Text("\(width) px").tag(width)
                    }
                }
                .onChange(of: settings.gifMaxWidth) { _ in OmniHaptics.selection() }

                Picker(L("最大时长"), selection: $settings.gifMaxDurationSec) {
                    ForEach(AppSettings.gifDurationOptions, id: \.self) { sec in
                        Text(sec == 0 ? L("不限") : "\(sec)s").tag(sec)
                    }
                }
                .onChange(of: settings.gifMaxDurationSec) { _ in OmniHaptics.selection() }
            }

            // 队列批量操作
            if hasActive || hasRetryable {
                Section(header: Text(L("批量控制"))) {
                    HStack(spacing: 12) {
                        if hasActive {
                            Button(role: .destructive) {
                                OmniHaptics.lightTap()
                                manager.cancelActiveGifs()
                            } label: {
                                Label(L("取消进行中"), systemImage: "stop.circle")
                                    .frame(maxWidth: .infinity)
                            }
                            .buttonStyle(.bordered)
                        }
                        if hasRetryable {
                            Button {
                                OmniHaptics.lightTap()
                                manager.retryFailedGifs()
                            } label: {
                                Label(L("重试失败项"), systemImage: "arrow.clockwise")
                                    .frame(maxWidth: .infinity)
                            }
                            .buttonStyle(.borderedProminent)
                        }
                    }
                    .padding(.vertical, 4)
                }
            }

            // GIF 任务列表
            Section(header: Text(L("GIF 队列") + (gifTasks.isEmpty ? "" : " (\(gifTasks.count))"))) {
                if gifTasks.isEmpty {
                    VStack(spacing: 8) {
                        Image(systemName: "photo.stack")
                            .font(.system(size: 30, weight: .light))
                            .foregroundColor(OmniPalette.secondary)
                        Text(L("暂无 GIF 转换任务"))
                            .font(.subheadline)
                            .foregroundColor(OmniPalette.secondary)
                    }
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 20)
                } else {
                    ForEach(gifTasks) { task in
                        TaskCard(task: task)
                            .listRowInsets(EdgeInsets(top: 6, leading: 12, bottom: 6, trailing: 12))
                            .listRowBackground(Color.clear)
                            .listRowSeparator(.hidden)
                    }
                }
            }
        }
        .listStyle(.insetGrouped)
        .omniHideScrollBackground()
        .background(OmniPalette.background.ignoresSafeArea())
        .navigationTitle(L("GIF 工具"))
        .navigationBarTitleDisplayMode(.inline)
        .omniHideTabBarOnPush()
        .fileImporter(
            isPresented: $importing,
            allowedContentTypes: [.movie, .video, .mpeg4Movie, .quickTimeMovie],
            allowsMultipleSelection: true
        ) { result in
            do {
                let urls = try result.get()
                guard !urls.isEmpty else { return }
                let outcome = manager.addLocalGifVideos(urls)
                OmniHaptics.success()
                if outcome.skipped > 0 {
                    notice = OmniLocalization.fmt("已加入 %d 个任务，跳过 %d 个", outcome.added, outcome.skipped)
                } else {
                    notice = OmniLocalization.fmt("已加入 %d 个 GIF 转换任务", outcome.added)
                }
            } catch {
                OmniHaptics.warning()
                notice = error.localizedDescription
            }
        }
    }
}
