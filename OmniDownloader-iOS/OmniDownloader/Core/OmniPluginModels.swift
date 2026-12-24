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
    public static let trustBuiltin = "trusted_builtin"
    public static let trustVerifiedOfficial = "verified_official"
    public static let trustVerifiedThirdParty = "verified_third_party"
    public static let trustUnverifiedLocal = "unverified_local"
    public static let trustBlocked = "blocked"
    public static let validTrustLevels: Set<String> = [
        trustBuiltin, trustVerifiedOfficial, trustVerifiedThirdParty, trustUnverifiedLocal, trustBlocked
    ]
    public static let validPermissions: Set<String> = [
        "network", "network.domain", "session.request",
        "storage.read", "storage.write", "media.process",
        "browser.capture", "engine.invoke"
    ]
    public static let codePluginKinds: Set<String> = ["js", "python", "ytdlp"]
    public static let highPrivilegeKinds: Set<String> = ["python", "ytdlp"]
    public static let validKinds: Set<String> = ["declarative", "js", "webview_capture", "ytdlp", "python"]
    public static let validTargets: Set<String> = ["windows", "android", "ios"]
    public static let validCapabilities: Set<String> = [
        "beforeAnalyze", "extractVideo", "extractImages", "extractProfile",
        "transformFormats", "beforeDownload", "webviewCapture"
    ]
    public static let maxScriptBytes = 512 * 1024
    public static let maxRegexLength = 256
    public static let maxRegexScanChars = 512 * 1024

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
    public var permissions: [String]?
    public var allowedDomains: [String]?
    public var trustLevel: String?
    public var authorized: Bool?
    public var urlPatterns: [String]?
    public var config: [String: OmniJsonValue]?
    public var entry: String?
    public var script: String?
    public var declarative: OmniDeclarativeSpec?

    public static func defaultPermissions(for kind: String, declarative: OmniDeclarativeSpec? = nil) -> [String] {
        switch kind {
        case "declarative":
            let mode = (declarative?.mode ?? "direct_url").lowercased()
            return mode == "direct_url" ? [] : ["network"]
        case "js": return ["network"]
        case "webview_capture": return ["browser.capture"]
        case "ytdlp", "python": return ["engine.invoke", "network"]
        default: return []
        }
    }

    public static func assertSafeRegex(_ pattern: String, fieldName: String = "regex") throws {
        let pat = pattern.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !pat.isEmpty else { return }
        guard pat.count <= maxRegexLength else {
            throw OmniPlatform.error("INVALID_INPUT", "\(fieldName) 长度超过 \(maxRegexLength) 字符上限")
        }
        let chars = Array(pat)
        var stack: [Bool] = []
        var quantCount = 0
        var inCharClass = false
        var lastClosedHadQuant = false
        var i = 0
        while i < chars.count {
            let ch = chars[i]
            if ch == "\\" {
                if i + 1 < chars.count, let ascii = chars[i + 1].asciiValue, ascii >= 49 && ascii <= 57, stack.contains(true) {
                    throw OmniPlatform.error("INVALID_INPUT", "\(fieldName) 不允许在量词分组内使用反向引用")
                }
                i += 2
                lastClosedHadQuant = false
                continue
            }
            if inCharClass {
                if ch == "]" { inCharClass = false }
                i += 1
                continue
            }
            if ch == "[" { inCharClass = true; lastClosedHadQuant = false; i += 1; continue }
            if ch == "(" {
                guard stack.count < 8 else {
                    throw OmniPlatform.error("INVALID_INPUT", "\(fieldName) 分组嵌套超过 8 层上限")
                }
                stack.append(false)
                lastClosedHadQuant = false
                i += 1
                continue
            }
            if ch == ")" {
                let popped = stack.popLast() ?? false
                lastClosedHadQuant = popped
                if popped && !stack.isEmpty { stack[stack.count - 1] = true }
                i += 1
                continue
            }
            var isAmpQuant = false
            var step = 1
            if ch == "+" || ch == "*" {
                isAmpQuant = true
                quantCount += 1
            } else if ch == "{" {
                if let closeIdx = chars[(i + 1)...].firstIndex(of: "}") {
                    let inner = String(chars[(i + 1)..<closeIdx])
                    if inner.range(of: #"^\d+(?:,\d*)?$"#, options: .regularExpression) != nil {
                        quantCount += 1
                        step = closeIdx - i + 1
                        let parts = inner.split(separator: ",", omittingEmptySubsequences: false)
                        let upper: Int
                        if parts.count == 2 {
                            upper = parts[1].isEmpty ? 999 : (Int(parts[1]) ?? 999)
                        } else {
                            upper = Int(parts[0]) ?? 1
                        }
                        if upper >= 2 { isAmpQuant = true }
                    }
                }
            }
            guard quantCount <= 20 else {
                throw OmniPlatform.error("INVALID_INPUT", "\(fieldName) 量词数量超过 20 上限")
            }
            if isAmpQuant {
                if lastClosedHadQuant {
                    throw OmniPlatform.error("INVALID_INPUT", "\(fieldName) 包含嵌套量词，存在正则回溯风险")
                }
                if !stack.isEmpty { stack[stack.count - 1] = true }
                lastClosedHadQuant = false
            } else if ch != "?" {
                lastClosedHadQuant = false
            }
            i += step
        }
        guard (try? NSRegularExpression(pattern: pat)) != nil else {
            throw OmniPlatform.error("INVALID_INPUT", "\(fieldName) 正则无效: \(pat)")
        }
    }

    public var isHighPrivilege: Bool {
        Self.highPrivilegeKinds.contains(kind) || effectivePermissions().contains("engine.invoke")
    }

    public func effectivePermissions() -> Set<String> {
        if let perms = permissions {
            return Set(perms.filter { Self.validPermissions.contains($0) })
        }
        return Set(Self.defaultPermissions(for: kind, declarative: declarative))
    }

    public func normalizedAllowedDomains() -> [String] {
        var seen = Set<String>()
        var out: [String] = []
        for raw in allowedDomains ?? [] {
            let d = raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "."))
            if !d.isEmpty, !d.contains("/"), !d.contains(":"), !d.contains(" "), seen.insert(d).inserted {
                out.append(d)
            }
        }
        return out
    }

    public func assertAuthorized() throws {
        if (trustLevel ?? Self.trustUnverifiedLocal).lowercased() == Self.trustBlocked {
            throw OmniPlatform.error("ACCESS_DENIED", "插件 \(id) 已被封禁 (blocked)")
        }
        if Self.codePluginKinds.contains(kind), authorized == false {
            throw OmniPlatform.error("ACCESS_DENIED", "代码插件 \(id) 未经用户授权，禁止执行")
        }
    }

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
            try Self.assertSafeRegex(pat, fieldName: "urlPatterns")
        }
        if cleanKind == "declarative" {
            guard let decl = declarative else {
                throw OmniPlatform.error("INVALID_INPUT", "declarative 插件缺少 declarative 配置对象")
            }
            guard ["direct_url", "http_json", "http_html"].contains(decl.mode.lowercased()) else {
                throw OmniPlatform.error("INVALID_INPUT", "不支持的 declarative.mode: \(decl.mode)")
            }
            for pat in [decl.titleRegex, decl.authorRegex, decl.thumbnailRegex, decl.mediaUrlRegex, decl.imageUrlRegex].compactMap({ $0 }).filter({ !$0.isEmpty }) {
                try Self.assertSafeRegex(pat, fieldName: "declarative.regex")
            }
        }
        let normTargets = (targets ?? []).map { $0.lowercased() }.filter { Self.validTargets.contains($0) }
        let finalTargets = normTargets.isEmpty ? Self.defaultTargets(for: cleanKind) : normTargets
        let normCaps = (capabilities ?? []).filter { Self.validCapabilities.contains($0) }
        let finalCaps = normCaps.isEmpty ? Self.defaultCapabilities(for: cleanKind) : normCaps
        let finalPerms: [String]
        if let rawPerms = permissions {
            for p in rawPerms where !p.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                guard Self.validPermissions.contains(p) else {
                    throw OmniPlatform.error("INVALID_INPUT", "不支持的插件权限: \(p)")
                }
            }
            finalPerms = Array(NSOrderedSet(array: rawPerms.filter { Self.validPermissions.contains($0) })) as? [String] ?? []
        } else {
            finalPerms = Self.defaultPermissions(for: cleanKind, declarative: declarative)
        }
        let rawTrust = (trustLevel ?? Self.trustUnverifiedLocal).trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let finalTrust = Self.validTrustLevels.contains(rawTrust) ? rawTrust : Self.trustUnverifiedLocal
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
        copy.permissions = finalPerms
        copy.allowedDomains = copy.normalizedAllowedDomains()
        copy.trustLevel = finalTrust
        copy.urlPatterns = cleanPatterns
        return copy
    }

    public func matches(url: String, platform: String, capability: String, target: String = "ios") -> Bool {
        guard enabled else { return false }
        if (trustLevel ?? Self.trustUnverifiedLocal).lowercased() == Self.trustBlocked { return false }
        if Self.codePluginKinds.contains(kind), authorized == false { return false }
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
    var authorized: Bool?
    var trustLevel: String?
}

struct PluginStateFile: Codable {
    var plugins: [String: PluginOverrideRecord] = [:]
    var resolvers: [String: PluginOverrideRecord] = [:]
}
