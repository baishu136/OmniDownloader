import SwiftUI
import UniformTypeIdentifiers

/// 原生批量下载页：支持粘贴多条链接或导入 TXT，沿用默认封装与重复策略。
@MainActor
struct BatchDownloadView: View {
    @EnvironmentObject private var manager: DownloadManager
    @ObservedObject private var settings = AppSettings.shared
    @Environment(\.scenePhase) private var phase
    @StateObject private var batch = BatchDownloads.shared
    @StateObject private var browser = PlatformBrowser()
    @AppStorage("omni.language") private var language = "system"
    @State private var importing = false

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        OmniNavigationContainer {
            ZStack {
                OmniPalette.background.ignoresSafeArea()
                if browser.web != nil && !browser.visible {
                    PlatformWebContent(browser: browser)
                        .frame(maxWidth: 390, maxHeight: 780)
                        .opacity(0)
                        .allowsHitTesting(false)
                        .accessibilityHidden(true)
                }

                ScrollView {
                    VStack(alignment: .leading, spacing: 16) {
                        Text(L("粘贴多条链接或导入 TXT，按顺序解析后加入现有下载队列。单次最多 100 条。"))
                            .font(.caption)
                            .foregroundColor(OmniPalette.secondary)

                        VStack(spacing: 12) {
                            TextEditor(text: $batch.draft)
                                .font(.subheadline)
                                .frame(minHeight: 130)
                                .padding(8)
                                .background(OmniPalette.surfaceVariant.opacity(0.6), in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                                .accessibilityIdentifier("omni.batch.input")
                                .accessibilityLabel(L("批量链接"))
                                .disabled(batch.running)

                            HStack(spacing: 14) {
                                Button {
                                    OmniHaptics.lightTap()
                                    batch.draft = UIPasteboard.general.string ?? batch.draft
                                } label: {
                                    Label(L("粘贴"), systemImage: "doc.on.clipboard")
                                        .font(.subheadline.weight(.medium))
                                }
                                Button {
                                    importing = true
                                } label: {
                                    Label(L("导入 TXT"), systemImage: "folder")
                                        .font(.subheadline.weight(.medium))
                                }
                                Spacer()
                                Button(role: .destructive) {
                                    OmniHaptics.lightTap()
                                    batch.clear()
                                } label: {
                                    Text(L("清空"))
                                        .font(.subheadline)
                                }
                            }
                            .disabled(batch.running)
                        }
                        .padding(14)
                        .omniCard(radius: 18)

                        // 参数设置组
                        VStack(spacing: 10) {
                            HStack {
                                Text(L("下载类型")).font(.subheadline)
                                Spacer()
                                Picker(L("下载类型"), selection: $batch.mode) {
                                    Text(L("自动识别")).tag(DownloadType.auto)
                                    Text(L("视频")).tag(DownloadType.videoWithAudio)
                                    Text(L("仅视频")).tag(DownloadType.videoOnly)
                                    Text(L("音频")).tag(DownloadType.audioOnly)
                                    Text("GIF").tag(DownloadType.gif)
                                    Text(L("封面")).tag(DownloadType.cover)
                                    Text(L("图文 ZIP")).tag(DownloadType.imageZip)
                                }
                                .labelsHidden()
                                .pickerStyle(.menu)
                            }
                            Divider()
                            HStack {
                                Text(L("画质上限")).font(.subheadline)
                                Spacer()
                                Picker(L("画质上限"), selection: $batch.maxHeight) {
                                    Text(L("最高可用")).tag(0)
                                    ForEach([2160, 1440, 1080, 720, 480], id: \.self) {
                                        Text("\($0)p").tag($0)
                                    }
                                }
                                .labelsHidden()
                                .pickerStyle(.menu)
                            }
                            if batch.mode == .audioOnly {
                                Divider()
                                HStack {
                                    Text(L("音频格式")).font(.subheadline)
                                    Spacer()
                                    Picker(L("音频格式"), selection: $batch.audioFormat) {
                                        ForEach(AudioFormat.allCases, id: \.self) {
                                            Text($0.rawValue.uppercased()).tag($0)
                                        }
                                    }
                                    .labelsHidden()
                                    .pickerStyle(.menu)
                                }
                            } else if batch.mode == .videoWithAudio || batch.mode == .videoOnly || batch.mode == .auto {
                                Divider()
                                HStack {
                                    Text(L("默认封装")).font(.subheadline)
                                    Spacer()
                                    Text(settings.defaultVideoContainer.label)
                                        .font(.subheadline)
                                        .foregroundColor(OmniPalette.secondary)
                                }
                            }
                            Divider()
                            Toggle(L("下载全部分 P / 多媒体"), isOn: $batch.allEpisodes)
                                .font(.subheadline)
                            Divider()
                            Toggle(L("同时保存封面"), isOn: $batch.saveCover)
                                .font(.subheadline)
                        }
                        .padding(14)
                        .omniCard(radius: 18)
                        .disabled(batch.running)

                        HStack(spacing: 10) {
                            OmniAction(
                                title: L(batch.running ? "停止添加" : "开始批量下载"),
                                icon: batch.running ? "stop.fill" : "arrow.down.to.line",
                                prominent: true
                            ) {
                                if batch.running {
                                    batch.cancel()
                                    browser.close()
                                } else {
                                    start()
                                }
                            }
                            if batch.rows.contains(where: { $0.state == "失败" }) {
                                Button(L("重试失败项")) {
                                    OmniHaptics.lightTap()
                                    start(retry: true)
                                }
                                .buttonStyle(.bordered)
                                .disabled(batch.running)
                            }
                        }

                        if !batch.notice.isEmpty {
                            Text(batch.notice)
                                .font(.caption)
                                .foregroundColor(OmniPalette.secondary)
                                .padding(.horizontal, 4)
                        }
                        if batch.running {
                            HStack(spacing: 8) {
                                ProgressView()
                                    .scaleEffect(0.85)
                                Text(L("正在解析，已加入的任务会继续下载"))
                                    .font(.caption)
                                    .foregroundColor(OmniPalette.secondary)
                            }
                        }

                        ForEach(batch.rows) { row in
                            VStack(alignment: .leading, spacing: 6) {
                                HStack {
                                    Text(L(row.state))
                                        .font(.subheadline.weight(.semibold))
                                        .foregroundColor(row.state == "失败" ? OmniPalette.error : OmniPalette.onSurface)
                                    Spacer()
                                    if row.count > 0 {
                                        Text(OmniLocalization.fmt("%d 个任务", row.count))
                                            .font(.caption.monospacedDigit())
                                            .foregroundColor(OmniPalette.primary)
                                    }
                                }
                                Text(row.url)
                                    .font(.caption)
                                    .foregroundColor(OmniPalette.secondary)
                                    .lineLimit(2)
                                if !row.message.isEmpty {
                                    Text(row.message)
                                        .font(.caption)
                                        .foregroundColor(OmniPalette.error)
                                    Button(L("在首页验证此链接")) {
                                        NotificationCenter.default.post(name: .omniAnalyzeURL, object: row.url)
                                    }
                                    .font(.caption.weight(.semibold))
                                }
                            }
                            .padding(14)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .omniCard(radius: 16)
                        }
                    }
                    .padding(.horizontal, 16)
                    .padding(.vertical, 12)
                }
                .omniScrollDismissKeyboard()
            }
            .navigationTitle(L("批量下载"))
            .navigationBarTitleDisplayMode(.large)
            .toolbar {
                ToolbarItemGroup(placement: .keyboard) {
                    Spacer()
                    Button(L("完成")) { omniHideKeyboard() }
                        .font(.body.weight(.semibold))
                }
            }
        }
        .fileImporter(isPresented: $importing, allowedContentTypes: [.plainText]) { result in
            do {
                let url = try result.get()
                let access = url.startAccessingSecurityScopedResource()
                defer { if access { url.stopAccessingSecurityScopedResource() } }
                let size = try url.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0
                guard size <= 1_048_576 else { throw OmniPlatform.error("BATCH_LIMIT", "TXT 最大 1 MiB") }
                let data = try Data(contentsOf: url)
                guard data.count <= 1_048_576,
                      let text = String(data: data, encoding: .utf8) ?? String(data: data, encoding: .utf16) else {
                    throw OmniPlatform.error("INVALID_INPUT", "请使用 UTF-8 或 UTF-16 文本")
                }
                batch.draft = text
                batch.prepare()
                OmniHaptics.success()
            } catch {
                batch.notice = error.localizedDescription
            }
        }
        .onChange(of: batch.draft) { _ in batch.save() }
        .onChange(of: batch.mode) { _ in batch.save() }
        .onChange(of: batch.audioFormat) { _ in batch.save() }
        .onChange(of: batch.maxHeight) { _ in batch.save() }
        .onChange(of: batch.allEpisodes) { _ in batch.save() }
        .onChange(of: batch.saveCover) { _ in batch.save() }
        .onChange(of: phase) { if $0 == .background { batch.cancel(); browser.close() } }
        .onDisappear { batch.cancel(); browser.close() }
    }

    private func start(retry: Bool = false) {
        batch.start(manager: manager, capture: { url in
            do { return .video(try await MediaResolver.analyze(url)) }
            catch MediaRouting.images(let post) { return .images(post) }
            catch is CancellationError { throw CancellationError() }
            catch {
                try Task.checkCancellation()
                let message = error.localizedDescription
                if ["MEDIA_ID_MISMATCH", "NO_MEDIA", "RATE_LIMITED", "ACCESS_DENIED", "DRM", "PREVIEW_ONLY"].contains(where: message.contains) {
                    throw error
                }
                if OmniPlatform.detect(url) == "YouTube" {
                    throw OmniPlatform.error("BROWSER_ASSIST_REQUIRED", "YouTube 需要在首页验证播放器；不会把未知媒体加入下载队列")
                }
                return try await browser.capture(url)
            }
        }, retry: retry)
    }
}
