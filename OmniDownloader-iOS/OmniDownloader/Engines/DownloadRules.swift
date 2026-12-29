import Foundation
import Combine

/// 兼容 Android 1.0 / PC `.omnirule.json` 的下载规则 Schema。
struct RuleMatchConfig: Codable, Equatable {
    var platforms: [String] = []
    var domains: [String] = []
    var urlPatterns: [String] = []
    var urlMatchMode: String = "contains"
    var mediaTypes: [String] = []
    var titleKeywords: [String] = []
    var titleExcludeKeywords: [String] = []
    var titleRegex: String = ""
    var authorKeywords: [String] = []
    var authorExcludeKeywords: [String] = []
    var minDurationSec: Int = 0
    var maxDurationSec: Int = 0

    enum CodingKeys: String, CodingKey {
        case platforms, domains, urlPatterns, urlMatchMode, mediaTypes
        case titleKeywords, titleExcludeKeywords, titleRegex
        case authorKeywords, authorExcludeKeywords, minDurationSec, maxDurationSec
    }

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        platforms = (try? c.decode([String].self, forKey: .platforms)) ?? []
        domains = (try? c.decode([String].self, forKey: .domains)) ?? []
        urlPatterns = (try? c.decode([String].self, forKey: .urlPatterns)) ?? []
        urlMatchMode = (try? c.decode(String.self, forKey: .urlMatchMode)) ?? "contains"
        mediaTypes = (try? c.decode([String].self, forKey: .mediaTypes)) ?? []
        titleKeywords = (try? c.decode([String].self, forKey: .titleKeywords)) ?? []
        titleExcludeKeywords = (try? c.decode([String].self, forKey: .titleExcludeKeywords)) ?? []
        titleRegex = (try? c.decode(String.self, forKey: .titleRegex)) ?? ""
        authorKeywords = (try? c.decode([String].self, forKey: .authorKeywords)) ?? []
        authorExcludeKeywords = (try? c.decode([String].self, forKey: .authorExcludeKeywords)) ?? []
        minDurationSec = (try? c.decode(Int.self, forKey: .minDurationSec)) ?? 0
        maxDurationSec = (try? c.decode(Int.self, forKey: .maxDurationSec)) ?? 0
    }
}

struct RuleDownloadConfig: Codable, Equatable {
    var mode: String = "VIDEO_WITH_AUDIO"
    var saveCover: Bool = false
    var imageArchiveMode: String = "zip"

    enum CodingKeys: String, CodingKey { case mode, saveCover, imageArchiveMode }

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        mode = (try? c.decode(String.self, forKey: .mode)) ?? "VIDEO_WITH_AUDIO"
        saveCover = (try? c.decode(Bool.self, forKey: .saveCover)) ?? false
        imageArchiveMode = (try? c.decode(String.self, forKey: .imageArchiveMode)) ?? "zip"
    }
}

struct RuleQualityConfig: Codable, Equatable {
    var strategy: String = "best"
    var resolution: Int = 0
    var codec: String = "auto"
    var minFps: Int = 0
    var dynamicRange: String = "auto"
    var container: String = "mp4"
    var audioFormat: String = "mp3"
    var fallback: String = "best_available"

    enum CodingKeys: String, CodingKey {
        case strategy, resolution, codec, minFps, dynamicRange, container, audioFormat, fallback
    }

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        strategy = (try? c.decode(String.self, forKey: .strategy)) ?? "best"
        resolution = (try? c.decode(Int.self, forKey: .resolution)) ?? 0
        codec = (try? c.decode(String.self, forKey: .codec)) ?? "auto"
        minFps = (try? c.decode(Int.self, forKey: .minFps)) ?? 0
        dynamicRange = (try? c.decode(String.self, forKey: .dynamicRange)) ?? "auto"
        container = (try? c.decode(String.self, forKey: .container)) ?? "mp4"
        audioFormat = (try? c.decode(String.self, forKey: .audioFormat)) ?? "mp3"
        fallback = (try? c.decode(String.self, forKey: .fallback)) ?? "best_available"
    }
}

struct RuleFileConfig: Codable, Equatable {
    var duplicatePolicy: String = ""

    enum CodingKeys: String, CodingKey { case duplicatePolicy }

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        duplicatePolicy = (try? c.decode(String.self, forKey: .duplicatePolicy)) ?? ""
    }
}

struct RuleExecutionConfig: Codable, Equatable {
    var action: String = "confirm"

    enum CodingKeys: String, CodingKey { case action }

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        action = (try? c.decode(String.self, forKey: .action)) ?? "confirm"
    }
}

struct DownloadRule: Codable, Identifiable, Equatable {
    var id: String = ""
    var name: String = ""
    var description: String = ""
    var category: String = "quick_parse"
    var enabled: Bool = true
    var priority: Int = 100
    var match: RuleMatchConfig = RuleMatchConfig()
    var download: RuleDownloadConfig = RuleDownloadConfig()
    var quality: RuleQualityConfig = RuleQualityConfig()
    var files: RuleFileConfig = RuleFileConfig()
    var execution: RuleExecutionConfig = RuleExecutionConfig()
    var updatedAt: Int64 = 0

    enum CodingKeys: String, CodingKey {
        case id, name, description, category, enabled, priority, match, download, quality, files, execution, updatedAt
    }

    init(id: String = "", name: String = "", category: String = "quick_parse") {
        self.id = id
        self.name = name
        self.category = category
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = (try? c.decode(String.self, forKey: .id)) ?? ""
        name = (try? c.decode(String.self, forKey: .name)) ?? ""
        description = (try? c.decode(String.self, forKey: .description)) ?? ""
        category = (try? c.decode(String.self, forKey: .category)) ?? "quick_parse"
        enabled = (try? c.decode(Bool.self, forKey: .enabled)) ?? true
        priority = (try? c.decode(Int.self, forKey: .priority)) ?? 100
        match = (try? c.decode(RuleMatchConfig.self, forKey: .match)) ?? RuleMatchConfig()
        download = (try? c.decode(RuleDownloadConfig.self, forKey: .download)) ?? RuleDownloadConfig()
        quality = (try? c.decode(RuleQualityConfig.self, forKey: .quality)) ?? RuleQualityConfig()
        files = (try? c.decode(RuleFileConfig.self, forKey: .files)) ?? RuleFileConfig()
        execution = (try? c.decode(RuleExecutionConfig.self, forKey: .execution)) ?? RuleExecutionConfig()
        updatedAt = (try? c.decode(Int64.self, forKey: .updatedAt)) ?? 0
    }
}

struct RuleMatchContext {
    let url: String
    let platform: String
    let title: String
    let author: String
    let durationSec: Int
    let mediaType: String
}

struct RuleExecutionPlan: Equatable {
    let rule: DownloadRule
    let downloadType: DownloadType
    let selectedFormat: FormatOption?
    let audioFormat: AudioFormat
    let container: VideoContainer
    let saveCover: Bool
    let duplicatePolicy: DuplicateFilePolicy?
    let autoDownload: Bool
}

enum DownloadRuleEngine {
    static let activeAuto = "auto"
    static let maxJSONBytes = 512 * 1024
    static let maxImportCount = 50
    static let maxTotalRules = 100

    static func normalizeCodec(_ raw: String) -> String {
        switch raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() {
        case "avc1", "avc", "h264", "h.264": return "avc1"
        case "hev1", "hvc1", "hevc", "h265", "h.265": return "hev1"
        case "av01", "av1": return "av01"
        case "vp9", "vp09": return "vp9"
        default: return "auto"
        }
    }

    static func displayCodecLabel(_ raw: String) -> String {
        switch normalizeCodec(raw) {
        case "hev1": return "HEVC"
        case "avc1": return "AVC"
        case "av01": return "AV1"
        case "vp9": return "VP9"
        default: return ""
        }
    }

    private static func codecAliases(_ normalized: String) -> [String] {
        switch normalized {
        case "avc1": return ["avc1", "h264", "avc"]
        case "hev1": return ["hev1", "hvc1", "hevc", "h265"]
        case "av01": return ["av01", "av1"]
        case "vp9": return ["vp9", "vp09"]
        default: return []
        }
    }

    static func parseImportedJSON(_ rawText: String, existingIds: Set<String> = []) throws -> [DownloadRule] {
        let rawBytes = rawText.data(using: .utf8) ?? Data()
        guard rawBytes.count <= maxJSONBytes else {
            throw OmniPlatform.error("INVALID_RULE", "规则 JSON 超过 512 KB 上限")
        }
        var clean = rawText.trimmingCharacters(in: .whitespacesAndNewlines)
        if clean.hasPrefix("\u{FEFF}") {
            clean.removeFirst()
            clean = clean.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        guard !clean.isEmpty, let data = clean.data(using: .utf8) else {
            throw OmniPlatform.error("INVALID_RULE", "规则 JSON 为空")
        }
        let decoder = JSONDecoder()
        let decoded: [DownloadRule]
        if let rootObj = try? JSONSerialization.jsonObject(with: data) {
            if rootObj is [[String: Any]] {
                decoded = try decoder.decode([DownloadRule].self, from: data)
            } else if let dict = rootObj as? [String: Any], let rulesArr = dict["rules"] {
                let inner = try JSONSerialization.data(withJSONObject: rulesArr)
                decoded = try decoder.decode([DownloadRule].self, from: inner)
            } else if rootObj is [String: Any] {
                decoded = [try decoder.decode(DownloadRule.self, from: data)]
            } else {
                throw OmniPlatform.error("INVALID_RULE", "仅支持规则对象、规则数组或包含 rules 的 JSON")
            }
        } else {
            throw OmniPlatform.error("INVALID_RULE", "JSON 格式无法解析")
        }
        guard !decoded.isEmpty else {
            throw OmniPlatform.error("INVALID_RULE", "未找到有效规则")
        }
        guard decoded.count <= maxImportCount else {
            throw OmniPlatform.error("INVALID_RULE", "单次最多导入 \(maxImportCount) 条规则")
        }

        var usedIds = existingIds
        var result: [DownloadRule] = []
        let nowMs = Int64(Date().timeIntervalSince1970 * 1000)
        for (index, item) in decoded.enumerated() {
            var rule = try sanitize(item, index: index + 1, usedIds: &usedIds)
            rule.updatedAt = nowMs
            result.append(rule)
        }
        return result
    }

    private static func sanitize(_ source: DownloadRule, index: Int, usedIds: inout Set<String>) throws -> DownloadRule {
        var r = source
        let rawId = r.id.filter { $0.isLetter || $0.isNumber || $0 == "_" || $0 == "-" }
        var finalId = String(rawId.prefix(48))
        if finalId.isEmpty || finalId == activeAuto || usedIds.contains(finalId) {
            finalId = "rule-\(UUID().uuidString.replacingOccurrences(of: "-", with: "").prefix(8).lowercased())"
        }
        usedIds.insert(finalId)
        r.id = finalId

        let trimmedName = r.name.trimmingCharacters(in: .whitespacesAndNewlines)
        r.name = trimmedName.isEmpty ? "导入规则 #\(index)" : String(trimmedName.prefix(60))
        r.description = String(r.description.trimmingCharacters(in: .whitespacesAndNewlines).prefix(200))
        r.priority = min(9999, max(-9999, r.priority))

        // match 校验与规范化
        r.match.domains = r.match.domains
            .map { $0.trimmingCharacters(in: CharacterSet(charactersIn: ". ").union(.whitespaces)).lowercased() }
            .filter { !$0.isEmpty }
        r.match.mediaTypes = r.match.mediaTypes
            .map { $0.trimmingCharacters(in: .whitespaces).lowercased() }
            .filter { !$0.isEmpty }
        let mode = r.match.urlMatchMode.trimmingCharacters(in: .whitespaces).lowercased()
        r.match.urlMatchMode = ["contains", "wildcard", "regex"].contains(mode) ? mode : "contains"
        if r.match.urlMatchMode == "regex" {
            for pattern in r.match.urlPatterns where !pattern.isEmpty {
                _ = try NSRegularExpression(pattern: pattern)
            }
        }
        if !r.match.titleRegex.isEmpty {
            _ = try NSRegularExpression(pattern: r.match.titleRegex)
        }
        r.match.minDurationSec = max(0, r.match.minDurationSec)
        r.match.maxDurationSec = max(0, r.match.maxDurationSec)

        // download
        let dlMode = r.download.mode.trimmingCharacters(in: .whitespaces).uppercased()
        r.download.mode = ["VIDEO_WITH_AUDIO", "VIDEO_ONLY", "AUDIO_ONLY", "GIF"].contains(dlMode) ? dlMode : "VIDEO_WITH_AUDIO"

        // quality
        let strat = r.quality.strategy.trimmingCharacters(in: .whitespaces).lowercased()
        r.quality.strategy = ["best", "max_height", "target_tier"].contains(strat) ? strat : "best"
        r.quality.resolution = min(8640, max(0, r.quality.resolution))
        r.quality.codec = normalizeCodec(r.quality.codec)
        r.quality.minFps = min(240, max(0, r.quality.minFps))
        let dr = r.quality.dynamicRange.trimmingCharacters(in: .whitespaces).uppercased()
        r.quality.dynamicRange = (dr == "HDR" || dr == "SDR") ? dr : "auto"
        r.quality.container = VideoContainer.normalize(r.quality.container).rawValue
        let audio = r.quality.audioFormat.trimmingCharacters(in: .whitespaces).lowercased()
        r.quality.audioFormat = AudioFormat(rawValue: audio)?.rawValue ?? "mp3"
        let fb = r.quality.fallback.trimmingCharacters(in: .whitespaces).lowercased()
        r.quality.fallback = fb == "exact_or_fail" ? "exact_or_fail" : "best_available"

        // files
        let dup = r.files.duplicatePolicy.trimmingCharacters(in: .whitespaces).lowercased()
        r.files.duplicatePolicy = ["rename", "skip", "overwrite"].contains(dup) ? dup : ""

        // execution
        let act = r.execution.action.trimmingCharacters(in: .whitespaces).lowercased()
        r.execution.action = act == "auto_download" ? "auto_download" : "confirm"
        return r
    }

    static func match(rules: [DownloadRule], rulesEnabled: Bool, activeRuleId: String, context: RuleMatchContext) -> DownloadRule? {
        guard rulesEnabled, !rules.isEmpty else { return nil }
        let enabledRules = rules.filter(\.enabled)
        if !activeRuleId.isEmpty && activeRuleId != activeAuto {
            guard let target = enabledRules.first(where: { $0.id == activeRuleId }) else { return nil }
            return matchesContext(target, context: context) ? target : nil
        }
        return enabledRules.sorted { $0.priority > $1.priority }.first { matchesContext($0, context: context) }
    }

    static func matchesContext(_ rule: DownloadRule, context: RuleMatchContext) -> Bool {
        let m = rule.match
        let host = URL(string: context.url)?.host?.lowercased() ?? ""
        let lowerPlatform = context.platform.trimmingCharacters(in: .whitespaces).lowercased()

        if !m.platforms.isEmpty {
            let hit = m.platforms.contains { item in
                let p = item.trimmingCharacters(in: .whitespaces).lowercased()
                guard !p.isEmpty else { return false }
                if p == lowerPlatform { return true }
                if p.count >= 2 && lowerPlatform.count >= 2 {
                    return lowerPlatform.contains(p) || p.contains(lowerPlatform)
                }
                return false
            }
            if !hit { return false }
        }
        if !m.domains.isEmpty {
            guard m.domains.contains(where: { OmniPlatform.owns(host, $0) }) else { return false }
        }
        if !m.urlPatterns.isEmpty {
            let matched = m.urlPatterns.contains { pattern in
                guard !pattern.isEmpty else { return false }
                switch m.urlMatchMode {
                case "wildcard":
                    let escaped = NSRegularExpression.escapedPattern(for: pattern)
                        .replacingOccurrences(of: "\\*", with: ".*")
                        .replacingOccurrences(of: "\\?", with: ".")
                    return (try? NSRegularExpression(pattern: escaped, options: [.caseInsensitive]))?
                        .firstMatch(in: context.url, range: NSRange(context.url.startIndex..., in: context.url)) != nil
                case "regex":
                    return (try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive]))?
                        .firstMatch(in: context.url, range: NSRange(context.url.startIndex..., in: context.url)) != nil
                default:
                    return context.url.localizedCaseInsensitiveContains(pattern)
                }
            }
            if !matched { return false }
        }
        if !m.mediaTypes.isEmpty {
            guard m.mediaTypes.contains(context.mediaType.lowercased()) else { return false }
        }
        if !m.titleKeywords.isEmpty {
            guard m.titleKeywords.contains(where: { !$0.isEmpty && context.title.localizedCaseInsensitiveContains($0) }) else { return false }
        }
        if m.titleExcludeKeywords.contains(where: { !$0.isEmpty && context.title.localizedCaseInsensitiveContains($0) }) {
            return false
        }
        if !m.titleRegex.isEmpty {
            guard (try? NSRegularExpression(pattern: m.titleRegex, options: [.caseInsensitive]))?
                .firstMatch(in: context.title, range: NSRange(context.title.startIndex..., in: context.title)) != nil else { return false }
        }
        if !m.authorKeywords.isEmpty {
            guard m.authorKeywords.contains(where: { !$0.isEmpty && context.author.localizedCaseInsensitiveContains($0) }) else { return false }
        }
        if m.authorExcludeKeywords.contains(where: { !$0.isEmpty && context.author.localizedCaseInsensitiveContains($0) }) {
            return false
        }
        if m.minDurationSec > 0 && context.durationSec > 0 && context.durationSec < m.minDurationSec {
            return false
        }
        if m.maxDurationSec > 0 && context.durationSec > 0 && context.durationSec > m.maxDurationSec {
            return false
        }
        return true
    }

    static func plan(for metadata: VideoMetadata, rules: [DownloadRule], rulesEnabled: Bool, activeRuleId: String) -> RuleExecutionPlan? {
        let durationSec = Int((metadata.expectedDurationMs ?? 0) / 1000)
        let ctx = RuleMatchContext(
            url: metadata.url,
            platform: metadata.siteName,
            title: metadata.title,
            author: metadata.author,
            durationSec: durationSec,
            mediaType: metadata.isGif ? "gif" : "video"
        )
        guard let rule = match(rules: rules, rulesEnabled: rulesEnabled, activeRuleId: activeRuleId, context: ctx) else {
            return nil
        }
        let type = DownloadType(rawValue: rule.download.mode) ?? .videoWithAudio
        let audioFmt = AudioFormat(rawValue: rule.quality.audioFormat) ?? .mp3
        let container = VideoContainer.normalize(rule.quality.container)
        let dup = rule.files.duplicatePolicy.isEmpty ? nil : DuplicateFilePolicy.fromKey(rule.files.duplicatePolicy)
        let chosen = type == .audioOnly ? nil : selectFormat(metadata.availableVideoFormats, quality: rule.quality)
        return RuleExecutionPlan(
            rule: rule,
            downloadType: type,
            selectedFormat: chosen,
            audioFormat: audioFmt,
            container: container,
            saveCover: rule.download.saveCover,
            duplicatePolicy: dup,
            autoDownload: rule.execution.action == "auto_download"
        )
    }

    /// 4 级放松选流（exact_or_fail 时不放松）。
    static func selectFormat(_ formats: [FormatOption], quality: RuleQualityConfig) -> FormatOption? {
        guard !formats.isEmpty else { return nil }
        let sorted = MediaQuality.sorted(formats)
        let exact = quality.fallback == "exact_or_fail"
        let wantRes = quality.resolution
        let wantCodec = normalizeCodec(quality.codec)
        let wantFps = quality.minFps
        let wantDr = quality.dynamicRange

        func filter(res: Bool, codec: Bool, fps: Bool, dr: Bool) -> [FormatOption] {
            sorted.filter { fmt in
                if res && wantRes > 0 {
                    let shortEdge = min(fmt.width, fmt.height)
                    if shortEdge == 0 || shortEdge > wantRes { return false }
                }
                if codec && wantCodec != "auto" {
                    let aliases = codecAliases(wantCodec)
                    let vc = (fmt.vcodec ?? "").lowercased()
                    if !aliases.contains(where: { vc.hasPrefix($0) }) { return false }
                }
                if fps && wantFps > 0 && fmt.fps < wantFps { return false }
                if dr && wantDr != "auto" {
                    let isHdr = !(fmt.dynamicRange ?? "").isEmpty && (fmt.dynamicRange ?? "").uppercased() != "SDR"
                    if wantDr == "HDR" && !isHdr { return false }
                    if wantDr == "SDR" && isHdr { return false }
                }
                return true
            }
        }

        let strict = filter(res: true, codec: true, fps: true, dr: true)
        if let first = strict.first { return first }
        if exact { return nil }
        if let first = filter(res: true, codec: true, fps: true, dr: false).first { return first }
        if let first = filter(res: true, codec: false, fps: true, dr: false).first { return first }
        if let first = filter(res: true, codec: false, fps: false, dr: false).first { return first }
        return sorted.first
    }

    static func summaryTags(_ rule: DownloadRule) -> [String] {
        var tags: [String] = []
        if !rule.match.platforms.isEmpty { tags.append(contentsOf: rule.match.platforms.prefix(2)) }
        let modeText: String
        switch rule.download.mode {
        case "VIDEO_ONLY": modeText = OmniLocalization.text("纯画面")
        case "AUDIO_ONLY": modeText = OmniLocalization.text("音频")
        case "GIF": modeText = "GIF"
        default: modeText = OmniLocalization.text("视频")
        }
        tags.append(modeText)
        if rule.download.mode == "AUDIO_ONLY" {
            tags.append(rule.quality.audioFormat.uppercased())
        } else {
            if rule.quality.resolution > 0 { tags.append("≤\(rule.quality.resolution)p") }
            let codec = displayCodecLabel(rule.quality.codec)
            if !codec.isEmpty { tags.append(codec) }
            if rule.quality.container != "auto" { tags.append(rule.quality.container.uppercased()) }
        }
        if rule.execution.action == "auto_download" { tags.append(OmniLocalization.text("自动下载")) }
        return tags
    }
}

@MainActor
final class DownloadRulesStore: ObservableObject {
    static let shared = DownloadRulesStore()

    /// 总开关已从界面移除，始终保持开启，由各条规则自己的同类互斥开关控制生效。
    @Published var rulesEnabled: Bool = true {
        didSet {
            if !rulesEnabled { rulesEnabled = true }
            defaults.set(true, forKey: Keys.enabled)
        }
    }
    @Published private(set) var rules: [DownloadRule] = []
    @Published var activeRuleId: String {
        didSet { defaults.set(activeRuleId, forKey: Keys.activeId) }
    }

    private let defaults = UserDefaults.standard

    private enum Keys {
        static let enabled = "omni.rules.enabled"
        static let activeId = "omni.rules.activeId"
        static let json = "omni.rules.json"
    }

    static func normalizedCategory(_ raw: String) -> String {
        switch raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() {
        case "collection", "合集", "合集下载规则": return "collection"
        case "batch", "批量", "批量下载规则": return "batch"
        default: return "quick_parse"
        }
    }

    static func enforceSingleEnabledPerCategory(_ input: [DownloadRule], preferredId: String? = nil) -> [DownloadRule] {
        var keep: [String: String] = [:]
        if let preferredId, let pref = input.first(where: { $0.id == preferredId && $0.enabled }) {
            keep[normalizedCategory(pref.category)] = pref.id
        }
        for rule in input.filter(\.enabled).sorted(by: { $0.priority > $1.priority }) {
            let cat = normalizedCategory(rule.category)
            if keep[cat] == nil { keep[cat] = rule.id }
        }
        return input.map { rule in
            guard rule.enabled else { return rule }
            let cat = normalizedCategory(rule.category)
            if keep[cat] == rule.id { return rule }
            var copy = rule
            copy.enabled = false
            return copy
        }
    }

    private init() {
        self.rulesEnabled = true
        let decodedRules: [DownloadRule]
        if let raw = defaults.string(forKey: Keys.json), !raw.isEmpty, let data = raw.data(using: .utf8),
           let decoded = try? JSONDecoder().decode([DownloadRule].self, from: data) {
            decodedRules = decoded
        } else {
            decodedRules = []
        }
        let normalized = Self.enforceSingleEnabledPerCategory(decodedRules)
        self.rules = normalized
        self.activeRuleId = DownloadRuleEngine.activeAuto
    }

    @discardableResult
    func importJSONText(_ raw: String) throws -> Int {
        let parsed = try DownloadRuleEngine.parseImportedJSON(raw, existingIds: Set(rules.map(\.id)))
        guard rules.count + parsed.count <= DownloadRuleEngine.maxTotalRules else {
            throw OmniPlatform.error("INVALID_RULE", "规则总数不能超过 \(DownloadRuleEngine.maxTotalRules) 条")
        }
        let preferred = parsed.first(where: \.enabled)?.id
        rules = Self.enforceSingleEnabledPerCategory(rules + parsed, preferredId: preferred)
        // 无单选生效下拉后统一保持 activeAuto，让不同分类下各自启用的规则都能参与优先级匹配。
        activeRuleId = DownloadRuleEngine.activeAuto
        defaults.set(true, forKey: Keys.enabled)
        persist()
        return parsed.count
    }

    @discardableResult
    func importJSONFile(_ url: URL) throws -> Int {
        let access = url.startAccessingSecurityScopedResource()
        defer { if access { url.stopAccessingSecurityScopedResource() } }
        let size = (try? url.resourceValues(forKeys: [.fileSizeKey]).fileSize) ?? 0
        guard size <= DownloadRuleEngine.maxJSONBytes else {
            throw OmniPlatform.error("INVALID_RULE", "JSON 文件超过 512 KB 安全上限")
        }
        let data = try Data(contentsOf: url)
        guard data.count <= DownloadRuleEngine.maxJSONBytes,
              let text = String(data: data, encoding: .utf8) else {
            throw OmniPlatform.error("INVALID_RULE", "无法读取 UTF-8 JSON 文件")
        }
        return try importJSONText(text)
    }

    func toggleRuleEnabled(_ id: String, enabled: Bool) {
        guard let idx = rules.firstIndex(where: { $0.id == id }) else { return }
        let cat = Self.normalizedCategory(rules[idx].category)
        if enabled {
            for i in rules.indices where Self.normalizedCategory(rules[i].category) == cat {
                rules[i].enabled = (i == idx)
            }
        } else {
            rules[idx].enabled = false
        }
        activeRuleId = DownloadRuleEngine.activeAuto
        defaults.set(true, forKey: Keys.enabled)
        persist()
    }

    func deleteRule(_ id: String) {
        rules.removeAll { $0.id == id }
        activeRuleId = DownloadRuleEngine.activeAuto
        persist()
    }

    private func persist() {
        if let data = try? JSONEncoder().encode(rules), let text = String(data: data, encoding: .utf8) {
            defaults.set(text, forKey: Keys.json)
        }
    }
}
