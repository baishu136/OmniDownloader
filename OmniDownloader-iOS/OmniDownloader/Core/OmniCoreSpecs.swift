import Foundation

/// iOS 可编辑共享核心规范元数据摘要（与 Windows / Android 对齐）。
public struct CoreSpecSummary: Identifiable, Equatable {
    public let id: String
    public let file: String
    public let title: String
    public let description: String
    public let overridden: Bool
}

/// 三端共享核心规范加载与热覆写管理器（Bundle OmniCore/specs + Application Support/OmniCore/specs）。
public final class OmniCoreSpecs {
    public static let editableSpecIds = ["platforms", "error_catalog", "policies"]
    public static let specFiles: [String: String] = [
        "core_manifest": "core_manifest.json",
        "platforms": "platforms.json",
        "error_catalog": "error_catalog.json",
        "policies": "policies.json",
        "plugin_schema": "plugin_schema.json",
    ]
    public static let maxSpecBytes = 1024 * 1024

    private let lock = NSLock()
    private let defaultReader: (String) -> Data?
    private let overrideDir: URL
    private var cache: [String: [String: Any]] = [:]
    public private(set) var generation: Int = 0

    public init(defaultReader: @escaping (String) -> Data?, overrideDir: URL) {
        self.defaultReader = defaultReader
        self.overrideDir = overrideDir
        try? FileManager.default.createDirectory(at: overrideDir, withIntermediateDirectories: true)
    }

    public static func makeDefault() -> OmniCoreSpecs {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? FileManager.default.temporaryDirectory
        let overrideDir = base.appendingPathComponent("OmniCore/specs", isDirectory: true)
        return OmniCoreSpecs(
            defaultReader: { relativeName in
                Self.loadBundledResource(subpath: "OmniCore/specs/\(relativeName)", fallbackName: relativeName)
            },
            overrideDir: overrideDir
        )
    }

    static func loadBundledResource(subpath: String, fallbackName: String) -> Data? {
        let nsSub = subpath as NSString
        let dir = nsSub.deletingLastPathComponent
        let file = nsSub.lastPathComponent as NSString
        let name = file.deletingPathExtension
        let ext = file.pathExtension
        if let url = Bundle.main.url(forResource: name, withExtension: ext, subdirectory: dir),
           let data = try? Data(contentsOf: url) {
            return data
        }
        let fb = fallbackName as NSString
        if let url = Bundle.main.url(forResource: fb.deletingPathExtension, withExtension: fb.pathExtension),
           let data = try? Data(contentsOf: url) {
            return data
        }
        return nil
    }

    public func getSpec(_ specId: String) -> [String: Any] {
        lock.lock()
        defer { lock.unlock() }
        if let cached = cache[specId] { return cached }
        guard let fileName = Self.specFiles[specId] else { return [:] }
        let overrideURL = overrideDir.appendingPathComponent(fileName)
        if FileManager.default.fileExists(atPath: overrideURL.path),
           let data = try? Data(contentsOf: overrideURL),
           let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] {
            if !Self.editableSpecIds.contains(specId) || (try? Self.validateSpec(specId, obj)) != nil {
                cache[specId] = obj
                return obj
            }
        }
        let bundled = defaultReader(fileName)
            .flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] } ?? [:]
        cache[specId] = bundled
        return bundled
    }

    public func getSpecText(_ specId: String) -> String {
        let obj = getSpec(specId)
        guard JSONSerialization.isValidJSONObject(obj),
              let data = try? JSONSerialization.data(withJSONObject: obj, options: [.prettyPrinted, .sortedKeys]),
              let text = String(data: data, encoding: .utf8) else {
            return "{}"
        }
        return text
    }

    public func hasOverride(_ specId: String) -> Bool {
        guard let fileName = Self.specFiles[specId] else { return false }
        return FileManager.default.fileExists(atPath: overrideDir.appendingPathComponent(fileName).path)
    }

    public func listEditableSpecs() -> [CoreSpecSummary] {
        let manifest = getSpec("core_manifest")
        var metaMap: [String: [String: Any]] = [:]
        for item in manifest["editableSpecs"] as? [[String: Any]] ?? [] {
            if let id = item["id"] as? String { metaMap[id] = item }
        }
        return Self.editableSpecIds.map { id in
            let meta = metaMap[id] ?? [:]
            return CoreSpecSummary(
                id: id,
                file: Self.specFiles[id] ?? "\(id).json",
                title: meta["title"] as? String ?? id,
                description: meta["description"] as? String ?? "",
                overridden: hasOverride(id)
            )
        }
    }

    public func saveOverride(_ specId: String, jsonText: String) throws {
        guard Self.editableSpecIds.contains(specId), let fileName = Self.specFiles[specId] else {
            throw OmniPlatform.error("INVALID_INPUT", "规范 \(specId) 不允许在线编辑")
        }
        guard let raw = jsonText.data(using: .utf8), raw.count <= Self.maxSpecBytes else {
            throw OmniPlatform.error("INVALID_INPUT", "规范文件超过 1MB 上限")
        }
        guard let obj = (try? JSONSerialization.jsonObject(with: raw)) as? [String: Any] else {
            throw OmniPlatform.error("INVALID_INPUT", "规范内容必须是合法 JSON 对象")
        }
        try Self.validateSpec(specId, obj)
        let pretty = try JSONSerialization.data(withJSONObject: obj, options: [.prettyPrinted, .sortedKeys])
        lock.lock()
        defer { lock.unlock() }
        try FileManager.default.createDirectory(at: overrideDir, withIntermediateDirectories: true)
        try pretty.write(to: overrideDir.appendingPathComponent(fileName), options: .atomic)
        cache[specId] = obj
        generation += 1
    }

    public func resetOverride(_ specId: String) {
        guard let fileName = Self.specFiles[specId] else { return }
        lock.lock()
        defer { lock.unlock() }
        try? FileManager.default.removeItem(at: overrideDir.appendingPathComponent(fileName))
        cache.removeValue(forKey: specId)
        generation += 1
    }

    public func reload() {
        lock.lock()
        defer { lock.unlock() }
        cache.removeAll()
        generation += 1
    }

    public func platformOrder() -> [String] {
        let rows = getSpec("platforms")["platforms"] as? [[String: Any]] ?? []
        return rows.compactMap { $0["name"] as? String }
    }

    public func detectPlatform(_ url: String) -> String {
        let trimmed = url.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.range(of: #"^(?i)BV[0-9A-Za-z]{10}$"#, options: .regularExpression) != nil {
            return "哔哩哔哩"
        }
        guard let host = URL(string: trimmed)?.host?.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: ".")),
              !host.isEmpty else {
            return "网络视频"
        }
        for row in getSpec("platforms")["platforms"] as? [[String: Any]] ?? [] {
            guard let name = row["name"] as? String, let hosts = row["hosts"] as? [String] else { continue }
            if hosts.contains(where: { dom in
                let d = dom.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "."))
                return !d.isEmpty && (host == d || host.hasSuffix("." + d))
            }) {
                return name
            }
        }
        return OmniPlatform.detect(trimmed)
    }

    public func extractContentId(_ url: String, platform: String) -> String {
        for row in getSpec("platforms")["platforms"] as? [[String: Any]] ?? [] {
            guard (row["name"] as? String) == platform else { continue }
            for pat in row["contentIdPatterns"] as? [String] ?? [] {
                if let re = try? NSRegularExpression(pattern: pat, options: .caseInsensitive),
                   let m = re.firstMatch(in: url, range: NSRange(url.startIndex..., in: url)),
                   m.numberOfRanges > 1,
                   let range = Range(m.range(at: 1), in: url) {
                    return String(url[range])
                }
            }
        }
        return OmniPlatform.identifier(url)
    }

    public func pluginTimeoutSec() -> TimeInterval {
        let limits = getSpec("policies")["limits"] as? [String: Any] ?? [:]
        let ms = (limits["maxPluginTimeoutMs"] as? NSNumber)?.doubleValue ?? 15000
        return max(0.5, min(120.0, ms / 1000.0))
    }

    public func breakerPolicy() -> (windowSec: TimeInterval, threshold: Int, openSec: TimeInterval) {
        let router = getSpec("policies")["router"] as? [String: Any] ?? [:]
        let window = (router["breakerWindowSec"] as? NSNumber)?.doubleValue ?? 600
        let threshold = (router["breakerThreshold"] as? NSNumber)?.intValue ?? 3
        let openSec = (router["breakerOpenSec"] as? NSNumber)?.doubleValue ?? 900
        return (window, max(1, threshold), openSec)
    }

    public static func validateSpec(_ specId: String, _ obj: [String: Any]) throws {
        switch specId {
        case "platforms":
            guard let arr = obj["platforms"] as? [[String: Any]], !arr.isEmpty else {
                throw OmniPlatform.error("INVALID_INPUT", "platforms.json 必须包含非空 platforms 数组")
            }
            var seen = Set<String>()
            for item in arr {
                guard let id = item["id"] as? String, !id.isEmpty,
                      let name = item["name"] as? String, !name.isEmpty,
                      item["hosts"] is [String] else {
                    throw OmniPlatform.error("INVALID_INPUT", "平台条目缺少 id、name 或 hosts")
                }
                guard seen.insert(id).inserted else {
                    throw OmniPlatform.error("INVALID_INPUT", "存在重复平台 id: \(id)")
                }
            }
        case "error_catalog":
            guard let errs = obj["errors"] as? [String: [String: Any]], !errs.isEmpty else {
                throw OmniPlatform.error("INVALID_INPUT", "error_catalog.json 必须包含非空 errors 映射")
            }
            for (k, v) in errs {
                guard v["numericCode"] is Int else {
                    throw OmniPlatform.error("INVALID_INPUT", "错误码 \(k) 缺少整数 numericCode")
                }
            }
        case "policies":
            guard obj["router"] is [String: Any], let limits = obj["limits"] as? [String: Any] else {
                throw OmniPlatform.error("INVALID_INPUT", "policies.json 必须包含 router 与 limits 对象")
            }
            let timeout = (limits["maxPluginTimeoutMs"] as? NSNumber)?.intValue ?? 15000
            guard (500...120_000).contains(timeout) else {
                throw OmniPlatform.error("INVALID_INPUT", "maxPluginTimeoutMs 必须在 500 到 120000 之间")
            }
        default:
            break
        }
    }
}
