import Foundation
import Security
import Combine

/// 自定义 Cookie 档案元数据（明文索引与 Keychain 密文分离存储，UI 永不回显明文 Cookie）。
struct CustomCookieProfile: Codable, Identifiable, Equatable {
    let id: String
    var name: String
    var url: String
    var domains: [String]
    var detectedPlatforms: [String]
    var enabled: Bool
    var cookieCount: Int
    var validCookieCount: Int
    var expiredCookieCount: Int
    var earliestExpiry: Int64
    var validityStatus: String
    var onlineStatus: String
    var onlineDetail: String
    var checkedAt: Int64
    var updatedAt: Int64
}

/// 自定义 Cookie 多档案仓库（对标 Android 1.0 CustomCookieRepository）。
/// 运行时按域名权重匹配已启用档案，且始终保证内置平台会话优先。
@MainActor
final class CustomCookieStore: ObservableObject {
    static let shared = CustomCookieStore()

    @Published private(set) var profiles: [CustomCookieProfile] = []

    private let defaults = UserDefaults.standard
    private let indexKey = "omni.customCookies.index.v1"
    private let keychainService = "com.omni.downloader.custom-cookies.v1"
    private static let maxBytes = 2 * 1024 * 1024
    private static let expiringSoonSec: Int64 = 7 * 24 * 3600

    private static let multiLevelSuffixes: Set<String> = [
        "co.uk", "com.cn", "net.cn", "org.cn", "co.jp", "ne.jp", "com.tw", "com.hk"
    ]

    private init() {
        reload()
    }

    func reload() {
        guard let raw = defaults.string(forKey: indexKey), let data = raw.data(using: .utf8),
              let decoded = try? JSONDecoder().decode([CustomCookieProfile].self, from: data) else {
            profiles = []
            return
        }
        profiles = decoded
    }

    func saveProfile(name: String, url: String, rawText: String) throws {
        let trimmed = rawText.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, let bytes = trimmed.data(using: .utf8), bytes.count <= Self.maxBytes else {
            throw OmniPlatform.error("COOKIE_INVALID", "Cookie 内容为空或超过 2 MB 上限")
        }
        var targetURL = url.trimmingCharacters(in: .whitespacesAndNewlines)
        if !targetURL.isEmpty && !targetURL.contains("://") { targetURL = "https://" + targetURL }

        let nowSec = Int64(Date().timeIntervalSince1970)
        let parsed = try Self.parseCookies(trimmed, targetURL: targetURL, nowSec: nowSec)
        guard !parsed.valid.isEmpty else {
            throw OmniPlatform.error("COOKIE_INVALID", "未发现有效或未过期的 Cookie 条目")
        }
        let domains = Array(Set(parsed.valid.map { $0.domain.trimmingCharacters(in: CharacterSet(charactersIn: ".")).lowercased() })).sorted()
        let detected = Self.detectPlatforms(domains: domains)
        let cleanName = String(name.trimmingCharacters(in: .whitespacesAndNewlines).prefix(60))
        let displayName = cleanName.isEmpty ? (detected.first ?? domains.first ?? "Cookie") : cleanName
        let earliest: Int64 = parsed.valid.reduce(Int64(0)) { acc, cookie in
            guard let date = cookie.expiresDate else { return acc }
            let ts = Int64(date.timeIntervalSince1970)
            guard ts > 0 else { return acc }
            return acc == 0 ? ts : min(acc, ts)
        }
        let status = (earliest > 0 && earliest - nowSec < Self.expiringSoonSec) ? "EXPIRING_SOON" : "VALID"

        let id = UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()
        let lines = parsed.valid.map { c in
            "\(c.isHTTPOnly ? "#HttpOnly_" : "")\(c.domain)\t\(c.domain.hasPrefix(".") ? "TRUE" : "FALSE")\t\(c.path)\t\(c.isSecure ? "TRUE" : "FALSE")\t\(Int64(c.expiresDate?.timeIntervalSince1970 ?? 0))\t\(c.name)\t\(c.value)"
        }
        let serialized = Data(("# Netscape HTTP Cookie File\n" + lines.joined(separator: "\n") + "\n").utf8)
        try writeSecret(serialized, id: id)

        let profile = CustomCookieProfile(
            id: id,
            name: displayName,
            url: targetURL.isEmpty ? "https://\(domains.first ?? "")/" : targetURL,
            domains: domains,
            detectedPlatforms: detected,
            enabled: true,
            cookieCount: parsed.total,
            validCookieCount: parsed.valid.count,
            expiredCookieCount: parsed.expired,
            earliestExpiry: earliest,
            validityStatus: status,
            onlineStatus: "UNCHECKED",
            onlineDetail: "",
            checkedAt: 0,
            updatedAt: Int64(Date().timeIntervalSince1970 * 1000)
        )
        profiles.insert(profile, at: 0)
        persistIndex()
    }

    func setEnabled(_ id: String, enabled: Bool) {
        guard let idx = profiles.firstIndex(where: { $0.id == id }) else { return }
        profiles[idx].enabled = enabled
        profiles[idx].updatedAt = Int64(Date().timeIntervalSince1970 * 1000)
        persistIndex()
        for site in profiles[idx].detectedPlatforms { MediaSources.shared.invalidate(site) }
    }

    func delete(_ id: String) {
        let affected = profiles.first(where: { $0.id == id })?.detectedPlatforms ?? []
        deleteSecret(id: id)
        profiles.removeAll { $0.id == id }
        persistIndex()
        for site in affected { MediaSources.shared.invalidate(site) }
    }

    func verifyOnline(_ id: String) async {
        guard let idx = profiles.firstIndex(where: { $0.id == id }) else { return }
        let profile = profiles[idx]
        let isBili = profile.domains.contains { OmniPlatform.owns($0, "bilibili.com") }
        let checkURLString = isBili ? "https://api.bilibili.com/x/web-interface/nav" : (profile.url.isEmpty ? "https://\(profile.domains.first ?? "")/" : profile.url)
        guard let url = URL(string: checkURLString), url.scheme?.lowercased() == "https" else {
            updateOnline(id, status: "ERROR", detail: OmniLocalization.text("校验地址无效"))
            return
        }
        let header = cookieHeader(for: url, id: id)
        guard !header.isEmpty else {
            updateOnline(id, status: "INVALID", detail: OmniLocalization.text("本地 Cookie 已过期或不可读"))
            return
        }
        do {
            let config = try OmniNetwork.configuration()
            config.timeoutIntervalForRequest = 12
            config.timeoutIntervalForResource = 15
            let session = URLSession(configuration: config)
            defer { session.finishTasksAndInvalidate() }
            var req = URLRequest(url: url)
            req.setValue(OmniNetwork.userAgent, forHTTPHeaderField: "User-Agent")
            req.setValue(header, forHTTPHeaderField: "Cookie")
            let (data, response) = try await session.data(for: req)
            guard let http = response as? HTTPURLResponse else {
                updateOnline(id, status: "ERROR", detail: "No HTTP response")
                return
            }
            if isBili, let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
               let info = obj["data"] as? [String: Any] {
                let loggedIn = info["isLogin"] as? Bool ?? false
                let uname = info["uname"] as? String ?? ""
                updateOnline(id, status: loggedIn ? "OK" : "INVALID", detail: loggedIn ? uname : OmniLocalization.text("未登录或已失效"))
                return
            }
            let finalPath = http.url?.path.lowercased() ?? ""
            if http.statusCode == 401 || http.statusCode == 403 || finalPath.contains("/login") || finalPath.contains("/signin") {
                updateOnline(id, status: "INVALID", detail: "HTTP \(http.statusCode)")
            } else if http.statusCode == 429 {
                updateOnline(id, status: "ERROR", detail: "HTTP 429")
            } else if (200...399).contains(http.statusCode) {
                updateOnline(id, status: "OK", detail: "HTTP \(http.statusCode)")
            } else {
                updateOnline(id, status: "ERROR", detail: "HTTP \(http.statusCode)")
            }
        } catch {
            updateOnline(id, status: "ERROR", detail: error.localizedDescription)
        }
    }

    /// 供网络层非主线程调用：从自定义档案索引与 Keychain 获取匹配的补充 Cookie（内置会话优先）。
    nonisolated static func matchingHeader(for url: URL) -> String {
        guard url.scheme?.lowercased() == "https", let host = url.host?.lowercased() else { return "" }
        guard let raw = UserDefaults.standard.string(forKey: "omni.customCookies.index.v1"),
              let data = raw.data(using: .utf8),
              let list = try? JSONDecoder().decode([CustomCookieProfile].self, from: data) else { return "" }
        let scored = list.filter(\.enabled).compactMap { p -> (score: Int, profile: CustomCookieProfile)? in
            let s = bestDomainScore(host: host, domains: p.domains)
            return s > 0 ? (s, p) : nil
        }.sorted { lhs, rhs in
            if lhs.score != rhs.score { return lhs.score > rhs.score }
            if lhs.profile.updatedAt != rhs.profile.updatedAt { return lhs.profile.updatedAt > rhs.profile.updatedAt }
            return lhs.profile.id > rhs.profile.id
        }
        guard let best = scored.first else { return "" }
        return headerFromKeychain(id: best.profile.id, url: url)
    }

    private func cookieHeader(for url: URL, id: String) -> String {
        Self.headerFromKeychain(id: id, url: url)
    }

    nonisolated private static func headerFromKeychain(id: String, url: URL) -> String {
        guard let host = url.host?.lowercased() else { return "" }
        var query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: "com.omni.downloader.custom-cookies.v1",
            kSecAttrAccount as String: id,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne
        ]
        var item: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &item)
        guard status == errSecSuccess, let data = item as? Data,
              let text = String(data: data, encoding: .utf8) else { return "" }
        let now = Date()
        var pairs: [String] = []
        for rawLine in text.components(separatedBy: .newlines) {
            if rawLine.isEmpty || (rawLine.hasPrefix("#") && !rawLine.hasPrefix("#HttpOnly_")) { continue }
            let line = rawLine.hasPrefix("#HttpOnly_") ? String(rawLine.dropFirst(10)) : rawLine
            let parts = line.components(separatedBy: "\t")
            guard parts.count == 7 else { continue }
            let domain = parts[0].lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "."))
            let includeSub = parts[1].uppercased() == "TRUE"
            let path = parts[2]
            let expiry = Double(parts[4]) ?? 0
            if expiry > 0 && Date(timeIntervalSince1970: expiry) <= now { continue }
            let hostOk = includeSub ? OmniPlatform.owns(host, domain) : (host == domain)
            if hostOk && url.path.hasPrefix(path) {
                pairs.append("\(parts[5])=\(parts[6])")
            }
        }
        return pairs.joined(separator: "; ")
    }

    private func updateOnline(_ id: String, status: String, detail: String) {
        guard let idx = profiles.firstIndex(where: { $0.id == id }) else { return }
        profiles[idx].onlineStatus = status
        profiles[idx].onlineDetail = String(detail.prefix(80))
        profiles[idx].checkedAt = Int64(Date().timeIntervalSince1970 * 1000)
        persistIndex()
    }

    private func persistIndex() {
        if let data = try? JSONEncoder().encode(profiles), let text = String(data: data, encoding: .utf8) {
            defaults.set(text, forKey: indexKey)
        }
    }

    private func writeSecret(_ data: Data, id: String) throws {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: keychainService,
            kSecAttrAccount as String: id
        ]
        let status = SecItemUpdate(query as CFDictionary, [kSecValueData as String: data] as CFDictionary)
        if status == errSecItemNotFound {
            var item = query
            item[kSecValueData as String] = data
            item[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
            guard SecItemAdd(item as CFDictionary, nil) == errSecSuccess else {
                throw OmniPlatform.error("COOKIE_INVALID", "无法写入钥匙串")
            }
        } else if status != errSecSuccess {
            throw OmniPlatform.error("COOKIE_INVALID", "无法更新钥匙串")
        }
    }

    private func deleteSecret(id: String) {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: keychainService,
            kSecAttrAccount as String: id
        ]
        SecItemDelete(query as CFDictionary)
    }

    nonisolated static func bestDomainScore(host: String, domains: [String]) -> Int {
        var best = 0
        for raw in domains {
            let d = raw.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "."))
            guard !d.isEmpty else { continue }
            if host == d {
                best = max(best, 1000 + d.count)
            } else if host.hasSuffix("." + d) {
                best = max(best, d.count)
            }
        }
        return best
    }

    static func registrableDomain(from rawHost: String) -> String {
        let parts = rawHost.lowercased().split(separator: ".").map(String.init)
        guard parts.count >= 2 else { return rawHost.lowercased() }
        let lastTwo = parts.suffix(2).joined(separator: ".")
        if multiLevelSuffixes.contains(lastTwo) && parts.count >= 3 {
            return parts.suffix(3).joined(separator: ".")
        }
        return lastTwo
    }

    static func detectPlatforms(domains: [String]) -> [String] {
        var matched: [String] = []
        for site in OmniPlatform.all {
            let known = OmniPlatform.domains[site] ?? []
            if domains.contains(where: { d in known.contains(where: { OmniPlatform.owns(d, $0) }) }) {
                matched.append(site)
            }
        }
        return matched
    }

    private static func parseCookies(_ rawText: String, targetURL: String, nowSec: Int64) throws -> (valid: [HTTPCookie], expired: Int, total: Int) {
        let lines = rawText.components(separatedBy: .newlines)
        let isNetscape = lines.contains { $0.contains("\t") && !$0.hasPrefix("# ") }
        var valid: [HTTPCookie] = []
        var expired = 0
        var total = 0

        if isNetscape {
            for raw in lines {
                let line = raw.trimmingCharacters(in: .whitespacesAndNewlines)
                if line.isEmpty || (line.hasPrefix("#") && !line.hasPrefix("#HttpOnly_")) { continue }
                let httpOnly = line.hasPrefix("#HttpOnly_")
                let payload = httpOnly ? String(line.dropFirst(10)) : line
                let parts = payload.components(separatedBy: "\t")
                guard parts.count == 7 else { continue }
                let host = parts[0].lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "."))
                guard host.contains("."), !parts[5].isEmpty else { continue }
                total += 1
                let expiry = Int64(Double(parts[4]) ?? 0)
                if expiry > 0 && expiry <= nowSec { expired += 1; continue }
                var props: [HTTPCookiePropertyKey: Any] = [
                    .domain: parts[1].uppercased() == "TRUE" ? "." + host : host,
                    .path: parts[2].isEmpty ? "/" : parts[2],
                    .name: parts[5],
                    .value: parts[6],
                    .secure: parts[3].uppercased() == "TRUE" ? "TRUE" : "FALSE"
                ]
                if expiry > 0 { props[.expires] = Date(timeIntervalSince1970: TimeInterval(expiry)) }
                if httpOnly { props[HTTPCookiePropertyKey("HttpOnly")] = "TRUE" }
                if let cookie = HTTPCookie(properties: props) { valid.append(cookie) }
            }
        } else {
            guard let host = URL(string: targetURL)?.host, host.contains(".") else {
                throw OmniPlatform.error("COOKIE_INVALID", "Header 格式必须同时填写目标站点域名/链接")
            }
            let domain = registrableDomain(from: host)
            let expiry = Date(timeIntervalSince1970: TimeInterval(nowSec + 365 * 24 * 3600))
            for part in rawText.split(separator: ";") {
                let pair = part.trimmingCharacters(in: .whitespacesAndNewlines).split(separator: "=", maxSplits: 1, omittingEmptySubsequences: false)
                guard pair.count == 2 else { continue }
                let key = String(pair[0]).trimmingCharacters(in: .whitespaces)
                let val = String(pair[1]).trimmingCharacters(in: .whitespaces)
                guard !key.isEmpty, !val.isEmpty else { continue }
                total += 1
                let props: [HTTPCookiePropertyKey: Any] = [
                    .domain: "." + domain,
                    .path: "/",
                    .name: key,
                    .value: val,
                    .secure: "TRUE",
                    .expires: expiry,
                    HTTPCookiePropertyKey("HttpOnly"): "TRUE"
                ]
                if let cookie = HTTPCookie(properties: props) { valid.append(cookie) }
            }
        }
        return (valid, expired, total)
    }
}
