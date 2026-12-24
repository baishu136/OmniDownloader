import Foundation

/// 动态 JSON 标量包装，兼容任意 plugin.config 键值并在三端无损透传。
public enum OmniJsonValue: Codable, Equatable {
    case string(String)
    case number(Double)
    case bool(Bool)
    case array([OmniJsonValue])
    case object([String: OmniJsonValue])
    case null

    public init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        if container.decodeNil() { self = .null }
        else if let b = try? container.decode(Bool.self) { self = .bool(b) }
        else if let n = try? container.decode(Double.self) { self = .number(n) }
        else if let s = try? container.decode(String.self) { self = .string(s) }
        else if let arr = try? container.decode([OmniJsonValue].self) { self = .array(arr) }
        else if let obj = try? container.decode([String: OmniJsonValue].self) { self = .object(obj) }
        else { self = .null }
    }

    public func encode(to encoder: Encoder) throws {
        var container = encoder.singleValueContainer()
        switch self {
        case .string(let s): try container.encode(s)
        case .number(let n): try container.encode(n)
        case .bool(let b): try container.encode(b)
        case .array(let a): try container.encode(a)
        case .object(let o): try container.encode(o)
        case .null: try container.encodeNil()
        }
    }

    public var anyValue: Any {
        switch self {
        case .string(let s): return s
        case .number(let n): return n
        case .bool(let b): return b
        case .array(let a): return a.map(\.anyValue)
        case .object(let o): return o.mapValues(\.anyValue)
        case .null: return NSNull()
        }
    }

    public var stringValue: String? {
        if case .string(let s) = self { return s }
        return nil
    }
}

/// 声明式提取器配置（与 Windows / Android OmniPlugin v1 完全一致）。
public struct OmniDeclarativeSpec: Codable, Equatable {
    public var mode: String
    public var method: String?
    public var requestUrl: String?
    public var headers: [String: String]?
    public var titleRegex: String?
    public var authorRegex: String?
    public var thumbnailRegex: String?
    public var mediaUrlRegex: String?
    public var imageUrlRegex: String?
    public var titlePath: String?
    public var authorPath: String?
    public var thumbnailPath: String?
    public var mediaUrlPath: String?
    public var imagesPath: String?
    public var defaultExt: String?

    public init(
        mode: String = "direct_url",
        method: String? = "GET",
        requestUrl: String? = nil,
        headers: [String: String]? = nil,
        titleRegex: String? = nil,
        authorRegex: String? = nil,
        thumbnailRegex: String? = nil,
        mediaUrlRegex: String? = nil,
        imageUrlRegex: String? = nil,
        titlePath: String? = nil,
        authorPath: String? = nil,
        thumbnailPath: String? = nil,
        mediaUrlPath: String? = nil,
        imagesPath: String? = nil,
        defaultExt: String? = "mp4"
    ) {
        self.mode = mode
        self.method = method
        self.requestUrl = requestUrl
        self.headers = headers
        self.titleRegex = titleRegex
        self.authorRegex = authorRegex
        self.thumbnailRegex = thumbnailRegex
        self.mediaUrlRegex = mediaUrlRegex
        self.imageUrlRegex = imageUrlRegex
        self.titlePath = titlePath
        self.authorPath = authorPath
        self.thumbnailPath = thumbnailPath
        self.mediaUrlPath = mediaUrlPath
        self.imagesPath = imagesPath
        self.defaultExt = defaultExt
    }
}

/// OmniPlugin v1 跨三端统一插件清单模型。
public struct OmniPluginManifest: Codable, Equatable, Identifiable {
    public static let schemaV1 = "omni-plugin/v1"
    public static let validKinds: Set<String> = ["declarative", "js", "webview_capture", "ytdlp", "python"]
    public static let validTargets: Set<String> = ["windows", "android", "ios"]
    public static let validCapabilities: Set<String> = [
        "beforeAnalyze", "extractVideo", "extractImages", "extractProfile",
        "transformFormats", "beforeDownload", "webviewCapture"
    ]
    public static let maxScriptBytes = 512 * 1024

    public var schema: String
    public var id: String
    public var name: String
    public var version: String
    public var author: String?
    public var description: String?
    public var kind: String
    public var enabled: Bool
    public var priority: Int
    public var platforms: [String]
    public var targets: [String]?
    public var capabilities: [String]?
    public var urlPatterns: [String]?
    public var config: [String: OmniJsonValue]?
    public var entry: String?
    public var script: String?
    public var declarative: OmniDeclarativeSpec?

    public static func defaultTargets(for kind: String) -> [String] {
        switch kind {
        case "declarative", "js", "webview_capture":
            return ["windows", "android", "ios"]
        default:
            return ["windows", "android"]
        }
    }

    public static func defaultCapabilities(for kind: String) -> [String] {
        switch kind {
        case "webview_capture": return ["webviewCapture"]
        case "ytdlp": return ["extractVideo", "extractImages"]
        default: return ["extractVideo"]
        }
    }

    public func normalized() throws -> OmniPluginManifest {
        guard schema == Self.schemaV1 else {
            throw OmniPlatform.error("INVALID_INPUT", "不支持的插件 schema: \(schema)")
        }
        let cleanId = id.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard cleanId.range(of: #"^[a-z0-9][a-z0-9._-]{1,63}$"#, options: .regularExpression) != nil else {
            throw OmniPlatform.error("INVALID_INPUT", "插件 id 须为 2-64 位小写字母、数字、点、横线或下划线")
        }
        let cleanName = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleanName.isEmpty, cleanName.count <= 120 else {
            throw OmniPlatform.error("INVALID_INPUT", "插件名称不能为空且不超过 120 字")
        }
        let cleanKind = kind.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard Self.validKinds.contains(cleanKind) else {
            throw OmniPlatform.error("INVALID_INPUT", "不支持的插件类型: \(cleanKind)")
        }
        if let entryVal = entry?.trimmingCharacters(in: .whitespacesAndNewlines), !entryVal.isEmpty {
            let norm = entryVal.replacingOccurrences(of: "\\", with: "/")
            guard !norm.hasPrefix("/"), !norm.contains(":"), !norm.split(separator: "/").contains("..") else {
                throw OmniPlatform.error("INVALID_INPUT", "非法插件入口路径: \(entryVal)")
            }
        }
        if let s = script, s.utf8.count > Self.maxScriptBytes {
            throw OmniPlatform.error("INVALID_INPUT", "插件脚本超过 512KB 上限")
        }
        let cleanPatterns = (urlPatterns ?? []).map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty }
        for pat in cleanPatterns {
            guard (try? NSRegularExpression(pattern: pat)) != nil else {
                throw OmniPlatform.error("INVALID_INPUT", "urlPatterns 正则无效: \(pat)")
            }
        }
        if cleanKind == "declarative" {
            guard let decl = declarative else {
                throw OmniPlatform.error("INVALID_INPUT", "declarative 插件缺少 declarative 配置对象")
            }
            guard ["direct_url", "http_json", "http_html"].contains(decl.mode.lowercased()) else {
                throw OmniPlatform.error("INVALID_INPUT", "不支持的 declarative.mode: \(decl.mode)")
            }
            for pat in [decl.titleRegex, decl.authorRegex, decl.thumbnailRegex, decl.mediaUrlRegex, decl.imageUrlRegex].compactMap({ $0 }).filter({ !$0.isEmpty }) {
                guard (try? NSRegularExpression(pattern: pat)) != nil else {
                    throw OmniPlatform.error("INVALID_INPUT", "声明式正则无效: \(pat)")
                }
            }
        }
        let normTargets = (targets ?? []).map { $0.lowercased() }.filter { Self.validTargets.contains($0) }
        let finalTargets = normTargets.isEmpty ? Self.defaultTargets(for: cleanKind) : normTargets
        let normCaps = (capabilities ?? []).filter { Self.validCapabilities.contains($0) }
        let finalCaps = normCaps.isEmpty ? Self.defaultCapabilities(for: cleanKind) : normCaps
        let cleanPlatforms = platforms.map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty }

        var copy = self
        copy.id = cleanId
        copy.name = cleanName
        copy.version = version.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? "1.0.0" : String(version.prefix(40))
        copy.kind = cleanKind
        copy.priority = max(0, min(1000, priority))
        copy.platforms = cleanPlatforms.isEmpty ? ["*"] : cleanPlatforms
        copy.targets = finalTargets
        copy.capabilities = finalCaps
        copy.urlPatterns = cleanPatterns
        return copy
    }

    public func matches(url: String, platform: String, capability: String, target: String = "ios") -> Bool {
        guard enabled else { return false }
        guard (targets ?? Self.defaultTargets(for: kind)).contains(target) else { return false }
        guard (capabilities ?? Self.defaultCapabilities(for: kind)).contains(capability) else { return false }
        if !platforms.contains("*") && !platforms.contains(platform) { return false }
        let patterns = urlPatterns ?? []
        if !patterns.isEmpty {
            let hit = patterns.contains { pat in
                guard let re = try? NSRegularExpression(pattern: pat, options: .caseInsensitive) else { return false }
                return re.firstMatch(in: url, range: NSRange(url.startIndex..., in: url)) != nil
            }
            if !hit { return false }
        }
        return true
    }

    public static func parseAndValidate(_ jsonText: String) throws -> OmniPluginManifest {
        guard let data = jsonText.data(using: .utf8) else {
            throw OmniPlatform.error("INVALID_INPUT", "插件 JSON 编码无效")
        }
        let decoded: OmniPluginManifest
        do {
            decoded = try JSONDecoder().decode(OmniPluginManifest.self, from: data)
        } catch {
            throw OmniPlatform.error("INVALID_INPUT", "插件 JSON 解析失败: \(error.localizedDescription)")
        }
        return try decoded.normalized()
    }
}

public struct StoredOmniPlugin: Identifiable, Equatable {
    public var id: String { manifest.id }
    public let manifest: OmniPluginManifest
    public let builtin: Bool
    public let overridden: Bool

    public var compatibleWithIOS: Bool {
        let targets = manifest.targets ?? OmniPluginManifest.defaultTargets(for: manifest.kind)
        return targets.contains("ios") && ["declarative", "js", "webview_capture"].contains(manifest.kind)
    }

    public var kindLabel: String {
        switch manifest.kind {
        case "declarative": return "JSON 声明式"
        case "js": return "跨端 JS (JSC)"
        case "webview_capture": return "网页抓包"
        case "ytdlp": return "yt-dlp（仅桌面/Android）"
        case "python": return "Python（仅桌面/Android）"
        default: return manifest.kind
        }
    }
}

public struct BuiltinResolverState: Identifiable, Equatable {
    public let id: String
    public let name: String
    public let description: String
    public let enabled: Bool
    public let priority: Int
}

public struct OmniPluginTestResult: Equatable {
    public let ok: Bool
    public let matched: Bool
    public let pluginId: String
    public let platform: String
    public let elapsedMs: Int
    public let summary: String
    public let rawOutput: String
}

struct PluginOverrideRecord: Codable {
    var enabled: Bool?
    var priority: Int?
}

struct PluginStateFile: Codable {
    var plugins: [String: PluginOverrideRecord] = [:]
    var resolvers: [String: PluginOverrideRecord] = [:]
}
