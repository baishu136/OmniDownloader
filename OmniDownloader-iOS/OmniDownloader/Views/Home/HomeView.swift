import SwiftUI
import WebKit

struct SniffedMediaItem: Identifiable, Equatable {
    let id = UUID().uuidString
    let url: String
    let title: String
    let format: String
    let host: String
    let timestamp = Date()
}

/// iOS 1.0 极简原生首页：移除大尺寸品牌 Logo，保留解析保留卡片、下载规则自动化、22 平台顺序与中转嗅探。
@MainActor
struct HomeView: View {
    @EnvironmentObject private var downloadManager: DownloadManager
    @ObservedObject private var preferences = CookieStore.shared
    @ObservedObject private var updates = AppUpdates.shared
    @ObservedObject private var rulesStore = DownloadRulesStore.shared
    @StateObject private var browser = PlatformBrowser()
    @Environment(\.scenePhase) private var scenePhase
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @AppStorage("omni.language") private var language = "system"

    @State private var input = ""
    @State private var analyzing = false
    @State private var stage = ""
    @State private var error = ""
    @State private var toast = ""
    @State private var metadata: VideoMetadata?
    @State private var matchedRulePlan: RuleExecutionPlan?
    @State private var imagePost: ImagePost?
    @State private var retainedVideo: ParsedResultRetention.Entry<VideoMetadata>?
    @State private var retainedImage: ParsedResultRetention.Entry<ImagePost>?
    @State private var showCatalog = false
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

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    private var currentScope: String {
        PlatformSession.shared.generation(OmniPlatform.detect(input))
    }

    private var validRetainedVideo: VideoMetadata? {
        guard let entry = retainedVideo, entry.isValid(for: input, scope: currentScope) else { return nil }
        return entry.value
    }

    private var validRetainedImage: ImagePost? {
        guard let entry = retainedImage, entry.isValid(for: input, scope: currentScope) else { return nil }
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

                ScrollView {
                    VStack(alignment: .leading, spacing: 16) {
                        // 平台徽标栏（严格 22 项顺序，默认折叠）
                        OmniPlatformChips(collapsible: true)

                        // 更新提示条
                        if let url = updates.releaseURL {
                            Link(destination: url) {
                                HStack(spacing: 10) {
                                    Image(systemName: "arrow.down.app.fill")
                                        .font(.title3)
                                        .foregroundColor(OmniPalette.primary)
                                    VStack(alignment: .leading, spacing: 2) {
                                        Text("\(L("发现 iOS 更新")) \(updates.version)")
                                            .font(.subheadline.weight(.semibold))
                                            .foregroundColor(OmniPalette.onSurface)
                                        Text(L("点击前往查看更新内容"))
                                            .font(.caption)
                                            .foregroundColor(OmniPalette.secondary)
                                    }
                                    Spacer()
                                    Image(systemName: "chevron.right")
                                        .font(.caption.weight(.semibold))
                                        .foregroundColor(OmniPalette.secondary)
                                }
                                .padding(14)
                                .omniCard(radius: 16)
                            }
                        }

                        // 核心链接解析卡
                        VStack(spacing: 12) {
                            HStack(spacing: 10) {
                                Image(systemName: "link")
                                    .font(.body.weight(.medium))
                                    .foregroundColor(OmniPalette.primary)
                                TextField(L("粘贴视频或图文链接…"), text: $input)
                                    .textInputAutocapitalization(.never)
                                    .disableAutocorrection(true)
                                    .keyboardType(.URL)
                                    .submitLabel(.go)
                                    .onSubmit { start(input) }
                                    .accessibilityIdentifier("omni.video.url")

                                if !input.isEmpty {
                                    Button {
                                        OmniHaptics.lightTap()
                                        input = ""
                                    } label: {
                                        Image(systemName: "xmark.circle.fill")
                                            .font(.body)
                                            .foregroundColor(OmniPalette.secondary.opacity(0.75))
                                            .frame(width: 32, height: 32)
                                    }
                                    .accessibilityLabel(L("清空"))
                                }
                            }
                            .padding(.horizontal, 14)
                            .padding(.vertical, 10)
                            .background(OmniPalette.surfaceVariant.opacity(0.75), in: RoundedRectangle(cornerRadius: 14, style: .continuous))

                            HStack(spacing: 10) {
                                OmniAction(title: L("粘贴剪贴板"), icon: "doc.on.clipboard", disabled: analyzing, action: paste)
                                OmniAction(
                                    title: L(analyzing ? "取消解析" : "立即解析"),
                                    icon: analyzing ? "xmark" : "bolt.fill",
                                    prominent: true,
                                    disabled: !analyzing && input.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                                ) {
                                    if analyzing { cancel() } else { start(input) }
                                }
                                .accessibilityIdentifier("omni.action.analyze")
                            }

                            if analyzing {
                                HStack(spacing: 8) {
                                    ProgressView()
                                        .scaleEffect(0.85)
                                    Text(stage)
                                        .font(.caption)
                                        .foregroundColor(OmniPalette.secondary)
                                    Spacer()
                                }
                                .accessibilityIdentifier("omni.analysis.stage")
                                .transition(.opacity)
                            }
                        }
                        .padding(16)
                        .omniCard(radius: 20)

                        // 规则自动入队或操作轻提示
                        if !toast.isEmpty {
                            HStack(spacing: 8) {
                                Image(systemName: "checkmark.circle.fill")
                                    .foregroundColor(OmniPalette.success)
                                Text(toast)
                                    .font(.subheadline)
                                    .foregroundColor(OmniPalette.onSurface)
                                Spacer()
                                Button {
                                    withAnimation(OmniMotion.resolve(OmniMotion.quick, reduceMotion: reduceMotion)) {
                                        toast = ""
                                    }
                                } label: {
                                    Image(systemName: "xmark")
                                        .font(.caption.weight(.bold))
                                        .foregroundColor(OmniPalette.secondary)
                                }
                            }
                            .padding(12)
                            .omniCard(radius: 14)
                            .transition(.opacity.combined(with: .scale(scale: 0.98)))
                        }

                        // 错误卡片
                        if !error.isEmpty {
                            VStack(alignment: .leading, spacing: 10) {
                                HStack(alignment: .top, spacing: 8) {
                                    Image(systemName: "exclamationmark.triangle.fill")
                                        .foregroundColor(OmniPalette.error)
                                    Text(error)
                                        .font(.subheadline)
                                        .foregroundColor(OmniPalette.error)
                                        .textSelection(.enabled)
                                }
                                if error.contains("AUTH_REQUIRED") || error.contains("CHALLENGE_REQUIRED") || error.contains("BROWSER_ASSIST_REQUIRED") {
                                    Button {
                                        validate()
                                    } label: {
                                        Label(L("打开内置浏览器验证"), systemImage: "safari")
                                            .font(.subheadline.weight(.semibold))
                                    }
                                    .buttonStyle(.borderedProminent)
                                }
                            }
                            .padding(14)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .omniCard(radius: 16)
                            .transition(.opacity)
                        }

                        // 已保留的解析结果卡（未清空/更换链接且未过期时可随时重开）
                        if let cachedVideo = validRetainedVideo {
                            retainedVideoCard(cachedVideo)
                                .transition(.opacity.combined(with: .scale(scale: 0.98)))
                        } else if let cachedPost = validRetainedImage {
                            retainedImageCard(cachedPost)
                                .transition(.opacity.combined(with: .scale(scale: 0.98)))
                        }

                        // 规则状态提示（仅存在已启用规则时呈现简洁一行）
                        if let activeRule = rulesStore.rules.first(where: \.enabled) {
                            HStack(spacing: 6) {
                                Image(systemName: "slider.horizontal.3")
                                    .font(.caption)
                                    .foregroundColor(OmniPalette.primary)
                                Text(L("下载规则已启用"))
                                    .font(.caption.weight(.medium))
                                    .foregroundColor(OmniPalette.secondary)
                                Spacer()
                                Text(activeRule.name)
                                    .font(.caption2.weight(.medium))
                                    .foregroundColor(OmniPalette.primary)
                                    .lineLimit(1)
                            }
                            .padding(.horizontal, 4)
                        }

                        // 中转站快捷入口
                        if !preferences.relaySites.isEmpty {
                            VStack(alignment: .leading, spacing: 10) {
                                Text(L("备用中转"))
                                    .font(.subheadline.weight(.semibold))
                                    .foregroundColor(OmniPalette.secondary)
                                    .padding(.horizontal, 4)
                                ForEach(preferences.relaySites) { site in
                                    HStack(spacing: 12) {
                                        Text(String(site.name.prefix(1)).uppercased())
                                            .font(.headline)
                                            .foregroundColor(OmniPalette.onPrimaryContainer)
                                            .frame(width: 40, height: 40)
                                            .background(OmniPalette.primaryContainer, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                                        VStack(alignment: .leading, spacing: 2) {
                                            Text(site.name)
                                                .font(.subheadline.weight(.semibold))
                                            Text(URL(string: site.url)?.host ?? site.url)
                                                .font(.caption)
                                                .foregroundColor(OmniPalette.secondary)
                                                .lineLimit(1)
                                        }
                                        Spacer()
                                        Button {
                                            OmniHaptics.lightTap()
                                            activeRelay = site
                                        } label: {
                                            Label(L("解析"), systemImage: "bolt.fill")
                                                .font(.caption.weight(.semibold))
                                                .padding(.horizontal, 12)
                                                .padding(.vertical, 7)
                                                .foregroundColor(OmniPalette.onPrimaryContainer)
                                                .background(OmniPalette.primaryContainer, in: Capsule())
                                        }
                                        .buttonStyle(OmniFluidPressStyle())
                                    }
                                    .padding(12)
                                    .omniCard(radius: 16)
                                }
                            }
                        }

                        // 进行中任务预览
                        let active = downloadManager.tasks.filter { [.pending, .downloading, .processing].contains($0.status) }
                        if !active.isEmpty {
                            VStack(alignment: .leading, spacing: 10) {
                                HStack {
                                    Text(L("进行中"))
                                        .font(.subheadline.weight(.semibold))
                                        .foregroundColor(OmniPalette.secondary)
                                    Text("\(active.count)")
                                        .font(.caption.monospaced().bold())
                                        .foregroundColor(OmniPalette.onPrimaryContainer)
                                        .padding(.horizontal, 7)
                                        .padding(.vertical, 2)
                                        .background(OmniPalette.primaryContainer, in: Capsule())
                                        .omniNumericTransition()
                                    Spacer()
                                }
                                .padding(.horizontal, 4)
                                ForEach(active.prefix(2)) { task in
                                    TaskCard(task: task)
                                }
                            }
                        }

                        // 引擎能力诚实说明
                        Text(L("iOS 使用原生与网页引擎；部分平台需要在浏览器验证，实际能力以解析结果为准。"))
                            .font(.caption2)
                            .foregroundColor(OmniPalette.secondary.opacity(0.85))
                            .padding(.horizontal, 4)
                            .padding(.top, 2)
                    }
                    .padding(.horizontal, 16)
                    .padding(.vertical, 12)
                }
                .omniScrollDismissKeyboard()
                .background(Color.clear.contentShape(Rectangle()).onTapGesture { omniHideKeyboard() })
            }
            .navigationTitle("OmniDownloader")
            .navigationBarTitleDisplayMode(.large)
            .toolbar {
                ToolbarItem(placement: .navigationBarTrailing) {
                    HStack(spacing: 10) {
                        Text("v\(AppSettings.appVersionString)")
                            .font(.caption2.monospaced().weight(.semibold))
                            .foregroundColor(OmniPalette.onPrimaryContainer)
                            .padding(.horizontal, 7)
                            .padding(.vertical, 3)
                            .background(OmniPalette.primaryContainer, in: Capsule())
                        Button {
                            showCatalog = true
                        } label: {
                            Image(systemName: "list.bullet.rectangle")
                        }
                        .accessibilityLabel(L("yt-dlp 支持的平台（参考名录）"))
                    }
                }
                ToolbarItemGroup(placement: .keyboard) {
                    Spacer()
                    Button(L("完成")) { omniHideKeyboard() }
                        .font(.body.weight(.semibold))
                }
            }
        }
        .onChange(of: input) { newValue in
            pruneExpiredOrChangedRetention(for: newValue)
        }
        .sheet(item: $imagePost) { post in
            ImagesView(initialPost: post, embedded: true)
        }
        .sheet(isPresented: $showCatalog) {
            PlatformCatalogView()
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
                Task { await accept(.video(value)) }
            }
        }) {
            YouTubeBrowserSheet(url: youtubeURL) { pendingYouTube = $0 }
        }
        .sheet(item: $activeRelay) {
            RelayBrowserSheet(site: $0, initialVideoUrl: input)
        }
        .onReceive(NotificationCenter.default.publisher(for: .omniAnalyzeImages)) {
            if let url = $0.object as? String { input = url; start(url) }
        }
        .onReceive(NotificationCenter.default.publisher(for: .omniShowImages)) {
            if let post = $0.object as? ImagePost { imagePost = post }
        }
        .onReceive(NotificationCenter.default.publisher(for: .omniAnalyzeURL)) {
            if let url = $0.object as? String { input = url; start(url) }
        }
        .onChange(of: scenePhase) {
            if $0 == .background { cancel() }
            if $0 == .active { pruneExpiredOrChangedRetention(for: input) }
        }
        .onDisappear { if !browser.visible { cancel() } }
    }

    private func retainedVideoCard(_ value: VideoMetadata) -> some View {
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
            HStack(spacing: 12) {
                OmniRemoteImage(url: value.thumbnailUrl, site: value.siteName)
                    .frame(width: 72, height: 48)
                    .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
                VStack(alignment: .leading, spacing: 3) {
                    Text(value.title)
                        .font(.subheadline.weight(.semibold))
                        .foregroundColor(OmniPalette.onSurface)
                        .lineLimit(2)
                    Text(L(value.siteName) + " · " + L("点击继续选择画质"))
                        .font(.caption)
                        .foregroundColor(OmniPalette.primary)
                        .lineLimit(1)
                }
                Spacer(minLength: 0)
                Image(systemName: "chevron.right")
                    .font(.caption.weight(.semibold))
                    .foregroundColor(OmniPalette.secondary)
            }
            .padding(12)
            .omniCard(radius: 16)
        }
        .buttonStyle(OmniFluidPressStyle())
    }

    private func retainedImageCard(_ post: ImagePost) -> some View {
        Button {
            OmniHaptics.lightTap()
            imagePost = post
        } label: {
            HStack(spacing: 12) {
                OmniRemoteImage(
                    url: post.resources.first?.url ?? "",
                    site: post.platform,
                    previewUrl: post.resources.first?.previewUrl
                )
                .frame(width: 60, height: 60)
                .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
                VStack(alignment: .leading, spacing: 3) {
                    Text(post.title)
                        .font(.subheadline.weight(.semibold))
                        .foregroundColor(OmniPalette.onSurface)
                        .lineLimit(2)
                    Text("\(L(post.platform)) · \(post.resources.count) \(L("张图片"))")
                        .font(.caption)
                        .foregroundColor(OmniPalette.primary)
                }
                Spacer(minLength: 0)
                Image(systemName: "chevron.right")
                    .font(.caption.weight(.semibold))
                    .foregroundColor(OmniPalette.secondary)
            }
            .padding(12)
            .omniCard(radius: 16)
        }
        .buttonStyle(OmniFluidPressStyle())
    }

    private func pruneExpiredOrChangedRetention(for currentInput: String) {
        let trimmed = currentInput.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.isEmpty {
            retainedVideo = nil
            retainedImage = nil
            return
        }
        if let entry = retainedVideo, !entry.isValid(for: currentInput, scope: currentScope) {
            retainedVideo = nil
        }
        if let entry = retainedImage, !entry.isValid(for: currentInput, scope: currentScope) {
            retainedImage = nil
        }
    }

    private func paste() {
        if let text = UIPasteboard.general.string {
            input = text
        }
    }

    private func cancel() {
        generation = UUID()
        analysis?.cancel()
        analysis = nil
        analyzing = false
        stage = ""
        browser.close()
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

        // 若同一链接仍在保留期内且无待重试任务，直接重开结果面板
        if downloadManager.pendingRetry == nil {
            let scope = PlatformSession.shared.generation(OmniPlatform.detect(value))
            if let entry = retainedVideo, entry.isValid(for: value, scope: scope) {
                metadata = entry.value
                matchedRulePlan = DownloadRuleEngine.plan(
                    for: entry.value,
                    rules: rulesStore.rules,
                    rulesEnabled: rulesStore.rulesEnabled,
                    activeRuleId: rulesStore.activeRuleId
                )
                showFormats = true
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

    private func accept(_ result: CapturedTarget) async {
        switch result {
        case .video(let original):
            stage = L("正在核对视频尺寸…")
            let value: VideoMetadata
            do { value = try await NativeMP4Probe.confirm(original) } catch { return }
            guard !Task.isCancelled else { return }

            let scope = PlatformSession.shared.generation(value.siteName)
            withAnimation(OmniMotion.resolve(OmniMotion.smooth, reduceMotion: reduceMotion)) {
                retainedVideo = ParsedResultRetention.makeVideoEntry(value, inputURL: input, scope: scope)
                retainedImage = nil
            }
            metadata = value
            MediaSources.shared.remember(value)

            // 命中下载规则时自动入队或预选参数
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
                    // 每次询问（默认）：识别到多集视频时弹出解析结果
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
                withAnimation(OmniMotion.resolve(OmniMotion.smooth, reduceMotion: reduceMotion)) {
                    toast = OmniLocalization.fmt("已按规则「%s」自动加入下载队列", plan.rule.name)
                }
                return
            }

            if browser.visible {
                pendingFormats = true
                browser.visible = false
            } else {
                showFormats = true
            }

        case .images(let post):
            let scope = PlatformSession.shared.generation(post.platform)
            withAnimation(OmniMotion.resolve(OmniMotion.smooth, reduceMotion: reduceMotion)) {
                retainedImage = ParsedResultRetention.makeImageEntry(post, inputURL: input, scope: scope)
                retainedVideo = nil
            }
            if browser.visible { browser.visible = false }
            let imgCtx = RuleMatchContext(
                url: post.url,
                originalUrl: input,
                platform: post.platform,
                mediaType: "images",
                title: post.title,
                author: post.author,
                durationSec: 0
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
                withAnimation(OmniMotion.resolve(OmniMotion.smooth, reduceMotion: reduceMotion)) {
                    toast = OmniLocalization.fmt("已按规则「%s」自动加入下载队列", imgRule.name)
                }
                return
            }
            imagePost = post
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
                    self.error = error.localizedDescription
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
        analysis = Task {
            defer { analyzing = false; stage = "" }
            do {
                let value = try await browser.capture(input, reuse: true, budget: 120)
                await accept(value)
            } catch is CancellationError {
            } catch {
                browser.notice = error.localizedDescription
                self.error = error.localizedDescription
            }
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
