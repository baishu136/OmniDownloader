import Foundation
import Combine
import SwiftUI

/// 视频默认封装容器（对齐 Android 1.0）。
public enum VideoContainer: String, Codable, CaseIterable, Identifiable {
    case mp4 = "mp4"
    case mkv = "mkv"
    case webm = "webm"
    case auto = "auto"

    public var id: String { rawValue }

    public var label: String {
        switch self {
        case .mp4: return "MP4"
        case .mkv: return "MKV"
        case .webm: return "WebM"
        case .auto: return OmniLocalization.text("自动")
        }
    }

    public static func normalize(_ raw: String?) -> VideoContainer {
        switch (raw ?? "").trimmingCharacters(in: .whitespacesAndNewlines).lowercased() {
        case "mkv": return .mkv
        case "webm": return .webm
        case "auto": return .auto
        default: return .mp4
        }
    }
}

/// 快速下载识别到合集、多集视频或多张图片链接时的处理策略。
public enum QuickDownloadMultiPolicy: String, Codable, CaseIterable, Identifiable {
    case ask = "ask"
    case single = "single"
    case all = "all"

    public var id: String { rawValue }

    public var label: String {
        switch self {
        case .ask: return OmniLocalization.text("每次询问")
        case .single: return OmniLocalization.text("仅链接定向集或首集")
        case .all: return OmniLocalization.text("一律下载全部视频")
        }
    }

    public static func normalize(_ raw: String?) -> QuickDownloadMultiPolicy {
        switch (raw ?? "").trimmingCharacters(in: .whitespacesAndNewlines).lowercased() {
        case "single": return .single
        case "all": return .all
        default: return .ask
        }
    }
}

/// 全局应用设置集中仓库（外观、强调色、AMOLED、容器封装、重复策略、分类目录、GIF 参数、更新与并发）。
@MainActor
final class AppSettings: ObservableObject {
    static let shared = AppSettings()

    private let defaults = UserDefaults.standard

    // 外观与主题
    @Published var appearance: String {
        didSet {
            let clean = ["light", "dark", "system"].contains(appearance) ? appearance : "system"
            if clean != appearance { appearance = clean; return }
            defaults.set(clean, forKey: Keys.appearance)
            OmniPalette.applyAccent(accentColor, amoled: amoledEnabled)
        }
    }
    @Published var accentColor: String {
        didSet {
            let clean = AccentPalette.normalize(accentColor)
            if clean != accentColor { accentColor = clean; return }
            defaults.set(clean, forKey: Keys.accentColor)
            OmniPalette.applyAccent(clean, amoled: amoledEnabled)
        }
    }
    @Published var amoledEnabled: Bool {
        didSet {
            defaults.set(amoledEnabled, forKey: Keys.amoledEnabled)
            OmniPalette.applyAccent(accentColor, amoled: amoledEnabled)
        }
    }
    @Published var liquidGlassEnabled: Bool {
        didSet { defaults.set(liquidGlassEnabled, forKey: Keys.liquidGlassEnabled) }
    }
    @Published var updateChannel: String {
        didSet {
            let clean = updateChannel == "nightly" ? "nightly" : "stable"
            if clean != updateChannel { updateChannel = clean; return }
            defaults.set(clean, forKey: Keys.updateChannel)
        }
    }
    @Published private(set) var activeProxyAddress: String = ""

    // 封装与重复文件策略
    @Published var defaultVideoContainer: VideoContainer {
        didSet { defaults.set(defaultVideoContainer.rawValue, forKey: Keys.defaultVideoContainer) }
    }
    @Published var duplicatePolicy: DuplicateFilePolicy {
        didSet { defaults.set(duplicatePolicy.rawValue, forKey: Keys.duplicatePolicy) }
    }

    // 分类独立保存目录（Security-Scoped Bookmark）
    @Published var followDefaultDirectory: Bool {
        didSet { defaults.set(followDefaultDirectory, forKey: Keys.followDefaultDir) }
    }
    @Published private(set) var defaultFolderName: String = ""
    @Published private(set) var videoFolderName: String = ""
    @Published private(set) var imageFolderName: String = ""
    @Published private(set) var audioFolderName: String = ""

    // 本地视频转 GIF 参数（对齐 Android 1.0 档位与默认值）
    @Published var gifFps: Int {
        didSet {
            let clamped = min(30, max(5, gifFps))
            if clamped != gifFps { gifFps = clamped; return }
            defaults.set(clamped, forKey: Keys.gifFps)
        }
    }
    @Published var gifMaxWidth: Int {
        didSet {
            let clamped = min(1080, max(240, gifMaxWidth))
            if clamped != gifMaxWidth { gifMaxWidth = clamped; return }
            defaults.set(clamped, forKey: Keys.gifMaxWidth)
        }
    }
    @Published var gifMaxDurationSec: Int {
        didSet {
            let clamped = gifMaxDurationSec <= 0 ? 0 : min(120, max(1, gifMaxDurationSec))
            if clamped != gifMaxDurationSec { gifMaxDurationSec = clamped; return }
            defaults.set(clamped, forKey: Keys.gifMaxDuration)
        }
    }

    // 自动检查更新与并发
    @Published var autoCheckUpdates: Bool {
        didSet { defaults.set(autoCheckUpdates, forKey: Keys.autoCheckUpdates) }
    }
    @Published var maxConcurrentDownloads: Int {
        didSet {
            let clamped = min(5, max(1, maxConcurrentDownloads))
            if clamped != maxConcurrentDownloads { maxConcurrentDownloads = clamped; return }
            defaults.set(clamped, forKey: Keys.maxConcurrent)
        }
    }
    @Published var quickDownloadMultiPolicy: QuickDownloadMultiPolicy {
        didSet { defaults.set(quickDownloadMultiPolicy.rawValue, forKey: Keys.quickDownloadMultiPolicy) }
    }

    // 用户协议同意记录（独立于应用版本号）
    @Published private(set) var acceptedUserAgreementVersion: String
    @Published private(set) var acceptedUserAgreementHash: String

    func acceptUserAgreement(version: String, sha256: String) {
        let cleanVersion = version.trimmingCharacters(in: .whitespacesAndNewlines)
        let cleanHash = sha256.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        acceptedUserAgreementVersion = cleanVersion
        acceptedUserAgreementHash = cleanHash
        defaults.set(cleanVersion, forKey: Keys.acceptedUserAgreementVersion)
        defaults.set(cleanHash, forKey: Keys.acceptedUserAgreementHash)
    }

    static let gifFpsOptions = [10, 15, 20, 24, 30]
    static let gifWidthOptions = [320, 480, 640, 720, 1080]
    static let gifDurationOptions = [0, 10, 15, 30, 60]

    enum Keys {
        static let appearance = "com.omni.downloader.appearance"
        static let accentColor = "omni.accentColor"
        static let amoledEnabled = "omni.amoledEnabled"
        static let liquidGlassEnabled = "omni.liquidGlass"
        static let updateChannel = "omni.update.channel"
        static let proxy = "omni.proxy"
        static let savedProxy = "omni.proxy.saved"
        static let defaultVideoContainer = "omni.defaultVideoContainer"
        static let duplicatePolicy = "omni.duplicatePolicy"
        static let followDefaultDir = "omni.followDefaultDir"
        static let defaultFolderBookmark = "omni.folderBookmark"
        static let videoFolderBookmark = "omni.folderBookmark.video"
        static let imageFolderBookmark = "omni.folderBookmark.image"
        static let audioFolderBookmark = "omni.folderBookmark.audio"
        static let gifFps = "omni.gif.fps"
        static let gifMaxWidth = "omni.gif.maxWidth"
        static let gifMaxDuration = "omni.gif.maxDurationSec"
        static let autoCheckUpdates = "omni.update.automatic"
        static let maxConcurrent = "omni.concurrent"
        static let quickDownloadMultiPolicy = "omni.rules.quickMultiPolicy"
        static let acceptedUserAgreementVersion = "omni.userAgreement.version"
        static let acceptedUserAgreementHash = "omni.userAgreement.sha256"
    }

    enum DirectoryCategory {
        case main, video, image, audio

        var bookmarkKey: String {
            switch self {
            case .main: return Keys.defaultFolderBookmark
            case .video: return Keys.videoFolderBookmark
            case .image: return Keys.imageFolderBookmark
            case .audio: return Keys.audioFolderBookmark
            }
        }
    }

    private init() {
        let savedAppearance = defaults.string(forKey: Keys.appearance) ?? "system"
        self.appearance = ["light", "dark", "system"].contains(savedAppearance) ? savedAppearance : "system"
        let savedAccent = AccentPalette.normalize(defaults.string(forKey: Keys.accentColor))
        self.accentColor = savedAccent
        let savedAmoled = defaults.bool(forKey: Keys.amoledEnabled)
        self.amoledEnabled = savedAmoled
        self.liquidGlassEnabled = defaults.object(forKey: Keys.liquidGlassEnabled) as? Bool ?? true
        let savedChannel = defaults.string(forKey: Keys.updateChannel) ?? "stable"
        self.updateChannel = savedChannel == "nightly" ? "nightly" : "stable"
        self.activeProxyAddress = (defaults.string(forKey: Keys.proxy) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        self.defaultVideoContainer = VideoContainer.normalize(defaults.string(forKey: Keys.defaultVideoContainer))
        self.duplicatePolicy = DuplicateFilePolicy.fromKey(defaults.string(forKey: Keys.duplicatePolicy))
        self.followDefaultDirectory = defaults.object(forKey: Keys.followDefaultDir) as? Bool ?? true
        self.gifFps = min(30, max(5, defaults.object(forKey: Keys.gifFps) as? Int ?? 15))
        self.gifMaxWidth = min(1080, max(240, defaults.object(forKey: Keys.gifMaxWidth) as? Int ?? 480))
        let rawDuration = defaults.object(forKey: Keys.gifMaxDuration) as? Int ?? 0
        self.gifMaxDurationSec = rawDuration <= 0 ? 0 : min(120, max(1, rawDuration))
        self.autoCheckUpdates = defaults.object(forKey: Keys.autoCheckUpdates) as? Bool ?? true
        self.maxConcurrentDownloads = min(5, max(1, defaults.object(forKey: Keys.maxConcurrent) as? Int ?? 3))
        self.quickDownloadMultiPolicy = QuickDownloadMultiPolicy.normalize(defaults.string(forKey: Keys.quickDownloadMultiPolicy))
        self.acceptedUserAgreementVersion = defaults.string(forKey: Keys.acceptedUserAgreementVersion) ?? ""
        self.acceptedUserAgreementHash = defaults.string(forKey: Keys.acceptedUserAgreementHash) ?? ""
        OmniPalette.applyAccent(savedAccent, amoled: savedAmoled)
        refreshFolderNames()
    }

    func refreshFolderNames() {
        defaultFolderName = Self.bookmarkDisplayName(key: Keys.defaultFolderBookmark)
        videoFolderName = Self.bookmarkDisplayName(key: Keys.videoFolderBookmark)
        imageFolderName = Self.bookmarkDisplayName(key: Keys.imageFolderBookmark)
        audioFolderName = Self.bookmarkDisplayName(key: Keys.audioFolderBookmark)
    }

    func saveFolderBookmark(_ url: URL, for category: DirectoryCategory) throws {
        let access = url.startAccessingSecurityScopedResource()
        defer { if access { url.stopAccessingSecurityScopedResource() } }
        let bookmark = try url.bookmarkData(options: .minimalBookmark, includingResourceValuesForKeys: nil, relativeTo: nil)
        defaults.set(bookmark, forKey: category.bookmarkKey)
        refreshFolderNames()
    }

    func clearFolderBookmark(for category: DirectoryCategory) {
        defaults.removeObject(forKey: category.bookmarkKey)
        refreshFolderNames()
    }

    static func bookmarkDisplayName(key: String) -> String {
        guard let data = UserDefaults.standard.data(forKey: key) else { return "" }
        var stale = false
        guard let url = try? URL(resolvingBookmarkData: data, options: [], relativeTo: nil, bookmarkDataIsStale: &stale) else {
            return ""
        }
        return stale ? "" : url.lastPathComponent
    }

    /// 非主线程也能安全读取的目录解析（用于导出管线）。
    nonisolated static func resolveExportBookmark(for downloadType: DownloadType) -> (key: String, data: Data?) {
        let defaults = UserDefaults.standard
        let follow = defaults.object(forKey: "omni.followDefaultDir") as? Bool ?? true
        if !follow {
            let categoryKey: String
            switch downloadType {
            case .videoWithAudio, .videoOnly:
                categoryKey = "omni.folderBookmark.video"
            case .audioOnly:
                categoryKey = "omni.folderBookmark.audio"
            case .image, .imageZip, .cover, .gif:
                categoryKey = "omni.folderBookmark.image"
            case .auto:
                categoryKey = "omni.folderBookmark.video"
            }
            if let specific = defaults.data(forKey: categoryKey) {
                return (categoryKey, specific)
            }
        }
        return ("omni.folderBookmark", defaults.data(forKey: "omni.folderBookmark"))
    }

    nonisolated static func currentDefaultContainer() -> VideoContainer {
        VideoContainer.normalize(UserDefaults.standard.string(forKey: "omni.defaultVideoContainer"))
    }

    nonisolated static func currentDuplicatePolicy() -> DuplicateFilePolicy {
        DuplicateFilePolicy.fromKey(UserDefaults.standard.string(forKey: "omni.duplicatePolicy"))
    }

    nonisolated static func currentGifParams() -> (fps: Int, maxWidth: Int, maxDurationSec: Int) {
        let defaults = UserDefaults.standard
        let fps = min(30, max(5, defaults.object(forKey: "omni.gif.fps") as? Int ?? 15))
        let width = min(1080, max(240, defaults.object(forKey: "omni.gif.maxWidth") as? Int ?? 480))
        let rawDur = defaults.object(forKey: "omni.gif.maxDurationSec") as? Int ?? 0
        let dur = rawDur <= 0 ? 0 : min(120, max(1, rawDur))
        return (fps, width, dur)
    }

    var isProxyEnabled: Bool {
        !activeProxyAddress.isEmpty
    }

    var savedProxyAddress: String {
        let live = activeProxyAddress
        if !live.isEmpty { return live }
        return (defaults.string(forKey: Keys.savedProxy) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
    }

    func refreshProxyState() {
        activeProxyAddress = (defaults.string(forKey: Keys.proxy) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        OmniNetwork.invalidatePooledSession()
    }

    /// 切换代理开关：关闭时保留历史地址以便一键恢复，开启时自动校验恢复。
    @discardableResult
    func setProxyEnabled(_ enabled: Bool) -> Bool {
        if !enabled {
            if !activeProxyAddress.isEmpty {
                defaults.set(activeProxyAddress, forKey: Keys.savedProxy)
            }
            defaults.set("", forKey: Keys.proxy)
            activeProxyAddress = ""
            OmniNetwork.invalidatePooledSession()
            return true
        }
        let candidate = savedProxyAddress
        guard !candidate.isEmpty else { return false }
        let old = defaults.string(forKey: Keys.proxy) ?? ""
        defaults.set(candidate, forKey: Keys.proxy)
        do {
            _ = try OmniNetwork.configuration()
            activeProxyAddress = candidate
            OmniNetwork.invalidatePooledSession()
            return true
        } catch {
            defaults.set(old, forKey: Keys.proxy)
            refreshProxyState()
            return false
        }
    }

    /// 用于触发 SwiftUI 动态主题刷新而不重建导航树。
    var themeRevision: String { "\(appearance)|\(accentColor)|\(amoledEnabled)|\(liquidGlassEnabled)" }

    /// 当前强调色对应的动态 Tint（跟随系统时返回默认蓝）。
    var accentTintColor: Color {
        OmniPalette.primary
    }

    var preferredColorScheme: ColorScheme? {
        switch appearance {
        case "light": return .light
        case "dark": return .dark
        default: return nil
        }
    }

    /// 返回当前应用版本（动态读取 Info.plist，不硬编码）。
    nonisolated static var appVersionString: String {
        Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "1.0"
    }
}
