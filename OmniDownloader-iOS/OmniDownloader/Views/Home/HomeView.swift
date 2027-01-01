import SwiftUI
import UniformTypeIdentifiers
import WebKit

struct SniffedMediaItem: Identifiable, Equatable {
    let id = UUID().uuidString
    let url: String
    let title: String
    let format: String
    let host: String
    let timestamp = Date()
}

/// 极致简化的统一解析首页：纯净 Omni 顶栏、单/批量自动识别输入卡、单行剪贴板胶囊、条件实时速率条与内联解析结果卡。
@MainActor
struct HomeView: View {
    var onOpenTasks: () -> Void = {}

    @ObservedObject private var preferences = CookieStore.shared
    @ObservedObject private var updates = AppUpdates.shared
    @StateObject private var batch = BatchDownloads.shared
    @StateObject private var browser = PlatformBrowser()
    @Environment(\.scenePhase) private var scenePhase
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @AppStorage("omni.language") private var language = "system"

    // 仅在事件回调中读写的全局单例不订阅 ObservableObject，避免后台队列/设置变更触发整页 1800 行视图树重绘。
    private var downloadManager: DownloadManager { .shared }
    private var rulesStore: DownloadRulesStore { .shared }
    private var settings: AppSettings { .shared }

    @State private var input = ""
    @State private var analyzing = false
    @State private var stage = ""
    @State private var error = ""
    @State private var toast = ""
    @State private var metadata: VideoMetadata?
    @State private var matchedRulePlan: RuleExecutionPlan?
    @State private var imagePost: ImagePost?
    @State private var pendingImageDismissURL: String?
    @State private var retainedVideo: ParsedResultRetention.Entry<VideoMetadata>?
    @State private var retainedImage: ParsedResultRetention.Entry<ImagePost>?
    @State private var showFormats = false
    @State private var analysis: Task<Void, Never>?
    @State private var generation = UUID()
    @State private var activeRelay: RelaySite?
    @State private var youtubeURL = ""
    @State private var showYouTube = false
    @State private var pendingYouTube: VideoMetadata?
    @State private var pendingBrowser = false
    @State private var pendingFormats = false
    @State private var bilibiliLogin = false
    @State private var retryAfterLogin = false

    // 单行剪贴板胶囊状态（按 changeCount 去重，避免重复触发系统粘贴提示）
    @State private var clipboardCandidate: BatchInput.Preview?
    @State private var lastCheckedPasteboardChange = -1

    // 内联解析结果快捷选择状态
    @State private var inlineDownloadType: DownloadType = .videoWithAudio
    @State private var inlineFormatId: String = ""
    @State private var inlineAudioFormat: AudioFormat = .mp3
    @State private var importingTxt = false
    @State private var toastDismissTask: Task<Void, Never>?
    @State private var inputPreview: BatchInput.Preview?
    @State private var submission: Task<Void, Never>?
    @State private var fileRead: Task<Void, Never>?

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    private var editableInput: Binding<String> {
        Binding(get: { input }, set: { value in
            guard value != input else { return }
            // 只中断手工修改前的请求，短链重定向写回输入框时保留当前请求。
            if analyzing || submission != nil { cancel() }
            input = value
        })
    }

    private func matches<T>(_ entry: ParsedResultRetention.Entry<T>) -> Bool {
        let links = detectedLinks
        let key = links.count == 1 ? links[0] : input
        guard entry.key == key, entry.expiresAtMs > ParsedResultRetention.nowMs() else { return false }
        return entry.scope == PlatformSession.shared.generation(OmniPlatform.detect(key))
    }

    private var detectedLinks: [String] {
        guard let preview = inputPreview, preview.source == input else { return [] }
        return preview.links
    }

    private var isMultiLinkMode: Bool { detectedLinks.count >= 2 }

    private var isBusy: Bool {
        analyzing || batch.running || submission != nil
    }

    private var validRetainedVideo: VideoMetadata? {
        guard !isMultiLinkMode, let entry = retainedVideo, matches(entry) else { return nil }
        return entry.value
    }

    private var validRetainedImage: ImagePost? {
        guard !isMultiLinkMode, let entry = retainedImage, matches(entry) else { return nil }
        return entry.value
    }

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

                ScrollView(showsIndicators: false) {
                    VStack(alignment: .leading, spacing: 14) {
                        // 1. 纯净顶栏：仅保留左侧 Omni 标题
                        HStack {
                            Text("Omni")
                                .font(.system(size: 30, weight: .bold))
                                .foregroundColor(OmniPalette.onSurface)
                                .accessibilityAddTraits(.isHeader)
                            Spacer()
                        }
                        .padding(.top, 8)
                        .padding(.bottom, 2)

                        // 2. 统一智能输入卡（自动区分单条解析与多条批量队列）
                        smartInputCard

                        // 3. 单行剪贴板胶囊（仅检测到有效链接且未填充时显示）
                        if let candidate = clipboardCandidate, candidate.source != input {
                            clipboardCapsule(candidate)
                                .transition(reduceMotion ? .opacity : .opacity.combined(with: .offset(y: -6)))
                        }

                        // 4. 条件显示实时速率条（仅队列存在活跃下载时呈现，空闲时彻底隐藏）
                        HomeActiveSpeedStrip(language: language, onOpenTasks: onOpenTasks)

                        // 5. 操作轻提示
                        if !toast.isEmpty {
                            HStack(spacing: 8) {
                                Image(systemName: "checkmark.circle.fill")
                                    .font(.subheadline)
                                    .foregroundColor(OmniPalette.success)
                                Text(toast)
                                    .font(.footnote.weight(.medium))
                                    .foregroundColor(OmniPalette.onSurface)
                                Spacer(minLength: 4)
                                Button {
                                    withAnimation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion)) {
                                        toast = ""
                                    }
                                } label: {
                                    Image(systemName: "xmark")
                                        .font(.caption2.weight(.bold))
                                        .foregroundColor(OmniPalette.secondary)
                                        .frame(width: 24, height: 24)
                                }
                                .buttonStyle(.plain)
                            }
                            .padding(.horizontal, 14)
                            .padding(.vertical, 11)
                            .omniCard(radius: OmniRadius.card)
                            .transition(.opacity)
                        }

                        // 6. 错误提示卡
                        if !error.isEmpty {
                            VStack(alignment: .leading, spacing: 10) {
                                HStack(alignment: .top, spacing: 8) {
                                    Image(systemName: "exclamationmark.triangle.fill")
                                        .font(.subheadline)
                                        .foregroundColor(OmniPalette.error)
                                    Text(error)
                                        .font(.footnote)
                                        .foregroundColor(OmniPalette.error)
                                        .textSelection(.enabled)
                                }
                                if error.contains("AUTH_REQUIRED") || error.contains("CHALLENGE_REQUIRED") || error.contains("BROWSER_ASSIST_REQUIRED") {
                                    Button {
                                        validate()
                                    } label: {
                                        Label(L("打开内置浏览器验证"), systemImage: "safari")
                                            .font(.caption.weight(.semibold))
                                            .foregroundColor(OmniPalette.onPrimary)
                                            .padding(.horizontal, 12)
                                            .padding(.vertical, 7)
                                            .background(OmniPalette.primary, in: Capsule())
                                    }
                                    .buttonStyle(OmniFluidPressStyle())
                                }
                            }
                            .padding(14)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .omniCard(radius: OmniRadius.card)
                            .transition(.opacity)
                        }

                        // 7. 内联解析结果卡片（零过冲平滑展开）
                        if let parsedVideo = validRetainedVideo {
                            inlineVideoResultCard(parsedVideo)
                                .transition(
                                    reduceMotion
                                        ? .opacity
                                        : .opacity.combined(with: .offset(y: 10))
                                )
                        } else if let parsedPost = validRetainedImage {
                            inlineImageResultCard(parsedPost)
                                .transition(
                                    reduceMotion
                                        ? .opacity
                                        : .opacity.combined(with: .offset(y: 10))
                                )
                        }

                        // 8. 批量队列进度区（仅在触发多链接解析后展示）
                        if batch.running || !batch.rows.isEmpty {
                            inlineBatchStatusCard
                                .transition(reduceMotion ? .opacity : .opacity.combined(with: .offset(y: 8)))
                        }

                        // 9. 用户自配中转站（仅在用户主动添加过中转站时以单行紧凑胶囊呈现）
                        if !preferences.relaySites.isEmpty {
                            ScrollView(.horizontal, showsIndicators: false) {
                                HStack(spacing: 8) {
                                    ForEach(preferences.relaySites) { site in
                                        Button {
                                            OmniHaptics.lightTap()
                                            activeRelay = site
                                        } label: {
                                            HStack(spacing: 5) {
                                                Image(systemName: "arrow.triangle.branch")
                                                    .font(.caption2.weight(.semibold))
                                                Text(site.name)
                                                    .font(.caption.weight(.medium))
                                                    .lineLimit(1)
                                            }
                                            .foregroundColor(OmniPalette.secondary)
                                            .padding(.horizontal, 10)
                                            .padding(.vertical, 6)
                                            .background(OmniPalette.surface, in: Capsule())
                                            .overlay(Capsule().stroke(OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline)))
                                        }
                                        .buttonStyle(OmniFluidPressStyle())
                                    }
                                }
                            }
                        }

                        // 10. 极简更新提示条（仅检测到新版本时出现）
                        if let url = updates.releaseURL {
                            Link(destination: url) {
                                HStack(spacing: 8) {
                                    Image(systemName: "arrow.down.circle")
                                        .font(.footnote.weight(.semibold))
                                        .foregroundColor(OmniPalette.onSurface)
                                    Text("\(L("发现 iOS 更新")) \(updates.version)")
                                        .font(.footnote.weight(.medium))
                                        .foregroundColor(OmniPalette.onSurface)
                                    Spacer()
                                    Image(systemName: "chevron.right")
                                        .font(.caption2.weight(.semibold))
                                        .foregroundColor(OmniPalette.secondary)
                                }
                                .padding(.horizontal, 14)
                                .padding(.vertical, 10)
                                .omniCard(radius: OmniRadius.card)
                            }
                        }
                    }
                    .padding(.horizontal, 16)
                    .padding(.top, 4)
                    .padding(.bottom, 116)
                    .omniResponsiveWidth(720)
                }
                .omniScrollDismissKeyboard()
                .background(Color.clear.contentShape(Rectangle()).onTapGesture { omniHideKeyboard() })
            }
            .omniHideNavigationBar()
            .toolbar {
                ToolbarItemGroup(placement: .keyboard) {
                    Spacer()
                    Button(L("完成")) { omniHideKeyboard() }
                        .font(.body.weight(.semibold))
                }
            }
        }
        .onAppear { checkClipboardIfNeeded() }
        .task(id: input) {
            let raw = input
            guard !raw.isEmpty else { inputPreview = nil; return }
            guard inputPreview?.source != raw else { return }
            do { try await Task.sleep(nanoseconds: 90_000_000) } catch { return }
            guard !Task.isCancelled, input == raw, submission == nil, inputPreview?.source != raw else { return }
            let result = await batch.preview(raw)
            guard !Task.isCancelled, input == raw else { return }
            inputPreview = result
            pruneExpiredOrChangedRetention()
        }
        .onChange(of: input) { newValue in
            fileRead?.cancel()
            fileRead = nil
            if newValue.isEmpty || inputPreview?.source == newValue { pruneExpiredOrChangedRetention() }
        }
        .fileImporter(isPresented: $importingTxt, allowedContentTypes: [.plainText]) { result in
            guard case let .success(url) = result else {
                if case let .failure(failure) = result { error = failure.localizedDescription }
                return
            }
            fileRead?.cancel()
            let original = input
            fileRead = Task {
                do {
                    let text = try await batch.readDraftText(from: url)
                    guard !Task.isCancelled, input == original, !isBusy else { return }
                    batch.draft = text
                    input = text
                    OmniHaptics.success()
                } catch let failure {
                    if !Task.isCancelled { error = failure.localizedDescription }
                }
            }
        }
        .sheet(item: $imagePost, onDismiss: {
            guard let url = pendingImageDismissURL else { return }
            pendingImageDismissURL = nil
            start(url)
        }) { post in
            ImagesView(initialPost: post, embedded: true)
        }
        .sheet(isPresented: $showFormats, onDismiss: {
            if pendingBrowser {
                pendingBrowser = false
                validate()
            }
        }) {
            if let metadata = metadata {
                FormatSelectorSheet(
                    metadata: metadata,
                    initialRulePlan: matchedRulePlan,
                    onMoreQuality: {
                        pendingBrowser = true
                        showFormats = false
                    }
                )
            }
        }
        .sheet(isPresented: $browser.visible, onDismiss: {
            analysis?.cancel()
            analyzing = false
            browser.close()
            if pendingFormats {
                pendingFormats = false
                showFormats = true
            } else if retryAfterLogin {
                retryAfterLogin = false
                start(input)
            }
        }) {
            PlatformBrowserSheet(
                browser: browser,
                login: bilibiliLogin,
                onDone: { browser.visible = false },
                onSaved: { if bilibiliLogin { retryAfterLogin = true } }
            )
        }
        .sheet(isPresented: $showYouTube, onDismiss: {
            if let value = pendingYouTube {
                pendingYouTube = nil
                let epoch = generation
                analyzing = true
                analysis = Task {
                    defer { if generation == epoch { analyzing = false; stage = "" } }
                    await accept(.video(value))
                }
            }
        }) {
            YouTubeBrowserSheet(url: youtubeURL) { pendingYouTube = $0 }
        }
        .sheet(item: $activeRelay) {
            RelayBrowserSheet(site: $0, initialVideoUrl: input)
        }
        .onReceive(NotificationCenter.default.publisher(for: .omniAnalyzeImages)) {
            if let url = $0.object as? String { openIncoming(url) }
        }
        .onReceive(NotificationCenter.default.publisher(for: .omniShowImages)) {
            if let post = $0.object as? ImagePost {
                pendingImageDismissURL = nil
                imagePost = post
            }
        }
        .onReceive(NotificationCenter.default.publisher(for: .omniAnalyzeURL)) {
            if let url = $0.object as? String { openIncoming(url) }
        }
        .onChange(of: scenePhase) {
            if $0 == .background {
                pendingImageDismissURL = nil
                fileRead?.cancel()
                cancel()
                batch.cancel()
            }
            if $0 == .active {
                pruneExpiredOrChangedRetention()
                checkClipboardIfNeeded()
            }
        }
        .onDisappear {
            toastDismissTask?.cancel()
            fileRead?.cancel()
            if !browser.visible { cancel() }
        }
    }

    // MARK: - 统一智能输入卡

    private var smartInputCard: some View {
        VStack(alignment: .leading, spacing: 12) {
            ZStack(alignment: .topTrailing) {
                smartTextField
                    .padding(.trailing, input.isEmpty ? 44 : 36)

                if input.isEmpty {
                    Button { importingTxt = true } label: {
                        Image(systemName: "doc.badge.plus")
                            .foregroundColor(OmniPalette.secondary)
                            .frame(width: 44, height: 44)
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(OmniFluidPressStyle())
                    .disabled(isBusy)
                    .accessibilityLabel(L("导入 TXT"))
                    .accessibilityIdentifier("omni.action.importText")
                } else {
                    Button {
                        OmniHaptics.lightTap()
                        withAnimation(OmniMotion.resolve(OmniMotion.microSpring, reduceMotion: reduceMotion)) {
                            editableInput.wrappedValue = ""
                            error = ""
                            retainedVideo = nil
                            retainedImage = nil
                        }
                    } label: {
                        Image(systemName: "xmark.circle.fill")
                            .font(.system(size: 17))
                            .foregroundColor(OmniPalette.secondary.opacity(0.75))
                            .frame(width: 28, height: 28)
                    }
                    .buttonStyle(OmniFluidPressStyle())
                    .accessibilityLabel(L("清空"))
                    .transition(reduceMotion ? .opacity : .scale(scale: 0.75).combined(with: .opacity))
                }
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 10)
            .background(OmniPalette.surfaceVariant.opacity(0.65), in: RoundedRectangle(cornerRadius: OmniRadius.inner, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: OmniRadius.inner, style: .continuous)
                    .stroke(OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline))
            )

            // 多行/多链接自动识别提示行（无需手动切换单条/批量模式）
            if isMultiLinkMode {
                HStack(spacing: 8) {
                    Text(OmniLocalization.fmt("已识别 %d 条链接", detectedLinks.count))
                        .font(.caption.weight(.medium).monospacedDigit())
                        .foregroundColor(OmniPalette.onSurface)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 4)
                        .background(OmniPalette.surfaceVariant, in: Capsule())
                        .omniNumericTransition()

                    Spacer()

                    Button {
                        OmniHaptics.lightTap()
                        importingTxt = true
                    } label: {
                        Label(L("导入 TXT"), systemImage: "doc.text")
                            .font(.caption.weight(.medium))
                            .foregroundColor(OmniPalette.secondary)
                    }
                    .buttonStyle(OmniFluidPressStyle())
                    .disabled(isBusy)
                }
                .transition(.opacity)
            }

            // 卡片底部主解析按钮
            let hasInput = !input.isEmpty && (inputPreview?.source != input || inputPreview?.isBlank == false)
            Button {
                OmniHaptics.lightTap()
                omniHideKeyboard()
                if batch.running {
                    batch.cancel()
                    browser.close()
                } else if analyzing || submission != nil {
                    cancel()
                } else {
                    triggerSmartParse()
                }
            } label: {
                HStack(spacing: 7) {
                    if isBusy {
                        ProgressView()
                            .scaleEffect(0.8)
                            .tint(OmniPalette.onPrimary)
                    } else {
                        Image(systemName: isMultiLinkMode ? "square.stack.3d.up.fill" : "arrow.down.circle.fill")
                            .font(.subheadline.weight(.semibold))
                    }
                    Text(primaryButtonTitle)
                        .font(.subheadline.weight(.semibold))
                        .lineLimit(1)
                }
                .frame(maxWidth: .infinity, minHeight: 44)
                .foregroundColor((!isBusy && !hasInput) ? OmniPalette.onSurface.opacity(0.36) : OmniPalette.onPrimary)
                .background(
                    (!isBusy && !hasInput) ? OmniPalette.onSurface.opacity(0.08) : OmniPalette.primary,
                    in: RoundedRectangle(cornerRadius: OmniRadius.inner, style: .continuous)
                )
            }
            .buttonStyle(OmniFluidPressStyle(scale: 0.95))
            .disabled(!isBusy && !hasInput)
            .accessibilityIdentifier("omni.action.analyze")

            if analyzing && !stage.isEmpty {
                HStack(spacing: 6) {
                    Text(stage)
                        .font(.caption)
                        .foregroundColor(OmniPalette.secondary)
                    Spacer()
                }
                .accessibilityIdentifier("omni.analysis.stage")
                .transition(.opacity)
            }
        }
        .padding(14)
        .omniCard(radius: OmniRadius.card)
        .animation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion), value: isMultiLinkMode)
        .animation(OmniMotion.resolve(OmniMotion.microSpring, reduceMotion: reduceMotion), value: input.isEmpty)
    }

    @ViewBuilder
    private var smartTextField: some View {
        if #available(iOS 16.0, *) {
            TextField(L("粘贴视频、图文或多条链接…"), text: editableInput, axis: .vertical)
                .font(.subheadline)
                .foregroundColor(OmniPalette.onSurface)
                .lineLimit(1...5)
                .textInputAutocapitalization(.never)
                .disableAutocorrection(true)
                .keyboardType(.URL)
                .submitLabel(.go)
                .onSubmit { triggerSmartParse() }
                .frame(minHeight: 28, alignment: .topLeading)
                .accessibilityIdentifier("omni.video.url")
        } else {
            ZStack(alignment: .topLeading) {
                if input.isEmpty {
                    Text(L("粘贴视频、图文或多条链接…"))
                        .font(.subheadline)
                        .foregroundColor(OmniPalette.secondary.opacity(0.72))
                        .padding(.top, 6)
                        .padding(.leading, 4)
                        .allowsHitTesting(false)
                }
                TextEditor(text: editableInput)
                    .font(.subheadline)
                    .foregroundColor(OmniPalette.onSurface)
                    .textInputAutocapitalization(.never)
                    .disableAutocorrection(true)
                    .frame(minHeight: 36, maxHeight: 110)
                    .accessibilityIdentifier("omni.video.url")
            }
        }
    }

    private var primaryButtonTitle: String {
        if batch.running { return L("停止批量解析") }
        if analyzing || submission != nil { return L("取消解析") }
        if isMultiLinkMode { return OmniLocalization.fmt("解析 (%d)", detectedLinks.count) }
        return L("解析")
    }

    // MARK: - 单行剪贴板胶囊

    private func clipboardCapsule(_ candidate: BatchInput.Preview) -> some View {
        Button {
            guard !isBusy else { return }
            OmniHaptics.lightTap()
            omniHideKeyboard()
            withAnimation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion)) {
                clipboardCandidate = nil
                input = candidate.source
                inputPreview = candidate
            }
            submit(candidate)
        } label: {
            HStack(spacing: 10) {
                Image(systemName: "doc.on.clipboard")
                    .font(.caption.weight(.semibold))
                    .foregroundColor(OmniPalette.secondary)
                Text(compactDisplayURL(candidate.links.first ?? "", count: candidate.links.count))
                    .font(.caption.monospaced())
                    .foregroundColor(OmniPalette.onSurface)
                    .lineLimit(1)
                    .truncationMode(.middle)
                Spacer(minLength: 4)
                Text(L("解析"))
                    .font(.caption.weight(.semibold))
                    .foregroundColor(OmniPalette.onPrimary)
                    .padding(.horizontal, 11)
                    .padding(.vertical, 5)
                    .background(OmniPalette.primary, in: Capsule())
            }
            .padding(.leading, 12)
            .padding(.trailing, 8)
            .padding(.vertical, 7)
            .background(OmniPalette.surface, in: Capsule())
            .overlay(Capsule().stroke(OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline)))
            .contentShape(Capsule())
        }
        .buttonStyle(OmniFluidPressStyle())
        .disabled(isBusy)
    }

    private func compactDisplayURL(_ target: String, count: Int = 1) -> String {
        let suffix = count > 1 ? " (+\(count - 1))" : ""
        guard let parts = URLComponents(string: target), let host = parts.host else { return target + suffix }
        let cleanHost = host.hasPrefix("www.") ? String(host.dropFirst(4)) : host
        let path = parts.path.isEmpty || parts.path == "/" ? "" : parts.path
        return cleanHost + path + suffix
    }

    private func checkClipboardIfNeeded() {
        let pb = UIPasteboard.general
        let change = pb.changeCount
        guard change != lastCheckedPasteboardChange else { return }
        lastCheckedPasteboardChange = change
        clipboardCandidate = nil
        guard pb.hasURLs || pb.hasStrings else { return }
        pb.detectPatterns(for: [.probableWebURL]) { result in
            guard case .success(let patterns) = result, patterns.contains(.probableWebURL) else { return }
            Task { @MainActor in
                guard UIPasteboard.general.changeCount == change,
                      let text = UIPasteboard.general.string else { return }
                let candidate = await batch.preview(text)
                guard UIPasteboard.general.changeCount == change, !candidate.links.isEmpty,
                      candidate.source != input else { return }
                withAnimation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion)) {
                    clipboardCandidate = candidate
                }
            }
        }
    }

    // MARK: - 内联解析结果卡片

    private func inlineVideoResultCard(_ value: VideoMetadata) -> some View {
        let formats = MediaQuality.sorted(value.availableVideoFormats.filter { !$0.isAudioOnly })
        let activeFormat = formats.first(where: { $0.formatId == inlineFormatId }) ?? formats.first
        let estimatedSize = inlineDownloadType == .videoWithAudio || inlineDownloadType == .videoOnly
            ? (activeFormat?.approximateSize ?? "")
            : ""

        return VStack(alignment: .leading, spacing: 12) {
            HStack(alignment: .top, spacing: 12) {
                OmniRemoteImage(url: value.thumbnailUrl, site: value.siteName)
                    .frame(width: 84, height: 56)
                    .clipShape(RoundedRectangle(cornerRadius: OmniRadius.inner, style: .continuous))
                    .overlay(
                        RoundedRectangle(cornerRadius: OmniRadius.inner, style: .continuous)
                            .stroke(OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline))
                    )

                VStack(alignment: .leading, spacing: 5) {
                    Text(value.title)
                        .font(.subheadline.weight(.semibold))
                        .foregroundColor(OmniPalette.onSurface)
                        .lineLimit(2)

                    HStack(spacing: 6) {
                        if !value.siteName.isEmpty {
                            Text(L(value.siteName))
                                .font(.caption2.weight(.medium))
                                .foregroundColor(OmniPalette.secondary)
                                .padding(.horizontal, 6)
                                .padding(.vertical, 2)
                                .background(OmniPalette.surfaceVariant, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                        }
                        if !value.durationText.isEmpty {
                            Text(value.durationText)
                                .font(.caption2.monospacedDigit())
                                .foregroundColor(OmniPalette.secondary)
                        }
                        if value.multiMediaList.count > 1 {
                            Text(OmniLocalization.fmt("%d 集", value.multiMediaList.count))
                                .font(.caption2.weight(.medium).monospacedDigit())
                                .foregroundColor(OmniPalette.onSurface)
                                .padding(.horizontal, 6)
                                .padding(.vertical, 2)
                                .background(OmniPalette.surfaceVariant, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                        }
                    }
                }
                Spacer(minLength: 0)
            }

            // 格式与画质选择胶囊条
            ScrollView(.horizontal, showsIndicators: false) {
                HStack(spacing: 6) {
                    ForEach(formats.prefix(6)) { option in
                        let selected = inlineDownloadType == .videoWithAudio && (activeFormat?.formatId == option.formatId)
                        Button {
                            OmniHaptics.selection()
                            withAnimation(OmniMotion.resolve(OmniMotion.microSpring, reduceMotion: reduceMotion)) {
                                inlineDownloadType = .videoWithAudio
                                inlineFormatId = option.formatId
                            }
                        } label: {
                            HStack(spacing: 4) {
                                Text(FormatSpecBadges.neutralTierText(for: option))
                                    .font(.caption.weight(.semibold).monospacedDigit())
                                if option.fps >= 50 {
                                    Text("\(option.fps)")
                                        .font(.caption2.monospacedDigit())
                                        .opacity(0.75)
                                }
                            }
                            .foregroundColor(selected ? OmniPalette.onPrimary : OmniPalette.onSurface)
                            .padding(.horizontal, 10)
                            .padding(.vertical, 6)
                            .background(selected ? OmniPalette.primary : OmniPalette.surfaceVariant, in: RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous))
                        }
                        .buttonStyle(OmniFluidPressStyle())
                    }

                    if !value.isGif {
                        let audioSelected = inlineDownloadType == .audioOnly
                        Button {
                            OmniHaptics.selection()
                            withAnimation(OmniMotion.resolve(OmniMotion.microSpring, reduceMotion: reduceMotion)) {
                                inlineDownloadType = .audioOnly
                            }
                        } label: {
                            Text(L("音频"))
                                .font(.caption.weight(.semibold))
                                .foregroundColor(audioSelected ? OmniPalette.onPrimary : OmniPalette.onSurface)
                                .padding(.horizontal, 10)
                                .padding(.vertical, 6)
                                .background(audioSelected ? OmniPalette.primary : OmniPalette.surfaceVariant, in: RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous))
                        }
                        .buttonStyle(OmniFluidPressStyle())
                    }

                    let gifSelected = inlineDownloadType == .gif
                    Button {
                        OmniHaptics.selection()
                        withAnimation(OmniMotion.resolve(OmniMotion.microSpring, reduceMotion: reduceMotion)) {
                            inlineDownloadType = .gif
                        }
                    } label: {
                        Text("GIF")
                            .font(.caption.weight(.semibold))
                            .foregroundColor(gifSelected ? OmniPalette.onPrimary : OmniPalette.onSurface)
                            .padding(.horizontal, 10)
                            .padding(.vertical, 6)
                            .background(gifSelected ? OmniPalette.primary : OmniPalette.surfaceVariant, in: RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous))
                    }
                    .buttonStyle(OmniFluidPressStyle())
                }
            }

            // 预估体积 + 加入队列 / 更多选项
            HStack(spacing: 8) {
                if !estimatedSize.isEmpty {
                    Text(estimatedSize)
                        .font(.caption.monospacedDigit())
                        .foregroundColor(OmniPalette.secondary)
                        .omniNumericTransition()
                }
                Spacer(minLength: 4)

                Button {
                    OmniHaptics.lightTap()
                    metadata = value
                    matchedRulePlan = DownloadRuleEngine.plan(
                        for: value,
                        rules: rulesStore.rules,
                        rulesEnabled: rulesStore.rulesEnabled,
                        activeRuleId: rulesStore.activeRuleId
                    )
                    showFormats = true
                } label: {
                    Text(L("更多选项"))
                        .font(.caption.weight(.semibold))
                        .foregroundColor(OmniPalette.onSurface)
                        .padding(.horizontal, 12)
                        .frame(minHeight: 34)
                        .background(OmniPalette.surfaceVariant, in: RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous))
                }
                .buttonStyle(OmniFluidPressStyle())

                Button {
                    OmniHaptics.success()
                    enqueueInlineVideo(value, selectedOption: activeFormat)
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: "arrow.down")
                            .font(.caption.weight(.bold))
                        Text(L("加入队列"))
                            .font(.caption.weight(.semibold))
                    }
                    .foregroundColor(OmniPalette.onPrimary)
                    .padding(.horizontal, 14)
                    .frame(minHeight: 34)
                    .background(OmniPalette.primary, in: RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous))
                }
                .buttonStyle(OmniFluidPressStyle())
            }
        }
        .padding(14)
        .omniCard(radius: OmniRadius.card)
    }

    private func inlineImageResultCard(_ post: ImagePost) -> some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(spacing: 12) {
                OmniRemoteImage(
                    url: post.resources.first?.url ?? "",
                    site: post.platform,
                    previewUrl: post.resources.first?.previewUrl
                )
                .frame(width: 64, height: 64)
                .clipShape(RoundedRectangle(cornerRadius: OmniRadius.inner, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: OmniRadius.inner, style: .continuous)
                        .stroke(OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline))
                )

                VStack(alignment: .leading, spacing: 4) {
                    Text(post.title)
                        .font(.subheadline.weight(.semibold))
                        .foregroundColor(OmniPalette.onSurface)
                        .lineLimit(2)
                    Text("\(L(post.platform)) · \(post.resources.count) \(L("张图片"))")
                        .font(.caption.monospacedDigit())
                        .foregroundColor(OmniPalette.secondary)
                }
                Spacer(minLength: 0)
            }

            HStack(spacing: 8) {
                Button {
                    OmniHaptics.lightTap()
                    imagePost = post
                } label: {
                    Text(L("选择图片"))
                        .font(.caption.weight(.semibold))
                        .foregroundColor(OmniPalette.onSurface)
                        .frame(maxWidth: .infinity, minHeight: 36)
                        .background(OmniPalette.surfaceVariant, in: RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous))
                }
                .buttonStyle(OmniFluidPressStyle())

                Button {
                    OmniHaptics.success()
                    enqueueAllImages(post)
                } label: {
                    Text(L("加入队列"))
                        .font(.caption.weight(.semibold))
                        .foregroundColor(OmniPalette.onPrimary)
                        .frame(maxWidth: .infinity, minHeight: 36)
                        .background(OmniPalette.primary, in: RoundedRectangle(cornerRadius: OmniRadius.control, style: .continuous))
                }
                .buttonStyle(OmniFluidPressStyle())
            }
        }
        .padding(14)
        .omniCard(radius: OmniRadius.card)
    }

    private var inlineBatchStatusCard: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                Text(L("批量队列"))
                    .font(.subheadline.weight(.semibold))
                    .foregroundColor(OmniPalette.onSurface)
                Text("\(batch.rows.filter { $0.state == "已加入" }.count)/\(batch.rows.count)")
                    .font(.caption.monospacedDigit())
                    .foregroundColor(OmniPalette.secondary)
                    .omniNumericTransition()
                Spacer()
                if batch.rows.contains(where: { $0.state == "失败" }) && !batch.running {
                    Button(L("重试失败项")) {
                        OmniHaptics.lightTap()
                        startBatch(retry: true)
                    }
                    .font(.caption.weight(.semibold))
                    .foregroundColor(OmniPalette.onSurface)
                }
                if !batch.running {
                    Button(L("清空")) {
                        OmniHaptics.lightTap()
                        withAnimation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion)) {
                            batch.clear()
                        }
                    }
                    .font(.caption)
                    .foregroundColor(OmniPalette.secondary)
                }
            }

            if !batch.notice.isEmpty {
                Text(batch.notice)
                    .font(.caption)
                    .foregroundColor(OmniPalette.secondary)
            }

            ForEach(batch.rows.prefix(8)) { row in
                HStack(spacing: 8) {
                    Text(L(row.state))
                        .font(.caption2.weight(.semibold))
                        .foregroundColor(
                            row.state == "失败" ? OmniPalette.error
                            : row.state == "已加入" ? OmniPalette.success
                            : OmniPalette.secondary
                        )
                        .frame(width: 44, alignment: .leading)
                    Text(compactDisplayURL(row.url))
                        .font(.caption.monospaced())
                        .foregroundColor(OmniPalette.onSurface)
                        .lineLimit(1)
                        .truncationMode(.middle)
                    Spacer(minLength: 4)
                    if row.count > 0 {
                        Text("+\(row.count)")
                            .font(.caption2.monospacedDigit().weight(.semibold))
                            .foregroundColor(OmniPalette.secondary)
                    }
                }
                .padding(.vertical, 2)
            }
        }
        .padding(14)
        .omniCard(radius: OmniRadius.card)
    }

    // MARK: - 业务调度逻辑（完整复用既有解析、规则、合集与批量能力）

    private func showTransientToast(_ text: String) {
        toastDismissTask?.cancel()
        withAnimation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion)) {
            toast = text
        }
        toastDismissTask = Task {
            try? await Task.sleep(nanoseconds: 3_000_000_000)
            guard !Task.isCancelled else { return }
            withAnimation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion)) {
                toast = ""
            }
        }
    }

    private func enqueueInlineVideo(_ value: VideoMetadata, selectedOption: FormatOption?) {
        MediaSources.shared.remember(value)
        let kind = inlineDownloadType
        let container = settings.defaultVideoContainer.rawValue
        let dup = settings.duplicatePolicy.rawValue
        let task = DownloadTask(
            url: value.url,
            title: value.title,
            author: value.author,
            thumbnailUrl: value.thumbnailUrl,
            downloadType: kind,
            selectedResolution: kind == .gif ? "GIF" : (kind == .audioOnly ? inlineAudioFormat.rawValue.uppercased() : (selectedOption?.resolutionLabel ?? L("最高可用"))),
            audioFormat: inlineAudioFormat,
            selectedVideoFormatId: selectedOption?.formatId,
            mediaId: value.mediaId,
            expectedDurationMs: selectedOption?.sourceDurationMs ?? value.expectedDurationMs,
            selectedWidth: selectedOption?.width,
            selectedHeight: selectedOption?.height,
            saveCover: false,
            selectedFPS: selectedOption?.fps,
            selectedDynamicRange: selectedOption?.dynamicRange,
            selectedCodec: selectedOption?.vcodec,
            duplicatePolicy: dup,
            videoContainer: container
        )
        downloadManager.addTask(task)
        showTransientToast(L("已加入下载队列"))
    }

    private func enqueueAllImages(_ post: ImagePost) {
        guard !post.resources.isEmpty else { return }
        MediaSources.shared.remember(post)
        let group = post.resources.count > 1 ? UUID().uuidString : nil
        downloadManager.addTasks(post.resources.enumerated().map { index, row in
            DownloadTask(
                url: post.url,
                title: post.resources.count > 1 ? "\(post.title)_\(index + 1)" : post.title,
                author: post.author,
                thumbnailUrl: row.url,
                downloadType: .image,
                collectionId: group,
                collectionTitle: group == nil ? nil : post.title,
                episodeIndex: group == nil ? 0 : index + 1,
                episodeTotal: group == nil ? 0 : post.resources.count,
                mediaId: post.contentId,
                imagePlatform: post.platform,
                selectedImageIds: [row.id]
            )
        })
        showTransientToast(L("已加入下载队列"))
    }

    private func triggerSmartParse() {
        guard !isBusy else { return }
        let raw = input
        guard !raw.isEmpty else { return }
        if let preview = inputPreview, preview.source == raw {
            submit(preview)
            return
        }
        // 点击可能早于防抖预览返回。始终用点击当时的文本，输入变化后丢弃旧结果。
        submission = Task {
            let preview = await batch.preview(raw)
            guard !Task.isCancelled else { return }
            submission = nil
            guard input == raw else { return }
            inputPreview = preview
            submit(preview)
        }
    }

    private func submit(_ preview: BatchInput.Preview) {
        guard !preview.isBlank else { return }
        if preview.links.count > 100 {
            error = L("单次最多 100 条链接，请拆分后导入")
        } else if preview.links.count >= 2 {
            error = ""
            batch.draft = preview.source
            startBatch(retry: false, preview: preview)
        } else if let first = preview.links.first {
            start(first)
        } else {
            error = L("请输入有效链接")
        }
    }

    private func startBatch(retry: Bool, preview: BatchInput.Preview? = nil) {
        batch.start(manager: downloadManager, capture: { url in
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
                    throw OmniPlatform.error("BROWSER_ASSIST_REQUIRED", "请单独解析此 YouTube 链接以验证播放器")
                }
                return try await browser.capture(url)
            }
        }, retry: retry, preview: preview)
    }

    private func pruneExpiredOrChangedRetention() {
        if let entry = retainedVideo, !matches(entry) { retainedVideo = nil }
        if let entry = retainedImage, !matches(entry) { retainedImage = nil }
    }

    private func cancel() {
        submission?.cancel()
        submission = nil
        generation = UUID()
        analysis?.cancel()
        analysis = nil
        analyzing = false
        stage = ""
        browser.close()
    }

    private func openIncoming(_ url: String) {
        // 等图集退场再解析，避免缓存命中时新面板被旧弹窗遮挡。
        if imagePost != nil || pendingImageDismissURL != nil {
            pendingImageDismissURL = url
            imagePost = nil
        } else {
            start(url)
        }
    }

    private func start(_ raw: String) {
        cancel()
        error = ""
        toast = ""
        let epoch = generation
        let clean = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        let value = clean.range(of: #"^BV[a-zA-Z0-9]{10}$"#, options: .regularExpression) != nil
            ? "https://www.bilibili.com/video/" + clean
            : (UrlSniffer.extractFirstUrl(from: clean) ?? clean)
        guard NativeMediaParser.safeURL(value) else {
            error = L("请输入有效链接")
            return
        }
        input = value

        // 若同一链接仍在保留期内且无待重试任务，直接展开结果面板
        if downloadManager.pendingRetry == nil {
            let scope = PlatformSession.shared.generation(OmniPlatform.detect(value))
            if let entry = retainedVideo, entry.isValid(for: value, scope: scope) {
                seedInlineSelection(for: entry.value)
                metadata = entry.value
                matchedRulePlan = DownloadRuleEngine.plan(
                    for: entry.value,
                    rules: rulesStore.rules,
                    rulesEnabled: rulesStore.rulesEnabled,
                    activeRuleId: rulesStore.activeRuleId
                )
                return
            }
            if let entry = retainedImage, entry.isValid(for: value, scope: scope) {
                imagePost = entry.value
                return
            }
        }

        analyzing = true
        stage = L("正在读取视频信息…")
        analysis = Task {
            defer { if generation == epoch { analyzing = false; stage = "" } }
            do {
                let url = await UrlSniffer.resolveRedirects(for: value)
                try Task.checkCancellation()
                guard generation == epoch else { return }
                input = url
                if OmniPlatform.detect(url) == "YouTube" {
                    youtubeURL = url
                    showYouTube = true
                    return
                }
                let result: CapturedTarget
                do {
                    var native = try await MediaResolver.analyze(url)
                    if native.siteName == "抖音", DouyinQuality.needsPage(native) {
                        stage = L("正在自动补全画质…")
                        do {
                            if case .video(let page) = try await browser.capture(url) {
                                native = try DouyinQuality.merge(native, page)
                            }
                        } catch is CancellationError {
                            throw CancellationError()
                        } catch {
                            native.qualityWarning = L("已保留当前可用源；更高画质尚未确认，可在浏览器验证后重试。")
                        }
                    }
                    result = .video(native)
                } catch MediaRouting.images(let post) {
                    result = .images(post)
                } catch is CancellationError {
                    throw CancellationError()
                } catch {
                    let message = error.localizedDescription
                    if ["NO_MEDIA", "MEDIA_ID_MISMATCH", "RATE_LIMITED", "ACCESS_DENIED", "ACCESS_UNCONFIRMED", "DRM", "PREVIEW_ONLY"].contains(where: message.contains) || OmniPlatform.detect(url) == "哔哩哔哩" {
                        throw error
                    }
                    stage = L("正在自动补全画质…")
                    result = try await browser.capture(url)
                }
                guard generation == epoch, !Task.isCancelled else { return }
                await accept(result)
            } catch is CancellationError {
            } catch {
                if generation == epoch { self.error = error.localizedDescription }
            }
        }
    }

    private func seedInlineSelection(for value: VideoMetadata) {
        let sorted = MediaQuality.sorted(value.availableVideoFormats.filter { !$0.isAudioOnly })
        inlineDownloadType = value.isGif ? .gif : .videoWithAudio
        inlineFormatId = sorted.first?.formatId ?? ""
    }

    private func accept(_ result: CapturedTarget) async {
        guard !Task.isCancelled else { return }
        let request = generation
        let source = input
        switch result {
        case .video(let original):
            stage = L("正在核对视频尺寸…")
            let value: VideoMetadata
            do { value = try await NativeMP4Probe.confirm(original) } catch { return }
            guard !Task.isCancelled else { return }

            let scope = value.sourceScope ?? PlatformSession.shared.generation(value.siteName)
            let entry = await ParsedResultRetention.builder.video(value, input: source, scope: scope)
            guard !Task.isCancelled, generation == request, input == source else { return }
            guard scope == PlatformSession.shared.generation(value.siteName) else {
                error = L("媒体源已过期或账号/网络已变化，请重新解析原链接")
                return
            }
            seedInlineSelection(for: value)
            withAnimation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion)) {
                retainedVideo = entry
                retainedImage = nil
            }
            metadata = value
            MediaSources.shared.remember(value)

            let plan = DownloadRuleEngine.plan(
                for: value,
                rules: rulesStore.rules,
                rulesEnabled: rulesStore.rulesEnabled,
                activeRuleId: rulesStore.activeRuleId
            )
            matchedRulePlan = plan

            let refreshed = downloadManager.acceptRefreshed(value)
            if refreshed {
                if browser.visible { browser.visible = false }
                return
            }

            if let plan = plan, plan.autoDownload, (plan.downloadType == .audioOnly || plan.downloadType == .gif || plan.selectedFormat != nil) {
                let policy = AppSettings.shared.quickDownloadMultiPolicy
                let multiList = value.multiMediaList
                if multiList.count > 1 && policy == .ask {
                    if browser.visible {
                        pendingFormats = true
                        browser.visible = false
                    } else {
                        showFormats = true
                    }
                    return
                }
                if browser.visible { browser.visible = false }
                let targets: [VideoMetadata]
                if multiList.count > 1 && policy == .all {
                    targets = multiList
                } else if multiList.count > 1 {
                    let cleanInput = input.trimmingCharacters(in: .whitespacesAndNewlines)
                    let matchedEp = multiList.first(where: { $0.url == cleanInput }) ?? multiList[0]
                    targets = [matchedEp]
                } else {
                    targets = [value]
                }
                let groupId = targets.count > 1 ? UUID().uuidString : nil
                let tasks: [DownloadTask] = targets.enumerated().map { idx, ep in
                    let epPlan = targets.count > 1 ? (DownloadRuleEngine.plan(for: ep, rules: [plan.rule], rulesEnabled: true, activeRuleId: plan.rule.id) ?? plan) : plan
                    let chosen = epPlan.selectedFormat ?? ep.availableVideoFormats.first
                    return DownloadTask(
                        url: ep.url,
                        title: ep.title,
                        author: ep.author,
                        thumbnailUrl: ep.thumbnailUrl,
                        downloadType: epPlan.downloadType,
                        selectedResolution: chosen?.resolutionLabel ?? (epPlan.downloadType == .gif ? "GIF" : "best"),
                        audioFormat: epPlan.audioFormat,
                        collectionId: groupId,
                        collectionTitle: groupId == nil ? nil : value.title,
                        episodeIndex: groupId == nil ? 0 : idx + 1,
                        episodeTotal: groupId == nil ? 0 : targets.count,
                        selectedVideoFormatId: chosen?.formatId,
                        mediaId: ep.mediaId,
                        expectedDurationMs: chosen?.sourceDurationMs ?? ep.expectedDurationMs,
                        selectedWidth: chosen?.width,
                        selectedHeight: chosen?.height,
                        saveCover: epPlan.saveCover,
                        selectedFPS: chosen?.fps,
                        selectedDynamicRange: chosen?.dynamicRange,
                        selectedCodec: chosen?.vcodec,
                        duplicatePolicy: epPlan.duplicatePolicy?.rawValue,
                        videoContainer: epPlan.container.rawValue
                    )
                }
                if tasks.count == 1, let singleTask = tasks.first {
                    downloadManager.addTask(singleTask)
                } else if !tasks.isEmpty {
                    downloadManager.addTasks(tasks)
                }
                OmniHaptics.success()
                showTransientToast(OmniLocalization.fmt("已按规则「%s」自动加入下载队列", plan.rule.name))
                return
            }

            if browser.visible {
                browser.visible = false
            }

        case .images(let post):
            let scope = post.sourceScope ?? PlatformSession.shared.generation(post.platform)
            let entry = await ParsedResultRetention.builder.images(post, input: source, scope: scope)
            guard !Task.isCancelled, generation == request, input == source else { return }
            guard scope == PlatformSession.shared.generation(post.platform) else {
                error = L("媒体源已过期或账号/网络已变化，请重新解析原链接")
                return
            }
            withAnimation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion)) {
                retainedImage = entry
                retainedVideo = nil
            }
            if browser.visible { browser.visible = false }
            if downloadManager.acceptRefreshedImages(post) { return }
            let imgCtx = RuleMatchContext(
                url: post.url,
                platform: post.platform,
                title: post.title,
                author: post.author,
                durationSec: 0,
                mediaType: "images"
            )
            if let imgRule = DownloadRuleEngine.match(
                rules: rulesStore.rules,
                rulesEnabled: rulesStore.rulesEnabled,
                activeRuleId: rulesStore.activeRuleId,
                context: imgCtx
            ), imgRule.execution.action == "auto_download", !post.resources.isEmpty {
                let policy = AppSettings.shared.quickDownloadMultiPolicy
                if post.resources.count > 1 && policy == .ask {
                    imagePost = post
                    return
                }
                let rows = (post.resources.count > 1 && policy == .single) ? Array(post.resources.prefix(1)) : post.resources
                MediaSources.shared.remember(post)
                let group = rows.count > 1 ? UUID().uuidString : nil
                downloadManager.addTasks(rows.enumerated().map { index, row in
                    DownloadTask(
                        url: post.url,
                        title: rows.count > 1 ? "\(post.title)_\(index + 1)" : post.title,
                        author: post.author,
                        thumbnailUrl: row.url,
                        downloadType: .image,
                        collectionId: group,
                        collectionTitle: group == nil ? nil : post.title,
                        episodeIndex: group == nil ? 0 : index + 1,
                        episodeTotal: group == nil ? 0 : rows.count,
                        mediaId: post.contentId,
                        imagePlatform: post.platform,
                        selectedImageIds: [row.id]
                    )
                })
                OmniHaptics.success()
                showTransientToast(OmniLocalization.fmt("已按规则「%s」自动加入下载队列", imgRule.name))
                return
            }
        }
    }

    private func validate() {
        if OmniPlatform.detect(input) == "哔哩哔哩" {
            analysis?.cancel()
            bilibiliLogin = true
            retryAfterLogin = false
            analysis = Task {
                do {
                    try await browser.prepare(input, login: true)
                    browser.present()
                } catch {
                    if !Task.isCancelled { self.error = error.localizedDescription }
                }
            }
            return
        }
        bilibiliLogin = false
        analysis?.cancel()
        error = ""
        browser.present()
        analyzing = true
        stage = L("等待平台验证…")
        let epoch = generation
        analysis = Task {
            defer { if generation == epoch { analyzing = false; stage = "" } }
            do {
                let value = try await browser.capture(input, reuse: true, budget: 120)
                await accept(value)
            } catch is CancellationError {
            } catch {
                guard !Task.isCancelled, generation == epoch else { return }
                browser.notice = error.localizedDescription
                self.error = error.localizedDescription
            }
        }
    }
}

/// 独立观察聚合速率的条件状态条（仅队列存在活跃下载时呈现，空闲时零占位，隔离高频刷新）。
@MainActor
private struct HomeActiveSpeedStrip: View {
    let language: String
    let onOpenTasks: () -> Void

    @ObservedObject private var aggregate = TaskProgressStore.shared.aggregate
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        if aggregate.activeCount > 0 {
            Button {
                OmniHaptics.lightTap()
                onOpenTasks()
            } label: {
                HStack(spacing: 8) {
                    Circle()
                        .fill(OmniPalette.primary)
                        .frame(width: 6, height: 6)

                    Text(OmniLocalization.fmt("进行中 %d 项", aggregate.activeCount))
                        .font(.caption.weight(.semibold).monospacedDigit())
                        .foregroundColor(OmniPalette.onSurface)
                        .omniNumericTransition()

                    Spacer(minLength: 4)

                    if !aggregate.formattedSpeed.isEmpty {
                        Text(aggregate.formattedSpeed)
                            .font(.caption.monospacedDigit().weight(.medium))
                            .foregroundColor(OmniPalette.secondary)
                            .omniNumericTransition()
                    }

                    Image(systemName: "chevron.right")
                        .font(.caption2.weight(.semibold))
                        .foregroundColor(OmniPalette.secondary)
                }
                .padding(.horizontal, 14)
                .padding(.vertical, 10)
                .omniCard(radius: OmniRadius.card)
            }
            .buttonStyle(OmniFluidPressStyle())
            .transition(reduceMotion ? .opacity : .opacity.combined(with: .offset(y: -4)))
        }
    }
}

struct RelayBrowserSheet: View {
    let site: RelaySite
    let initialVideoUrl: String
    @Environment(\.presentationMode) private var presentationMode
    @EnvironmentObject var downloadManager: DownloadManager

    @State private var sniffedMediaList: [SniffedMediaItem] = []
    @State private var showSnifferSheet: Bool = false
    @State private var webTitle: String = ""
    @State private var canGoBack: Bool = false
    @State private var webView: WKWebView? = nil

    var body: some View {
        OmniNavigationContainer {
            ZStack(alignment: .bottom) {
                RelayWebViewRepresentable(
                    url: targetInitialUrl,
                    videoUrlToInject: initialVideoUrl,
                    onTitleChanged: { self.webTitle = $0 },
                    onMediaSniffed: { url, title in
                        handleSniffedMedia(url: url, title: title)
                    },
                    webViewRef: { self.webView = $0 }
                )
                .ignoresSafeArea(edges: .bottom)

                if !sniffedMediaList.isEmpty {
                    VStack(spacing: 8) {
                        HStack(spacing: 10) {
                            ZStack {
                                Circle()
                                    .fill(OmniPalette.primary)
                                    .frame(width: 32, height: 32)
                                Image(systemName: "bolt.fill")
                                    .foregroundColor(OmniPalette.onPrimary)
                                    .font(.system(size: 14, weight: .semibold))
                            }

                            VStack(alignment: .leading, spacing: 2) {
                                Text(OmniLocalization.fmt("已捕获 %d 个媒体", sniffedMediaList.count))
                                    .font(.system(size: 13, weight: .bold))
                                    .foregroundColor(.primary)
                                if let first = sniffedMediaList.first {
                                    Text(OmniLocalization.fmt("最新: [%s] %s", OmniLocalization.text(first.format), first.host.isEmpty ? OmniLocalization.text("直链 CDN") : first.host))
                                        .font(.system(size: 11))
                                        .foregroundColor(.secondary)
                                        .lineLimit(1)
                                }
                            }

                            Spacer()

                            Button(action: { showSnifferSheet = true }) {
                                Text(OmniLocalization.text("列表"))
                                    .font(.system(size: 12, weight: .semibold))
                                    .foregroundColor(OmniPalette.primary)
                                    .padding(.horizontal, 10)
                                    .padding(.vertical, 6)
                                    .background(OmniPalette.primaryContainer, in: Capsule())
                            }

                            Button(action: startDownloadLatest) {
                                Text(OmniLocalization.text("下载最新"))
                                    .font(.system(size: 12, weight: .bold))
                                    .foregroundColor(OmniPalette.onPrimary)
                                    .padding(.horizontal, 10)
                                    .padding(.vertical, 6)
                                    .background(OmniPalette.primary, in: Capsule())
                            }
                        }
                        .padding(12)
                        .omniCard(radius: 16)
                        .shadow(color: Color.black.opacity(0.12), radius: 10, x: 0, y: 4)
                    }
                    .padding(.horizontal, 14)
                    .padding(.bottom, 12)
                    .transition(.move(edge: .bottom).combined(with: .opacity))
                }
            }
            .navigationTitle(webTitle.isEmpty ? site.name : webTitle)
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(OmniLocalization.text("关闭")) {
                        presentationMode.wrappedValue.dismiss()
                    }
                }
                ToolbarItem(placement: .navigationBarTrailing) {
                    HStack(spacing: 8) {
                        Button(action: { showSnifferSheet = true }) {
                            HStack(spacing: 4) {
                                Image(systemName: "waveform.badge.magnifyingglass")
                                Text("\(sniffedMediaList.count)")
                                    .font(.caption.monospaced().bold())
                            }
                            .padding(.horizontal, 8)
                            .padding(.vertical, 4)
                            .background(sniffedMediaList.isEmpty ? Color.gray.opacity(0.15) : OmniPalette.primaryContainer, in: Capsule())
                            .foregroundColor(sniffedMediaList.isEmpty ? .secondary : OmniPalette.primary)
                        }

                        Button(action: { webView?.reload() }) {
                            Image(systemName: "arrow.clockwise")
                        }
                    }
                }
            }
            .sheet(isPresented: $showSnifferSheet) {
                SnifferManagerSheet(
                    items: $sniffedMediaList,
                    onDownloadItem: { item in
                        startDownload(item: item)
                    },
                    onTriggerDeepSearch: {
                        triggerDeepSearch()
                    }
                )
            }
        }
    }

    private var targetInitialUrl: URL {
        var clean = site.url
        if clean.lowercased().contains("greenvideo.cc") && !initialVideoUrl.isEmpty {
            let sep = clean.contains("?") ? "&" : "?"
            clean += "\(sep)url=\(initialVideoUrl.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? "")"
        }
        return URL(string: clean) ?? URL(string: site.url)!
    }

    private func detectMediaFormat(url: String) -> String {
        let lower = url.lowercased()
        if lower.contains(".m3u8") { return "M3U8" }
        if lower.contains(".mp4") { return "MP4" }
        if lower.contains(".m4a") || lower.contains(".mp3") || lower.contains(".aac") || lower.contains(".flac") { return "音频" }
        if lower.contains(".webm") { return "WebM" }
        if lower.contains(".flv") { return "FLV" }
        return "视频"
    }

    private func handleSniffedMedia(url: String, title: String) {
        let (unpackedUrl, unpackedTitle) = UrlSniffer.unpackDirectMediaUrl(rawUrl: url, defaultTitle: title.isEmpty ? OmniLocalization.fmt("%s 视频", OmniLocalization.text(site.name)) : title)
        guard UrlSniffer.isDirectMediaUrl(urlString: unpackedUrl) else { return }

        let host = URL(string: unpackedUrl)?.host ?? ""
        let format = detectMediaFormat(url: unpackedUrl)

        DispatchQueue.main.async {
            if !self.sniffedMediaList.contains(where: { $0.url.lowercased() == unpackedUrl.lowercased() }) {
                let newItem = SniffedMediaItem(
                    url: unpackedUrl,
                    title: unpackedTitle,
                    format: format,
                    host: host
                )
                withAnimation(OmniMotion.smooth) {
                    self.sniffedMediaList.insert(newItem, at: 0)
                }
            }
        }
    }

    private func startDownloadLatest() {
        guard let first = sniffedMediaList.first else { return }
        startDownload(item: first)
    }

    private func startDownload(item: SniffedMediaItem) {
        var origin = URLComponents(string: site.url)
        origin?.path = "/"; origin?.query = nil; origin?.fragment = nil; origin?.user = nil; origin?.password = nil
        let title = item.title.isEmpty ? OmniLocalization.fmt("%s 视频", OmniLocalization.text(site.name)) : item.title
        let format = FormatOption(formatId: item.url, resolutionLabel: OmniLocalization.text("浏览器确认源（尺寸未知）"), ext: item.format.lowercased(), sourceUrl: item.url, sourceHeaders: ["Referer": origin?.string ?? ""])
        var metadata = VideoMetadata(url: item.url, title: title, siteName: OmniPlatform.detect(item.url), availableVideoFormats: [format])
        metadata.sourceScope = PlatformSession.shared.generation(metadata.siteName)
        metadata.qualityEvidence = OmniLocalization.text("用户确认的浏览器媒体源，下载后核对实际尺寸。")
        MediaSources.shared.remember(metadata)
        let task = DownloadTask(
            url: item.url,
            title: title,
            downloadType: item.format == "音频" ? .audioOnly : .videoWithAudio,
            selectedResolution: format.resolutionLabel,
            selectedVideoFormatId: format.formatId,
            sourceReferer: origin?.string
        )
        downloadManager.addTask(task)
        showSnifferSheet = false
        presentationMode.wrappedValue.dismiss()
    }

    private func triggerDeepSearch() {
        webView?.evaluateJavaScript("if (window.__omniDeepSearch) { window.__omniDeepSearch(); } else { 0; }", completionHandler: nil)
    }
}

struct SnifferManagerSheet: View {
    @Binding var items: [SniffedMediaItem]
    let onDownloadItem: (SniffedMediaItem) -> Void
    let onTriggerDeepSearch: () -> Void
    @Environment(\.presentationMode) private var presentationMode

    var body: some View {
        OmniNavigationContainer {
            VStack(spacing: 0) {
                HStack(spacing: 12) {
                    Button(action: onTriggerDeepSearch) {
                        Label(OmniLocalization.text("深度搜索"), systemImage: "magnifyingglass")
                            .font(.subheadline.weight(.medium))
                            .padding(.horizontal, 12)
                            .padding(.vertical, 6)
                            .background(OmniPalette.primaryContainer, in: Capsule())
                            .foregroundColor(OmniPalette.onPrimaryContainer)
                    }

                    Button(action: copyAllUrls) {
                        Label(OmniLocalization.text("复制全部"), systemImage: "doc.on.doc")
                            .font(.subheadline.weight(.medium))
                            .padding(.horizontal, 12)
                            .padding(.vertical, 6)
                            .background(OmniPalette.surfaceVariant, in: Capsule())
                            .foregroundColor(OmniPalette.onSurface)
                    }

                    Spacer()

                    Button {
                        items.removeAll()
                    } label: {
                        Image(systemName: "trash")
                            .foregroundColor(OmniPalette.error)
                    }
                }
                .padding(14)
                .background(OmniPalette.surface)

                Divider()

                if items.isEmpty {
                    VStack(spacing: 12) {
                        Spacer()
                        Image(systemName: "waveform.badge.magnifyingglass")
                            .font(.system(size: 38, weight: .light))
                            .foregroundColor(.secondary)
                        Text(OmniLocalization.text("暂未嗅探到媒体流"))
                            .font(.subheadline.weight(.medium))
                        Text(OmniLocalization.text("播放视频或点击上方「深度搜索」主动挖掘隐藏媒体"))
                            .font(.caption)
                            .foregroundColor(.secondary)
                            .multilineTextAlignment(.center)
                            .padding(.horizontal, 24)
                        Spacer()
                    }
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                } else {
                    List {
                        ForEach(items) { item in
                            HStack(spacing: 10) {
                                Text(OmniLocalization.text(item.format))
                                    .font(.system(size: 11, weight: .bold))
                                    .foregroundColor(.white)
                                    .padding(.horizontal, 6)
                                    .padding(.vertical, 3)
                                    .background(badgeColor(for: item.format), in: RoundedRectangle(cornerRadius: 6))

                                VStack(alignment: .leading, spacing: 2) {
                                    Text(item.title)
                                        .font(.system(size: 13, weight: .semibold))
                                        .lineLimit(1)
                                    Text(OmniLocalization.fmt("来源: %s", item.host.isEmpty ? OmniLocalization.text("直链 CDN") : item.host))
                                        .font(.system(size: 11))
                                        .foregroundColor(.secondary)
                                    Text(item.url)
                                        .font(.system(size: 10))
                                        .foregroundColor(OmniPalette.primary.opacity(0.85))
                                        .lineLimit(1)
                                }

                                Spacer()

                                Button {
                                    UIPasteboard.general.string = item.url
                                    OmniHaptics.success()
                                } label: {
                                    Image(systemName: "doc.on.doc")
                                        .font(.system(size: 13))
                                        .foregroundColor(.secondary)
                                        .padding(6)
                                }
                                .buttonStyle(.borderless)

                                Button {
                                    onDownloadItem(item)
                                } label: {
                                    Text(OmniLocalization.text("下载"))
                                        .font(.system(size: 12, weight: .bold))
                                        .foregroundColor(OmniPalette.onPrimary)
                                        .padding(.horizontal, 10)
                                        .padding(.vertical, 5)
                                        .background(OmniPalette.primary, in: Capsule())
                                }
                                .buttonStyle(.borderless)
                            }
                            .padding(.vertical, 2)
                        }
                    }
                    .listStyle(.plain)
                }
            }
            .navigationTitle(OmniLocalization.fmt("嗅探列表 (%d)", items.count))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button(OmniLocalization.text("完成")) {
                        presentationMode.wrappedValue.dismiss()
                    }
                }
            }
        }
        .omniMediumLargeSheet()
    }

    private func copyAllUrls() {
        guard !items.isEmpty else { return }
        UIPasteboard.general.string = items.map { $0.url }.joined(separator: "\n")
        OmniHaptics.success()
    }

    private func badgeColor(for format: String) -> Color {
        switch format {
        case "M3U8": return .orange
        case "MP4": return .blue
        case "音频": return .green
        case "WebM": return .purple
        default: return .gray
        }
    }
}

/// 基于 WKWebView 的媒体嗅探桥接（使用非持久化 DataStore 隔离会话 Cookie）。
struct RelayWebViewRepresentable: UIViewRepresentable {
    let url: URL
    let videoUrlToInject: String
    let onTitleChanged: (String) -> Void
    let onMediaSniffed: (String, String) -> Void
    let webViewRef: (WKWebView) -> Void

    func makeCoordinator() -> Coordinator { Coordinator(self) }

    func makeUIView(context: Context) -> WKWebView {
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .nonPersistent()
        config.allowsInlineMediaPlayback = true
        let contentController = WKUserContentController()
        contentController.add(context.coordinator, name: "OmniSniffer")
        config.userContentController = contentController

        let wv = WKWebView(frame: .zero, configuration: config)
        wv.navigationDelegate = context.coordinator
        wv.uiDelegate = context.coordinator
        wv.customUserAgent = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1"
        webViewRef(wv)
        wv.load(URLRequest(url: url))
        return wv
    }

    func updateUIView(_ uiView: WKWebView, context: Context) {}

    class Coordinator: NSObject, WKNavigationDelegate, WKUIDelegate, WKScriptMessageHandler {
        let parent: RelayWebViewRepresentable
        init(_ parent: RelayWebViewRepresentable) { self.parent = parent }

        func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
            if message.name == "OmniSniffer", let dict = message.body as? [String: String], let mediaUrl = dict["url"] {
                DispatchQueue.main.async {
                    self.parent.onMediaSniffed(mediaUrl, dict["title"] ?? "")
                }
            }
        }

        func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
            if let title = webView.title {
                parent.onTitleChanged(title)
            }
            injectCatCatchSniffScript(webView)
        }

        func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
            if let targetUrl = navigationAction.request.url?.absoluteString {
                if UrlSniffer.isDirectMediaUrl(urlString: targetUrl) {
                    DispatchQueue.main.async {
                        self.parent.onMediaSniffed(targetUrl, webView.title ?? "")
                    }
                }
            }
            decisionHandler(.allow)
        }

        private func injectCatCatchSniffScript(_ webView: WKWebView) {
            let js = #"""
            (function() {
                if (window.__omniCatCatchInjected) return;
                window.__omniCatCatchInjected = true;

                function report(url, title) {
                    if (url && typeof url === 'string' && url.startsWith('http')) {
                        var lower = url.toLowerCase();
                        var isMedia = lower.includes('.mp4') || lower.includes('.m3u8') ||
                                      lower.includes('.m4a') || lower.includes('.mp3') ||
                                      lower.includes('.webm') || lower.includes('.flv') ||
                                      lower.includes('dl.snapcdn.app') || lower.includes('video.twimg.com') ||
                                      lower.includes('googlevideo.com/videoplayback') || lower.includes('byteoversea.com') ||
                                      lower.includes('ibytedtos.com') || lower.includes('tiktokcdn.com') ||
                                      lower.includes('douyinvod.com') || lower.includes('snssdk.com') ||
                                      lower.includes('yximgs.com') || lower.includes('xhscdn.com');
                        var isApi = lower.includes('/api/') || lower.includes('/ajax/') || lower.includes('/extract/') || lower.includes('cnsimpleextract');
                        if (isMedia && !isApi) {
                            window.webkit.messageHandlers.OmniSniffer.postMessage({ url: url, title: title || document.title || '' });
                        }
                    }
                }

                try {
                    var origFetch = window.fetch;
                    if (origFetch) {
                        window.fetch = function() {
                            try {
                                var reqUrl = typeof arguments[0] === 'string' ? arguments[0] : (arguments[0] && arguments[0].url ? arguments[0].url : '');
                                if (reqUrl) report(reqUrl);
                            } catch(e) {}
                            return origFetch.apply(this, arguments);
                        };
                    }
                } catch(e) {}

                try {
                    var origOpen = XMLHttpRequest.prototype.open;
                    XMLHttpRequest.prototype.open = function(method, url) {
                        try {
                            if (url && typeof url === 'string') report(url);
                        } catch(e) {}
                        return origOpen.apply(this, arguments);
                    };
                } catch(e) {}

                try {
                    var origPlay = HTMLMediaElement.prototype.play;
                    HTMLMediaElement.prototype.play = function() {
                        try {
                            var src = this.currentSrc || this.src;
                            if (src) report(src);
                        } catch(e) {}
                        return origPlay.apply(this, arguments);
                    };
                } catch(e) {}

                function scanDOM() {
                    try {
                        var videos = document.querySelectorAll('video, audio, source');
                        for (var i = 0; i < videos.length; i++) {
                            var src = videos[i].src || videos[i].getAttribute('src') || videos[i].getAttribute('data-src') || '';
                            if (src) report(src);
                        }
                    } catch(e) {}
                }
                scanDOM();
                setInterval(scanDOM, 1500);

                window.__omniDeepSearch = function() {
                    scanDOM();
                    var count = 0;
                    try {
                        var html = document.documentElement.innerHTML;
                        var regex = /(https?:\/\/[^"'\s\\]+?\.(mp4|m3u8|m4a|mp3|flv|webm)(\?[^"'\s\\]*)?)/gi;
                        var match;
                        while ((match = regex.exec(html)) !== null) {
                            report(match[1]);
                            count++;
                        }
                    } catch(e) {}
                    return count;
                };
            })();
            """#
            webView.evaluateJavaScript(js, completionHandler: nil)
        }
    }
}
