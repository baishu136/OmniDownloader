import SwiftUI
import Photos
import UniformTypeIdentifiers
import ffmpegkit

/// FlClash 极简无彩色分组设置主页：外观与材质、网络与解析引擎、平台 Cookie 会话及全量既有设置项。
@MainActor
struct SettingsView: View {
    @EnvironmentObject private var manager: DownloadManager
    @ObservedObject private var settings = AppSettings.shared
    @ObservedObject private var sessions = PlatformSession.shared
    @ObservedObject private var rulesStore = DownloadRulesStore.shared
    @ObservedObject private var updates = AppUpdates.shared
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @AppStorage("omni.language") private var language = "system"

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    private var appearanceIndexBinding: Binding<Int> {
        Binding(
            get: {
                switch settings.appearance {
                case "light": return 1
                case "dark": return 2
                default: return 0
                }
            },
            set: { idx in
                let modes = ["system", "light", "dark"]
                if modes.indices.contains(idx) {
                    settings.appearance = modes[idx]
                }
            }
        )
    }

    private var channelIndexBinding: Binding<Int> {
        Binding(
            get: { settings.updateChannel == "nightly" ? 1 : 0 },
            set: { settings.updateChannel = $0 == 1 ? "nightly" : "stable" }
        )
    }

    private var configuredCookieSites: [(site: String, count: Int)] {
        OmniPlatform.cookiePlatforms.compactMap { site in
            let n = sessions.count(site)
            return n > 0 ? (site, n) : nil
        }
    }

    var body: some View {
        OmniNavigationContainer {
            ScrollView(showsIndicators: false) {
                VStack(alignment: .leading, spacing: 18) {
                    HStack {
                        Text(L("偏好设置"))
                            .font(.system(size: 30, weight: .bold))
                            .foregroundColor(OmniPalette.onSurface)
                            .accessibilityAddTraits(.isHeader)
                        Spacer()
                    }
                    .padding(.top, 8)
                    .padding(.bottom, 2)

                    // 1. 外观与材质
                    settingsGroup(title: L("外观与材质")) {
                        VStack(alignment: .leading, spacing: 10) {
                            HStack {
                                rowIcon("circle.lefthalf.filled")
                                Text(L("深色模式"))
                                    .font(.subheadline.weight(.medium))
                                    .foregroundColor(OmniPalette.onSurface)
                                Spacer()
                            }
                            OmniTaskTabs(
                                selection: appearanceIndexBinding,
                                titles: [L("跟随系统"), L("浅色"), L("深色")]
                            )
                        }
                        .padding(.horizontal, 14)
                        .padding(.vertical, 12)

                        hairlineDivider

                        HStack(spacing: 12) {
                            rowIcon("square.on.square.dashed")
                            Text(L("液态玻璃材质"))
                                .font(.subheadline.weight(.medium))
                                .foregroundColor(OmniPalette.onSurface)
                            Spacer()
                            Toggle("", isOn: $settings.liquidGlassEnabled)
                                .labelsHidden()
                                .tint(OmniPalette.primary)
                                .onChange(of: settings.liquidGlassEnabled) { _ in OmniHaptics.lightTap() }
                        }
                        .padding(.horizontal, 14)
                        .padding(.vertical, 10)

                        hairlineDivider

                        NavigationLink {
                            AppearanceSettingsView()
                        } label: {
                            navRowContent(icon: "globe", title: L("外观与语言"))
                        }
                        .buttonStyle(.plain)
                        .accessibilityIdentifier("omni.settings.appearance")
                    }

                    // 2. 网络与解析引擎
                    settingsGroup(title: L("网络与解析引擎")) {
                        HStack(spacing: 12) {
                            rowIcon("network")
                            VStack(alignment: .leading, spacing: 2) {
                                Text(L("HTTP / SOCKS 代理"))
                                    .font(.subheadline.weight(.medium))
                                    .foregroundColor(OmniPalette.onSurface)
                                if !settings.savedProxyAddress.isEmpty {
                                    Text(settings.savedProxyAddress)
                                        .font(.caption2.monospaced())
                                        .foregroundColor(OmniPalette.secondary)
                                        .lineLimit(1)
                                }
                            }
                            Spacer()
                            if !settings.savedProxyAddress.isEmpty {
                                Toggle("", isOn: Binding(
                                    get: { settings.isProxyEnabled },
                                    set: { enabled in
                                        OmniHaptics.lightTap()
                                        _ = settings.setProxyEnabled(enabled)
                                    }
                                ))
                                .labelsHidden()
                                .tint(OmniPalette.primary)
                            }
                        }
                        .padding(.horizontal, 14)
                        .padding(.vertical, 10)

                        hairlineDivider

                        NavigationLink {
                            ProxySettingsView()
                        } label: {
                            navRowContent(
                                icon: "slider.horizontal.2.rectangle.and.arrow.triangle.2.circlepath",
                                title: L("网络代理"),
                                trailing: settings.isProxyEnabled ? L("已开启") : L("直连")
                            )
                        }
                        .buttonStyle(.plain)
                        .accessibilityIdentifier("omni.settings.proxy")

                        hairlineDivider

                        VStack(alignment: .leading, spacing: 10) {
                            HStack {
                                rowIcon("cpu")
                                Text(L("引擎通道"))
                                    .font(.subheadline.weight(.medium))
                                    .foregroundColor(OmniPalette.onSurface)
                                Spacer()
                            }
                            OmniTaskTabs(
                                selection: channelIndexBinding,
                                titles: ["Stable", "Nightly"]
                            )
                        }
                        .padding(.horizontal, 14)
                        .padding(.vertical, 12)

                        hairlineDivider

                        NavigationLink {
                            EngineSettingsView()
                        } label: {
                            navRowContent(icon: "wrench.and.screwdriver", title: L("下载引擎"))
                        }
                        .buttonStyle(.plain)
                        .accessibilityIdentifier("omni.settings.engine")
                    }

                    // 3. 平台 Cookie 会话
                    settingsGroup(title: L("平台 Cookie 会话")) {
                        if !configuredCookieSites.isEmpty {
                            ScrollView(.horizontal, showsIndicators: false) {
                                HStack(spacing: 6) {
                                    ForEach(configuredCookieSites, id: \.site) { item in
                                        HStack(spacing: 5) {
                                            Circle()
                                                .fill(OmniPalette.success)
                                                .frame(width: 5.5, height: 5.5)
                                            Text(L(item.site))
                                                .font(.caption2.weight(.semibold))
                                                .foregroundColor(OmniPalette.onSurface)
                                            Text("\(item.count)")
                                                .font(.caption2.monospacedDigit())
                                                .foregroundColor(OmniPalette.secondary)
                                        }
                                        .padding(.horizontal, 9)
                                        .padding(.vertical, 5)
                                        .background(OmniPalette.surfaceVariant, in: Capsule())
                                    }
                                }
                                .padding(.horizontal, 14)
                                .padding(.vertical, 10)
                            }
                            hairlineDivider
                        }

                        NavigationLink {
                            AccountsSettingsView()
                        } label: {
                            navRowContent(
                                icon: "person.crop.circle",
                                title: L("账号"),
                                trailing: configuredCookieSites.isEmpty
                                    ? L("未导入")
                                    : OmniLocalization.fmt("%d 个平台", configuredCookieSites.count)
                            )
                        }
                        .buttonStyle(.plain)
                        .accessibilityIdentifier("omni.settings.accounts")
                    }

                    // 4. 下载与工具
                    settingsGroup(title: L("下载与工具")) {
                        NavigationLink {
                            DownloadsSettingsView()
                        } label: {
                            navRowContent(icon: "folder", title: L("下载与存储"))
                        }
                        .buttonStyle(.plain)
                        .accessibilityIdentifier("omni.settings.downloads")

                        hairlineDivider

                        NavigationLink {
                            DownloadRulesSettingsView()
                        } label: {
                            navRowContent(icon: "slider.horizontal.3", title: L("下载规则"))
                        }
                        .buttonStyle(.plain)
                        .accessibilityIdentifier("omni.settings.rules")

                        hairlineDivider

                        NavigationLink {
                            PluginsSettingsView()
                        } label: {
                            navRowContent(icon: "puzzlepiece.extension", title: L("核心服务与插件"))
                        }
                        .buttonStyle(.plain)
                        .accessibilityIdentifier("omni.settings.plugins")

                        hairlineDivider

                        NavigationLink {
                            GifToolsView()
                        } label: {
                            navRowContent(icon: "photo.stack", title: L("GIF 工具"))
                        }
                        .buttonStyle(.plain)
                        .accessibilityIdentifier("omni.settings.gif")

                        hairlineDivider

                        NavigationLink {
                            RelaySettingsView()
                        } label: {
                            navRowContent(icon: "server.rack", title: L("中转站"))
                        }
                        .buttonStyle(.plain)
                        .accessibilityIdentifier("omni.settings.relay")
                    }

                    // 5. 系统与关于
                    settingsGroup(title: L("系统")) {
                        NavigationLink {
                            AboutSettingsView()
                        } label: {
                            navRowContent(icon: "info.circle", title: L("关于"), trailing: "v\(AppSettings.appVersionString)")
                        }
                        .buttonStyle(.plain)
                        .accessibilityIdentifier("omni.settings.about")
                    }
                }
                .padding(.horizontal, 16)
                .padding(.top, 4)
                .padding(.bottom, 116)
                .omniResponsiveWidth(720)
            }
            .background(OmniPalette.background.ignoresSafeArea())
            .omniHideNavigationBar()
            .onAppear {
                settings.refreshProxyState()
            }
        }
    }

    private func settingsGroup<Content: View>(title: String, @ViewBuilder content: () -> Content) -> some View {
        VStack(alignment: .leading, spacing: 7) {
            Text(title)
                .font(.caption.weight(.semibold))
                .foregroundColor(OmniPalette.secondary)
                .padding(.horizontal, 4)

            VStack(spacing: 0) {
                content()
            }
            .omniCard(radius: OmniRadius.card)
        }
    }

    private var hairlineDivider: some View {
        Rectangle()
            .fill(OmniPalette.hairline)
            .frame(height: max(0.5, OmniRadius.hairline))
            .padding(.leading, 44)
    }

    private func rowIcon(_ name: String) -> some View {
        Image(systemName: name)
            .font(.system(size: 14, weight: .medium))
            .foregroundColor(OmniPalette.onSurface)
            .frame(width: 24, height: 24)
    }

    private func navRowContent(icon: String, title: String, trailing: String? = nil) -> some View {
        HStack(spacing: 12) {
            rowIcon(icon)
            Text(title)
                .font(.subheadline.weight(.medium))
                .foregroundColor(OmniPalette.onSurface)
            Spacer(minLength: 8)
            if let trailing = trailing, !trailing.isEmpty {
                Text(trailing)
                    .font(.caption.monospacedDigit())
                    .foregroundColor(OmniPalette.secondary)
            }
            Image(systemName: "chevron.right")
                .font(.caption2.weight(.semibold))
                .foregroundColor(OmniPalette.secondary.opacity(0.75))
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 12)
        .contentShape(Rectangle())
    }
}

/// 下载与存储二级页（容器封装、重复策略、分类独立目录、相册保存、并发与缓存）。
@MainActor
private struct DownloadsSettingsView: View {
    @EnvironmentObject private var manager: DownloadManager
    @ObservedObject private var settings = AppSettings.shared
    @ObservedObject private var preferences = CookieStore.shared
    @AppStorage("omni.language") private var language = "system"
    @State private var choosingCategory: AppSettings.DirectoryCategory?
    @State private var cacheSize = ""
    @State private var message = ""
    @State private var clearingHistory = false

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }
    private var hasActive: Bool {
        manager.tasks.contains { [.pending, .downloading, .processing].contains($0.status) }
    }

    var body: some View {
        List {
            // 默认封装与重复处理策略
            Section(header: Text(L("下载行为"))) {
                Picker(L("默认视频封装"), selection: $settings.defaultVideoContainer) {
                    ForEach(VideoContainer.allCases) { item in
                        Text(item.label).tag(item)
                    }
                }
                .onChange(of: settings.defaultVideoContainer) { _ in OmniHaptics.selection() }

                Picker(L("重复文件处理"), selection: $settings.duplicatePolicy) {
                    ForEach(DuplicateFilePolicy.allCases) { policy in
                        Text(policy.label).tag(policy)
                    }
                }
                .onChange(of: settings.duplicatePolicy) { _ in OmniHaptics.selection() }

                Picker(L("最大同时下载任务数"), selection: $settings.maxConcurrentDownloads) {
                    ForEach([1, 2, 3, 5], id: \.self) { Text("\($0)").tag($0) }
                }

                Toggle(L("自动保存到相册"), isOn: $preferences.autoSaveToAlbum)
            }

            // 分类独立保存目录
            Section(header: Text(L("保存目录"))) {
                directoryRow(
                    title: L("默认目录"),
                    name: settings.defaultFolderName.isEmpty ? L("文件 → OmniDownloader → Downloads") : settings.defaultFolderName,
                    category: .main,
                    canReset: !settings.defaultFolderName.isEmpty
                )

                Toggle(L("视频 / 图片 / 音频跟随默认目录"), isOn: $settings.followDefaultDirectory)
                    .onChange(of: settings.followDefaultDirectory) { _ in OmniHaptics.lightTap() }

                if !settings.followDefaultDirectory {
                    directoryRow(
                        title: L("视频目录"),
                        name: settings.videoFolderName.isEmpty ? L("未单独指定（使用默认）") : settings.videoFolderName,
                        category: .video,
                        canReset: !settings.videoFolderName.isEmpty
                    )
                    directoryRow(
                        title: L("图片与 GIF 目录"),
                        name: settings.imageFolderName.isEmpty ? L("未单独指定（使用默认）") : settings.imageFolderName,
                        category: .image,
                        canReset: !settings.imageFolderName.isEmpty
                    )
                    directoryRow(
                        title: L("音频目录"),
                        name: settings.audioFolderName.isEmpty ? L("未单独指定（使用默认）") : settings.audioFolderName,
                        category: .audio,
                        canReset: !settings.audioFolderName.isEmpty
                    )
                }
            }

            // 缓存与数据清理
            Section(header: Text(L("存储与清理"))) {
                HStack {
                    Text(L("临时缓存"))
                    Spacer()
                    Text(cacheSize.isEmpty ? "…" : cacheSize)
                        .foregroundColor(OmniPalette.secondary)
                }
                Button(L("清理缓存")) { clearCache() }
                    .disabled(hasActive)
                Button(L("清空下载记录"), role: .destructive) { clearingHistory = true }
                    .disabled(hasActive)
            }

            if !message.isEmpty {
                Section {
                    Text(message)
                        .font(.caption)
                        .foregroundColor(OmniPalette.secondary)
                }
            }
        }
        .listStyle(.insetGrouped)
        .omniHideScrollBackground()
        .background(OmniPalette.background.ignoresSafeArea())
        .navigationTitle(L("下载与存储"))
        .navigationBarTitleDisplayMode(.inline)
        .omniHideTabBarOnPush()
        .onAppear(perform: loadStorage)
        .fileImporter(
            isPresented: Binding(get: { choosingCategory != nil }, set: { if !$0 { choosingCategory = nil } }),
            allowedContentTypes: [.folder]
        ) { result in
            guard let category = choosingCategory else { return }
            choosingCategory = nil
            do {
                let url = try result.get()
                try settings.saveFolderBookmark(url, for: category)
                OmniHaptics.success()
                message = L("保存目录已更新")
            } catch {
                OmniHaptics.warning()
                message = error.localizedDescription
            }
        }
        .confirmationDialog(L("清空记录会保留已下载的文件"), isPresented: $clearingHistory, titleVisibility: .visible) {
            Button(L("清空已完成记录"), role: .destructive) { manager.clearCompletedTasks() }
            Button(L("清空所有记录"), role: .destructive) { manager.clearHistory() }
            Button(L("取消"), role: .cancel) {}
        }
    }

    private func directoryRow(title: String, name: String, category: AppSettings.DirectoryCategory, canReset: Bool) -> some View {
        HStack {
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.subheadline)
                Text(name)
                    .font(.caption)
                    .foregroundColor(OmniPalette.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            Spacer()
            if canReset {
                Button(L("恢复默认")) {
                    settings.clearFolderBookmark(for: category)
                }
                .font(.caption)
                .foregroundColor(OmniPalette.secondary)
                .buttonStyle(.borderless)
            }
            Button(L("选择")) {
                choosingCategory = category
            }
            .font(.caption.weight(.semibold))
            .buttonStyle(.borderless)
        }
    }

    private func loadStorage() {
        settings.refreshFolderNames()
        let directory = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask)[0].appendingPathComponent("omni-transfers")
        Task.detached {
            let files = FileManager.default.enumerator(at: directory, includingPropertiesForKeys: [.fileSizeKey])
            var size: Int64 = 0
            while let file = files?.nextObject() as? URL {
                size += Int64((try? file.resourceValues(forKeys: [.fileSizeKey]).fileSize) ?? 0)
            }
            let label = ByteCountFormatter.string(fromByteCount: size, countStyle: .file)
            await MainActor.run { cacheSize = label }
        }
    }

    private func clearCache() {
        guard !hasActive else { return }
        let directory = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask)[0].appendingPathComponent("omni-transfers")
        try? FileManager.default.removeItem(at: directory)
        loadStorage()
        OmniHaptics.success()
        message = L("缓存已清理")
    }
}

/// 网络代理二级页。
@MainActor
private struct ProxySettingsView: View {
    @AppStorage("omni.language") private var language = "system"
    @State private var proxy = UserDefaults.standard.string(forKey: "omni.proxy") ?? ""
    @State private var message = ""
    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        List {
            Section(
                header: Text(L("代理服务器地址")),
                footer: Text(L("留空时直连或跟随系统代理"))
            ) {
                TextField(L("http://127.0.0.1:7890 或 socks5://127.0.0.1:7891"), text: $proxy)
                    .textInputAutocapitalization(.never)
                    .disableAutocorrection(true)
                    .keyboardType(.URL)
                Button(L("设置代理")) {
                    let trimmed = proxy.trimmingCharacters(in: .whitespacesAndNewlines)
                    let old = UserDefaults.standard.string(forKey: "omni.proxy") ?? ""
                    UserDefaults.standard.set(trimmed, forKey: "omni.proxy")
                    if !trimmed.isEmpty {
                        UserDefaults.standard.set(trimmed, forKey: AppSettings.Keys.savedProxy)
                    }
                    do {
                        _ = try OmniNetwork.configuration()
                        AppSettings.shared.refreshProxyState()
                        OmniHaptics.success()
                        message = L("代理设置已保存，请重新解析原链接")
                    } catch {
                        UserDefaults.standard.set(old, forKey: "omni.proxy")
                        AppSettings.shared.refreshProxyState()
                        OmniHaptics.warning()
                        message = error.localizedDescription
                    }
                }
                .font(.body.weight(.semibold))
                if !proxy.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                    Button(L("清空代理"), role: .destructive) {
                        proxy = ""
                        UserDefaults.standard.set("", forKey: "omni.proxy")
                        UserDefaults.standard.set("", forKey: AppSettings.Keys.savedProxy)
                        AppSettings.shared.refreshProxyState()
                        OmniHaptics.lightTap()
                        message = L("已清空代理设置")
                    }
                }
            }
            if !message.isEmpty {
                Section {
                    Text(message).font(.caption).foregroundColor(OmniPalette.secondary)
                }
            }
        }
        .listStyle(.insetGrouped)
        .omniHideScrollBackground()
        .background(OmniPalette.background.ignoresSafeArea())
        .navigationTitle(L("网络代理"))
        .navigationBarTitleDisplayMode(.inline)
        .omniHideTabBarOnPush()
    }
}

/// 备用中转站二级页。
@MainActor
private struct RelaySettingsView: View {
    @ObservedObject private var preferences = CookieStore.shared
    @AppStorage("omni.language") private var language = "system"
    @State private var addingRelay = false
    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        List {
            if !preferences.relaySites.isEmpty {
                Section {
                    ForEach(preferences.relaySites) { site in
                        VStack(alignment: .leading, spacing: 2) {
                            Text(site.name).font(.body.weight(.medium))
                            Text(site.url).font(.caption).foregroundColor(OmniPalette.secondary).lineLimit(1)
                        }
                        .swipeActions(edge: .trailing) {
                            Button(role: .destructive) {
                                preferences.removeRelaySite(id: site.id)
                            } label: {
                                Label(L("删除"), systemImage: "trash")
                            }
                        }
                    }
                }
            }
            Section {
                Button {
                    addingRelay = true
                } label: {
                    HStack {
                        Spacer()
                        Image(systemName: "plus")
                            .font(.title3.weight(.medium))
                            .foregroundColor(OmniPalette.primary)
                        Spacer()
                    }
                    .padding(.vertical, 6)
                }
                .accessibilityLabel(L("添加中转网站"))
            }
        }
        .listStyle(.insetGrouped)
        .omniHideScrollBackground()
        .background(OmniPalette.background.ignoresSafeArea())
        .navigationTitle(L("中转站"))
        .navigationBarTitleDisplayMode(.inline)
        .omniHideTabBarOnPush()
        .sheet(isPresented: $addingRelay) { AddRelaySiteSheet() }
    }
}

/// 账号与 Cookie 管理二级页（内嵌内置平台登录与自定义 Cookie 多档案管理）。
@MainActor
private struct AccountsSettingsView: View {
    @ObservedObject private var sessions = PlatformSession.shared
    @StateObject private var browser = PlatformBrowser()
    @AppStorage("omni.language") private var language = "system"
    @State private var selectedSite = "YouTube"
    @State private var count = 0
    @State private var importing = false
    @State private var clearingAccount = false
    @State private var message = ""
    @State private var loginTask: Task<Void, Never>?

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        List {
            Section(header: Text(L("内置平台会话"))) {
                Picker(L("平台"), selection: $selectedSite) {
                    ForEach(OmniPlatform.cookiePlatforms, id: \.self) { site in
                        Text(L(site)).tag(site)
                    }
                }
                Toggle(L("禁用 Cookie"), isOn: Binding(
                    get: { !sessions.enabled(selectedSite) },
                    set: { sessions.setEnabled(selectedSite, !$0) }
                ))
                HStack {
                    Text(L("当前状态"))
                    Spacer()
                    Text(count > 0 ? "\(L("已保存")) \(count) \(L("项 Cookie"))" : L("尚未导入会话"))
                        .font(.subheadline)
                        .foregroundColor(OmniPalette.secondary)
                }
                Button {
                    guard let home = OmniPlatform.homes[selectedSite] else { return }
                    browser.visible = true
                    loginTask = Task {
                        do {
                            try await browser.prepare(home, login: true)
                            browser.present()
                        } catch {
                            browser.notice = error.localizedDescription
                        }
                    }
                } label: {
                    Label(L("网页登录"), systemImage: "safari")
                }
                .disabled(!sessions.enabled(selectedSite))

                Button {
                    importing = true
                } label: {
                    Label(L("导入 Cookies 文件"), systemImage: "doc.badge.plus")
                }

                if count > 0 {
                    Button(L("清除会话"), role: .destructive) { clearingAccount = true }
                }

                if !message.isEmpty {
                    Text(message).font(.caption).foregroundColor(OmniPalette.secondary)
                }
            }

            // 对标 Android 1.0：多档案自定义 Cookie 管理器
            CustomCookieSection()
        }
        .listStyle(.insetGrouped)
        .omniHideScrollBackground()
        .background(OmniPalette.background.ignoresSafeArea())
        .navigationTitle(L("账号"))
        .navigationBarTitleDisplayMode(.inline)
        .omniHideTabBarOnPush()
        .onAppear(perform: reloadSession)
        .onChange(of: selectedSite) { _ in reloadSession() }
        .onChange(of: sessions.revision) { _ in reloadSession() }
        .fileImporter(isPresented: $importing, allowedContentTypes: [.plainText, .text, .data]) { result in
            do {
                try sessions.importFile(result.get(), site: selectedSite)
                reloadSession()
                OmniHaptics.success()
                message = L("会话已保存，请重新解析原链接")
            } catch {
                OmniHaptics.warning()
                message = error.localizedDescription
            }
        }
        .sheet(isPresented: $browser.visible, onDismiss: {
            loginTask?.cancel()
            browser.close()
            reloadSession()
        }) {
            PlatformBrowserSheet(browser: browser, login: true, onDone: { browser.visible = false })
        }
        .confirmationDialog(L("清除所选平台的登录状态？"), isPresented: $clearingAccount, titleVisibility: .visible) {
            Button(L("清除会话"), role: .destructive) {
                sessions.clear(selectedSite)
                reloadSession()
            }
            Button(L("取消"), role: .cancel) {}
        }
    }

    private func reloadSession() { count = sessions.count(selectedSite) }
}

/// 下载引擎与版本更新二级页（修正 FFprobe 文案为实际的 libavformat）。
@MainActor
private struct EngineSettingsView: View {
    @ObservedObject private var settings = AppSettings.shared
    @ObservedObject private var updates = AppUpdates.shared
    @AppStorage("omni.language") private var language = "system"
    @State private var engineInfo = ""
    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        List {
            Section(
                header: Text(L("媒体核心")),
                footer: Text(L("媒体组件随应用版本更新；不会下载并执行外部程序。"))
            ) {
                Text("FFmpeg · libavformat · WebKit · URLSession")
                    .font(.subheadline.weight(.semibold))
                Text(engineInfo.isEmpty ? L("正在检查组件…") : engineInfo)
                    .font(.caption.monospaced())
                    .foregroundColor(OmniPalette.secondary)
                    .textSelection(.enabled)
                Button(L("重新检查")) { inspectEngine() }
            }

            Section(header: Text(L("应用更新"))) {
                Toggle(L("自动检查应用更新"), isOn: $settings.autoCheckUpdates)
                Button {
                    Task { await updates.check(force: true) }
                } label: {
                    HStack {
                        Text(L(updates.checking ? "正在检查…" : "检查应用更新"))
                        if updates.checking {
                            Spacer()
                            ProgressView().scaleEffect(0.8)
                        }
                    }
                }
                .disabled(updates.checking)
                if !updates.message.isEmpty {
                    Text(updates.message).font(.caption).foregroundColor(OmniPalette.secondary)
                }
                if let url = updates.releaseURL {
                    Link(L("查看 iOS 更新"), destination: url)
                }
            }
        }
        .listStyle(.insetGrouped)
        .omniHideScrollBackground()
        .background(OmniPalette.background.ignoresSafeArea())
        .navigationTitle(L("下载引擎"))
        .navigationBarTitleDisplayMode(.inline)
        .omniHideTabBarOnPush()
        .onAppear(perform: inspectEngine)
    }

    private func inspectEngine() {
        Task.detached {
            let result = FFmpegKit.executeWithArguments(["-version"])
            let line = result.getOutput().components(separatedBy: .newlines).first ?? "FFmpeg"
            await MainActor.run { engineInfo = line }
        }
    }
}

/// 关于页面（动态版本读取、22 平台顺序展示与开源组件链接）。
@MainActor
private struct AboutSettingsView: View {
    @AppStorage("omni.language") private var language = "system"
    @State private var showUserAgreement = false
    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        List {
            Section {
                HStack {
                    Text("OmniDownloader")
                        .font(.title3.bold())
                    Spacer()
                    Text("v\(AppSettings.appVersionString)")
                        .font(.subheadline.monospaced().weight(.semibold))
                        .foregroundColor(OmniPalette.onPrimaryContainer)
                        .padding(.horizontal, 10)
                        .padding(.vertical, 4)
                        .background(OmniPalette.primaryContainer, in: Capsule())
                }
            }

            Section(header: Text(L("开源与许可"))) {
                Link("GitHub", destination: URL(string: "https://github.com/baishu136/OmniDownloader")!)
                Link(L("第三方组件与许可证"), destination: URL(string: "https://github.com/jaywcjlove/ffmpeg-kit/tree/0bd85df8f9693061f6f979414662baaf876a3e20")!)
            }

            Section {
                HStack {
                    Spacer()
                    Button(L("查看用户协议")) {
                        showUserAgreement = true
                    }
                    .font(.footnote)
                    .foregroundColor(OmniPalette.primary)
                    Spacer()
                }
                .listRowBackground(Color.clear)
            }
        }
        .listStyle(.insetGrouped)
        .omniHideScrollBackground()
        .background(OmniPalette.background.ignoresSafeArea())
        .navigationTitle(L("关于"))
        .navigationBarTitleDisplayMode(.inline)
        .omniHideTabBarOnPush()
        .sheet(isPresented: $showUserAgreement) {
            UserAgreementView(
                document: UserAgreementService.current,
                requireConsent: false,
                isUpdate: false
            )
        }
    }
}

struct AddRelaySiteSheet: View {
    @Environment(\.presentationMode) private var presentationMode
    @State private var siteUrl: String = ""
    @State private var siteName: String = ""
    @State private var isFetchingTitle: Bool = false
    @State private var isNameManuallyEdited: Bool = false
    @State private var lastFetchedTitle: String = ""
    @State private var fetchWorkItem: DispatchWorkItem?

    var body: some View {
        OmniNavigationContainer {
            Form {
                Section(
                    header: Text(OmniLocalization.text("输入网址后将自动检索网站名称，也可手动修改：")),
                    footer: Text(OmniLocalization.text("添加后可在首页便捷调用备用中转服务提取直链。"))
                ) {
                    VStack(alignment: .leading, spacing: 6) {
                        HStack {
                            Text(OmniLocalization.text("网站完整网址"))
                                .font(.system(size: 13, weight: .bold))
                            Spacer()
                            if isFetchingTitle {
                                HStack(spacing: 4) {
                                    ProgressView().scaleEffect(0.7)
                                    Text(OmniLocalization.text("正在检索名称..."))
                                        .font(.system(size: 11))
                                        .foregroundColor(OmniPalette.primary)
                                }
                            }
                        }

                        HStack {
                            Image(systemName: "link").foregroundColor(.secondary)
                            TextField("https://...", text: $siteUrl)
                                .autocapitalization(.none)
                                .disableAutocorrection(true)
                                .keyboardType(.URL)
                                .onChange(of: siteUrl) { newValue in handleUrlChanged(newValue) }

                            if !siteUrl.isEmpty {
                                Button(action: triggerManualFetch) {
                                    Image(systemName: "arrow.clockwise")
                                        .foregroundColor(OmniPalette.primary)
                                        .font(.system(size: 13))
                                }
                                .buttonStyle(.borderless)

                                Button(action: clearUrl) {
                                    Image(systemName: "xmark.circle.fill")
                                        .foregroundColor(.secondary)
                                        .font(.system(size: 14))
                                }
                                .buttonStyle(.borderless)
                            }
                        }
                    }
                    .padding(.vertical, 4)

                    VStack(alignment: .leading, spacing: 6) {
                        Text(OmniLocalization.text("网站名称"))
                            .font(.system(size: 13, weight: .bold))
                        HStack {
                            Image(systemName: "globe").foregroundColor(.secondary)
                            TextField(OmniLocalization.text("例如：备用解析工具"), text: $siteName)
                                .onChange(of: siteName) { newValue in
                                    if !newValue.isEmpty && newValue != lastFetchedTitle {
                                        isNameManuallyEdited = true
                                    }
                                }
                        }
                    }
                    .padding(.vertical, 4)
                }
            }
            .navigationTitle(OmniLocalization.text("添加备用中转网站"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(OmniLocalization.text("取消")) { presentationMode.wrappedValue.dismiss() }
                }
                ToolbarItem(placement: .confirmationAction) {
                    Button(OmniLocalization.text("确认添加")) { submitAdd() }
                        .disabled(siteUrl.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || siteName.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                }
            }
        }
        .omniMediumLargeSheet()
    }

    private func handleUrlChanged(_ text: String) {
        fetchWorkItem?.cancel()
        let clean = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard clean.count >= 5 && clean.contains(".") else { return }
        let workItem = DispatchWorkItem {
            Task { await executeFetchTitle(url: clean) }
        }
        self.fetchWorkItem = workItem
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.7, execute: workItem)
    }

    private func triggerManualFetch() {
        let clean = siteUrl.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !clean.isEmpty else { return }
        Task { await executeFetchTitle(url: clean) }
    }

    private func clearUrl() {
        siteUrl = ""
        if !isNameManuallyEdited { siteName = "" }
        fetchWorkItem?.cancel()
        isFetchingTitle = false
    }

    @MainActor
    private func executeFetchTitle(url: String) async {
        isFetchingTitle = true
        let title = await UrlSniffer.fetchWebTitle(from: url)
        isFetchingTitle = false
        if let title = title, !title.isEmpty {
            if !isNameManuallyEdited || siteName.isEmpty || siteName == lastFetchedTitle {
                self.siteName = title
                self.lastFetchedTitle = title
                self.isNameManuallyEdited = false
            }
        }
    }

    private func submitAdd() {
        let name = siteName.trimmingCharacters(in: .whitespacesAndNewlines)
        let url = siteUrl.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !name.isEmpty && !url.isEmpty else { return }
        CookieStore.shared.addRelaySite(name: name, url: url)
        OmniHaptics.success()
        presentationMode.wrappedValue.dismiss()
    }
}
