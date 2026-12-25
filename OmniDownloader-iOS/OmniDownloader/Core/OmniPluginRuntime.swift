import Foundation
import JavaScriptCore
import CryptoKit
import Darwin

/// 跨端一致的短时熔断器（隔离异常插件，保护内置提取器）。
public final class OmniCircuitBreaker {
    private let lock = NSLock()
    private let specs: OmniCoreSpecs
    private var failures: [String: [TimeInterval]] = [:]
    private var openUntil: [String: TimeInterval] = [:]

    public init(specs: OmniCoreSpecs) {
        self.specs = specs
    }

    public func reset() {
        lock.lock(); defer { lock.unlock() }
        failures.removeAll()
        openUntil.removeAll()
    }

    public func isOpen(site: String, resolverId: String, now: TimeInterval = Date().timeIntervalSince1970) -> Bool {
        let key = "\(site)|\(resolverId)"
        lock.lock(); defer { lock.unlock() }
        guard let until = openUntil[key] else { return false }
        if now >= until {
            openUntil.removeValue(forKey: key)
            failures.removeValue(forKey: key)
            return false
        }
        return true
    }

    public func recordFailure(site: String, resolverId: String, now: TimeInterval = Date().timeIntervalSince1970) {
        let (windowSec, threshold, openSec) = specs.breakerPolicy()
        let key = "\(site)|\(resolverId)"
        lock.lock(); defer { lock.unlock() }
        var hist = (failures[key] ?? []).filter { now - $0 <= windowSec }
        hist.append(now)
        failures[key] = hist
        if hist.count >= threshold {
            openUntil[key] = now + openSec
        }
    }

    public func recordSuccess(site: String, resolverId: String) {
        let key = "\(site)|\(resolverId)"
        lock.lock(); defer { lock.unlock() }
        failures.removeValue(forKey: key)
        openUntil.removeValue(forKey: key)
    }
}

/// 禁用自动重定向并支持同步流式限流的 URLSession 委托，防止超大响应 OOM 与悬空任务。
private final class BrokerSyncStreamDelegate: NSObject, URLSessionDataDelegate, URLSessionTaskDelegate {
    private let maxBytes: Int
    private let sem = DispatchSemaphore(value: 0)
    private let lock = NSLock()
    private var buffer = Data()
    private var httpResponse: HTTPURLResponse?
    private var terminalError: Error?
    private var finished = false

    init(maxBytes: Int) {
        self.maxBytes = maxBytes
    }

    func urlSession(
        _ session: URLSession,
        task: URLSessionTask,
        willPerformHTTPRedirection response: HTTPURLResponse,
        newRequest request: URLRequest,
        completionHandler: @escaping (URLRequest?) -> Void
    ) {
        // 严禁系统自动跟随重定向：交由 Broker 手工逐跳执行 SSRF 与 Cookie 域校验
        lock.lock()
        self.httpResponse = response
        lock.unlock()
        completionHandler(nil)
    }

    func urlSession(
        _ session: URLSession,
        dataTask: URLSessionDataTask,
        didReceive response: URLResponse,
        completionHandler: @escaping (URLSession.ResponseDisposition) -> Void
    ) {
        lock.lock()
        if let http = response as? HTTPURLResponse {
            self.httpResponse = http
            if http.expectedContentLength > Int64(maxBytes) {
                self.terminalError = OmniPlatform.error("PLUGIN_ERROR", "插件响应体超过 4MB 限制")
                lock.unlock()
                completionHandler(.cancel)
                return
            }
        }
        lock.unlock()
        completionHandler(.allow)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        lock.lock()
        if buffer.count + data.count > maxBytes {
            terminalError = OmniPlatform.error("PLUGIN_ERROR", "插件响应体超过 4MB 限制")
            lock.unlock()
            dataTask.cancel()
            return
        }
        buffer.append(data)
        lock.unlock()
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        lock.lock()
        if terminalError == nil, let error {
            let nsErr = error as NSError
            // 主动拦截重定向时不视为失败
            if !(httpResponse != nil && (300...399).contains(httpResponse!.statusCode) && nsErr.code == NSURLErrorCancelled) {
                terminalError = error
            }
        }
        finished = true
        lock.unlock()
        sem.signal()
    }

    func wait(task: URLSessionDataTask, timeout: TimeInterval) throws -> (HTTPURLResponse, Data) {
        let res = sem.wait(timeout: .now() + max(0.1, timeout))
        if res == .timedOut {
            task.cancel()
            throw OmniPlatform.error("PLUGIN_ERROR", "插件网络请求超时")
        }
        lock.lock(); defer { lock.unlock() }
        if let err = terminalError { throw err }
        guard let http = httpResponse else {
            throw OmniPlatform.error("NETWORK_ERROR", "没有有效的网络响应")
        }
        return (http, buffer)
    }
}

private final class NoRedirectSessionDelegate: NSObject, URLSessionTaskDelegate {
    func urlSession(
        _ session: URLSession,
        task: URLSessionTask,
        willPerformHTTPRedirection response: HTTPURLResponse,
        newRequest request: URLRequest,
        completionHandler: @escaping (URLRequest?) -> Void
    ) {
        completionHandler(nil)
    }
}

/// iOS 声明式 JSON 提取器 + 受控 JavaScriptCore 运行时。
///
/// V2 安全加固：
/// - assertPublicHttpURL 补齐 getaddrinfo DNS 解析与 IPv6-mapped IPv4 (::ffff:...) 拦截；
/// - 统一 Host HTTP Broker：校验 network/network.domain/session.request 权限、禁止自动重定向并逐跳重检 SSRF 与 Cookie 域、
///   复用共享 URLSession、流式字节上限防 OOM、同步超时强制 task.cancel()；
/// - 由于 Apple JavaScriptCore 无法在公有 API 下强制中断同步死循环，默认拒绝运行 unverified_local 任意 JS 插件。
public final class OmniPluginRuntime {
    public typealias HttpOverride = (_ url: String, _ method: String, _ headers: [String: String], _ body: String?) -> (Int, String)

    private static let maxResponseBytes = 4 * 1024 * 1024
    private static let maxRedirectHops = 5
    private static let maxRpcCalls = 64
    private static let forbiddenReqHeaders: Set<String> = ["cookie", "cookie2", "authorization", "proxy-authorization", "host"]

    /// 是否允许在 iOS 上运行未验证本地 JS 代码插件（默认 false，满足 Section 11 强制安全约束）。
    public var allowUntrustedLocalJS: Bool
    public let sourceRefs: OmniSourceRefStore

    private let bootstrapReader: () -> String
    private let sessionLock = NSLock()
    private var cachedProxyKey: String = ""
    private var sharedAsyncSession: URLSession?
    private let noRedirectDelegate = NoRedirectSessionDelegate()

    public init(
        allowUntrustedLocalJS: Bool = false,
        sourceRefs: OmniSourceRefStore = OmniSourceRefStore(),
        bootstrapReader: @escaping () -> String
    ) {
        self.allowUntrustedLocalJS = allowUntrustedLocalJS
        self.sourceRefs = sourceRefs
        self.bootstrapReader = bootstrapReader
    }

    public static func makeDefault() -> OmniPluginRuntime {
        OmniPluginRuntime(allowUntrustedLocalJS: false) {
            if let data = OmniCoreSpecs.loadBundledResource(
                subpath: "OmniCore/scripts/omni_bridge_bootstrap.js",
                fallbackName: "omni_bridge_bootstrap.js"
            ), let text = String(data: data, encoding: .utf8) {
                return text
            }
            return ""
        }
    }

    deinit {
        sessionLock.lock()
        sharedAsyncSession?.invalidateAndCancel()
        sharedAsyncSession = nil
        sessionLock.unlock()
    }

    private func getSharedAsyncSession() throws -> URLSession {
        let proxyKey = UserDefaults.standard.string(forKey: "omni.proxy") ?? ""
        sessionLock.lock(); defer { sessionLock.unlock() }
        if let existing = sharedAsyncSession, cachedProxyKey == proxyKey {
            return existing
        }
        sharedAsyncSession?.finishTasksAndInvalidate()
        let config = try OmniNetwork.configuration()
        config.httpCookieStorage = nil
        config.httpShouldSetCookies = false
        let session = URLSession(configuration: config, delegate: noRedirectDelegate, delegateQueue: nil)
        sharedAsyncSession = session
        cachedProxyKey = proxyKey
        return session
    }

    private static func isNonPublicIPv4(_ b0: UInt8, _ b1: UInt8, _ b2: UInt8, _ b3: UInt8) -> Bool {
        if b0 == 0 || b0 == 10 || b0 == 127 { return true }
        if b0 == 100 && (64...127).contains(b1) { return true } // CGNAT 100.64.0.0/10
        if b0 == 169 && b1 == 254 { return true } // Link-local
        if b0 == 172 && (16...31).contains(b1) { return true }
        if b0 == 192 && b1 == 168 { return true }
        if b0 == 192 && b1 == 0 && b2 == 0 { return true }
        if b0 == 198 && (18...19).contains(b1) { return true }
        if b0 >= 224 { return true } // Multicast + reserved + broadcast
        return false
    }

    private static func isNonPublicIPv6(_ bytes: [UInt8]) -> Bool {
        guard bytes.count == 16 else { return true }
        // :: (unspecified) or ::1 (loopback)
        if bytes[0..<15].allSatisfy({ $0 == 0 }) && (bytes[15] == 0 || bytes[15] == 1) { return true }
        // ULA fc00::/7, link-local fe80::/10, multicast ff00::/8
        if (bytes[0] & 0xFE) == 0xFC { return true }
        if bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80 { return true }
        if bytes[0] == 0xFF { return true }
        // IPv6-mapped IPv4 (::ffff:a.b.c.d) 或 IPv4-compatible (::a.b.c.d)
        let firstTenZero = bytes[0..<10].allSatisfy { $0 == 0 }
        let isMapped = firstTenZero && bytes[10] == 0xFF && bytes[11] == 0xFF
        let isCompat = firstTenZero && bytes[10] == 0x00 && bytes[11] == 0x00
        if isMapped || isCompat {
            return isNonPublicIPv4(bytes[12], bytes[13], bytes[14], bytes[15])
        }
        // 6to4 (2002::/16)
        if bytes[0] == 0x20 && bytes[1] == 0x02 {
            return isNonPublicIPv4(bytes[2], bytes[3], bytes[4], bytes[5])
        }
        return false
    }

    private static func isNonPublicIPString(_ rawHost: String) -> Bool? {
        let host = rawHost.trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
        var v4 = in_addr()
        if inet_pton(AF_INET, host, &v4) == 1 || inet_aton(host, &v4) == 1 {
            let val = UInt32(bigEndian: v4.s_addr)
            return isNonPublicIPv4(
                UInt8((val >> 24) & 0xFF),
                UInt8((val >> 16) & 0xFF),
                UInt8((val >> 8) & 0xFF),
                UInt8(val & 0xFF)
            )
        }
        var v6 = in6_addr()
        if inet_pton(AF_INET6, host, &v6) == 1 {
            let bytes = withUnsafeBytes(of: &v6) { Array($0) }
            return isNonPublicIPv6(bytes)
        }
        return nil
    }

    private static func resolvesToNonPublicIP(host: String, port: Int) -> Bool {
        var hints = addrinfo()
        hints.ai_socktype = SOCK_STREAM
        hints.ai_family = AF_UNSPEC
        var resPtr: UnsafeMutablePointer<addrinfo>?
        let status = getaddrinfo(host, String(port), &hints, &resPtr)
        guard status == 0, let first = resPtr else { return false }
        defer { freeaddrinfo(first) }
        var cursor: UnsafeMutablePointer<addrinfo>? = first
        while let current = cursor {
            if let sa = current.pointee.ai_addr {
                if current.pointee.ai_family == AF_INET {
                    let addr = sa.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr }
                    let val = UInt32(bigEndian: addr.s_addr)
                    if isNonPublicIPv4(
                        UInt8((val >> 24) & 0xFF),
                        UInt8((val >> 16) & 0xFF),
                        UInt8((val >> 8) & 0xFF),
                        UInt8(val & 0xFF)
                    ) {
                        return true
                    }
                } else if current.pointee.ai_family == AF_INET6 {
                    var addr6 = sa.withMemoryRebound(to: sockaddr_in6.self, capacity: 1) { $0.pointee.sin6_addr }
                    let bytes = withUnsafeBytes(of: &addr6) { Array($0) }
                    if isNonPublicIPv6(bytes) {
                        return true
                    }
                }
            }
            cursor = current.pointee.ai_next
        }
        return false
    }

    public func assertPublicHttpURL(_ rawUrl: String, allowPrivate: Bool = false) throws -> URL {
        let trimmed = rawUrl.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let url = URL(string: trimmed),
              let scheme = url.scheme?.lowercased(), ["http", "https"].contains(scheme),
              let hostRaw = url.host?.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: ".")),
              !hostRaw.isEmpty else {
            throw OmniPlatform.error("INVALID_INPUT", "仅支持有效的 HTTP/HTTPS 链接")
        }
        if url.user != nil || url.password != nil {
            throw OmniPlatform.error("ACCESS_DENIED", "插件禁止访问包含内嵌账号密码的 URL")
        }
        if allowPrivate { return url }
        let host = hostRaw.trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
        if host == "localhost" || host == "localhost.localdomain" ||
            host.hasSuffix(".local") || host.hasSuffix(".localhost") || host.hasSuffix(".internal") {
            throw OmniPlatform.error("ACCESS_DENIED", "插件禁止访问本地或内网地址")
        }
        if let nonPublic = Self.isNonPublicIPString(host) {
            if nonPublic {
                throw OmniPlatform.error("ACCESS_DENIED", "插件禁止访问私网或回环 IP")
            }
            return url
        }
        let port = url.port ?? (scheme == "https" ? 443 : 80)
        if Self.resolvesToNonPublicIP(host: host, port: port) {
            throw OmniPlatform.error("ACCESS_DENIED", "插件目标域名解析到私网或回环地址")
        }
        return url
    }

    private func validateNetworkPermission(plugin: OmniPluginManifest, targetURL: URL) throws -> Bool {
        try plugin.assertAuthorized()
        let perms = plugin.effectivePermissions()
        let hasNet = perms.contains("network")
        let hasDomainNet = perms.contains("network.domain")
        guard hasNet || hasDomainNet else {
            throw OmniPlatform.error("ACCESS_DENIED", "插件 \(plugin.id) 未声明 network 权限，禁止发起网络请求")
        }
        let allowedDomains = plugin.normalizedAllowedDomains()
        if hasDomainNet && !hasNet && allowedDomains.isEmpty {
            throw OmniPlatform.error("ACCESS_DENIED", "插件 \(plugin.id) 使用 network.domain 权限但未配置 allowedDomains")
        }
        if !allowedDomains.isEmpty {
            let host = (targetURL.host ?? "").lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "."))
            let ok = allowedDomains.contains { dom in host == dom || host.hasSuffix("." + dom) }
            guard ok else {
                throw OmniPlatform.error("ACCESS_DENIED", "插件 \(plugin.id) 目标域名 \(host) 不在 allowedDomains 许可范围内")
            }
        }
        return perms.contains("session.request")
    }

    private func buildBrokerRequest(
        url: URL,
        method: String,
        headers: [String: String],
        body: String?,
        site: String,
        allowSessionCookies: Bool
    ) -> URLRequest {
        var req = URLRequest(url: url)
        req.httpMethod = method
        req.setValue(OmniNetwork.userAgent, forHTTPHeaderField: "User-Agent")
        for (k, v) in headers where !Self.forbiddenReqHeaders.contains(k.lowercased()) {
            req.setValue(v, forHTTPHeaderField: k)
        }
        // 仅当插件拥有 session.request 权限、目标域名未命中已禁用内置平台且符合同平台上下文约束时，按跳解析受控 Cookie
        if allowSessionCookies, let host = url.host?.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: ".")) {
            let matchedBuiltin = OmniPlatform.all.first { candidate in
                (OmniPlatform.domains[candidate] ?? []).contains { OmniPlatform.owns(host, $0) }
            }
            // 全局禁用门控：只要目标主机归属任意已禁用内置平台，彻底阻断内置与自定义 Cookie
            if let matchedBuiltin, !PlatformSession.shared.enabled(matchedBuiltin) {
                if let body, method == "POST" { req.httpBody = Data(body.utf8) }
                return req
            }
            let platformDomains = OmniPlatform.domains[site] ?? []
            if !platformDomains.isEmpty {
                // 已知平台上下文严格限制仅向该平台域名发放 Cookie
                if PlatformSession.shared.enabled(site),
                   platformDomains.contains(where: { OmniPlatform.owns(host, $0) }) {
                    let cookie = PlatformSession.shared.header(site, url: url)
                    if !cookie.isEmpty {
                        req.setValue(cookie, forHTTPHeaderField: "Cookie")
                    }
                }
            } else {
                let targetSite = matchedBuiltin ?? site
                let cookie = PlatformSession.shared.header(targetSite, url: url)
                if !cookie.isEmpty {
                    req.setValue(cookie, forHTTPHeaderField: "Cookie")
                }
            }
        }
        if let body, method == "POST" {
            req.httpBody = Data(body.utf8)
        }
        return req
    }

    public func executeDeclarative(
        plugin: OmniPluginManifest,
        url: String,
        platform: String,
        capability: String,
        contentId: String,
        timeoutSec: TimeInterval = 15,
        allowPrivate: Bool = false,
        httpOverride: HttpOverride? = nil
    ) async throws -> [String: Any]? {
        try plugin.assertAuthorized()
        guard let decl = plugin.declarative else { return nil }
        let mode = decl.mode.lowercased()
        let defaultExt = (decl.defaultExt ?? "mp4").isEmpty ? "mp4" : (decl.defaultExt ?? "mp4")

        if mode == "direct_url" {
            guard capability == "extractVideo" || capability == "extractAudio" else { return nil }
            let parsedURL = try assertPublicHttpURL(url, allowPrivate: allowPrivate)
            let ext = guessExt(parsedURL, fallback: defaultExt)
            let last = parsedURL.lastPathComponent.isEmpty ? "media" : parsedURL.lastPathComponent
            let prefix = plugin.config?["defaultTitlePrefix"]?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            let title = prefix.isEmpty ? last : "\(prefix) · \(last)"
            let isAudio = capability == "extractAudio" || ["mp3", "m4a", "flac", "opus", "wav", "ogg", "aac"].contains(ext)
            return [
                "kind": isAudio ? "audio" : "video",
                "title": String(title.prefix(240)),
                "author": plugin.name,
                "thumbnailUrl": "",
                "platform": platform.isEmpty ? "网络视频" : platform,
                "url": url,
                "pluginId": plugin.id,
                "formats": [[
                    "formatId": "plugin-\(plugin.id)-direct",
                    "qualityLabel": isAudio ? "直链音频" : "直链原画",
                    "ext": ext,
                    "url": url,
                    "hasAudio": ext != "gif",
                    "hasVideo": !isAudio,
                ]]
            ]
        }

        let reqUrlStr = renderTemplate(decl.requestUrl ?? "{url}", url: url, contentId: contentId, platform: platform)
        let method = (decl.method ?? "GET").uppercased()
        var headers: [String: String] = [:]
        for (k, v) in decl.headers ?? [:] {
            headers[k] = renderTemplate(v, url: url, contentId: contentId, platform: platform)
        }

        let (status, body) = try await brokerFetchAsync(
            plugin: plugin,
            rawUrl: reqUrlStr,
            site: platform,
            method: method,
            headers: headers,
            body: nil,
            timeout: timeoutSec,
            allowPrivate: allowPrivate,
            httpOverride: httpOverride
        )
        guard status < 400 else {
            throw OmniPlatform.error("PLUGIN_ERROR", "声明式插件请求失败 HTTP \(status)")
        }

        if mode == "http_json" {
            guard let data = body.data(using: .utf8),
                  let root = try? JSONSerialization.jsonObject(with: data) else {
                throw OmniPlatform.error("PLUGIN_ERROR", "声明式插件响应不是合法 JSON")
            }
            let title = String((getDotPath(root, decl.titlePath ?? "") as? String ?? url).prefix(240))
            let author = getDotPath(root, decl.authorPath ?? "") as? String ?? ""
            let thumb = getDotPath(root, decl.thumbnailPath ?? "") as? String ?? ""

            if capability == "extractImages" || capability == "extractProfile" {
                guard let arr = getDotPath(root, decl.imagesPath ?? "") as? [Any], !arr.isEmpty else { return nil }
                var resources: [[String: Any]] = []
                for (idx, item) in arr.prefix(200).enumerated() {
                    let src = (item as? [String: Any])?["url"] as? String ?? (item as? String) ?? ""
                    guard src.hasPrefix("http://") || src.hasPrefix("https://") else { continue }
                    let preview = (item as? [String: Any])?["previewUrl"] as? String ?? src
                    resources.append(["id": "p\(idx + 1)", "url": src, "previewUrl": preview, "watermark": "original"])
                }
                guard !resources.isEmpty else { return nil }
                return [
                    "kind": "images", "platform": platform.isEmpty ? "网络视频" : platform,
                    "url": url, "contentId": contentId.isEmpty ? "decl-\(Int(Date().timeIntervalSince1970))" : contentId,
                    "title": title, "author": author, "resources": resources, "pluginId": plugin.id
                ]
            }

            guard let media = getDotPath(root, decl.mediaUrlPath ?? "") as? String,
                  media.hasPrefix("http://") || media.hasPrefix("https://") else { return nil }
            let ext = URL(string: media).map { guessExt($0, fallback: defaultExt) } ?? defaultExt
            let isAudio = capability == "extractAudio" || ["mp3", "m4a", "flac", "opus", "wav", "ogg", "aac"].contains(ext)
            return [
                "kind": isAudio ? "audio" : "video", "title": title, "author": author, "thumbnailUrl": thumb,
                "platform": platform.isEmpty ? "网络视频" : platform, "url": url, "pluginId": plugin.id,
                "formats": [["formatId": "plugin-\(plugin.id)-json", "qualityLabel": isAudio ? "插件音频" : "插件解析", "ext": ext, "url": media, "hasAudio": ext != "gif", "hasVideo": !isAudio]]
            ]
        }

        // http_html（限制扫描窗口防 ReDoS）
        let scanBody = body.count > OmniPluginManifest.maxRegexScanChars
            ? String(body.prefix(OmniPluginManifest.maxRegexScanChars))
            : body
        let title = String((firstRegex(scanBody, decl.titleRegex ?? "").isEmpty ? url : firstRegex(scanBody, decl.titleRegex ?? "")).prefix(240))
        let author = firstRegex(scanBody, decl.authorRegex ?? "")
        let thumb = firstRegex(scanBody, decl.thumbnailRegex ?? "")

        if capability == "extractImages" || capability == "extractProfile" {
            let pat = decl.imageUrlRegex ?? ""
            guard !pat.isEmpty else { return nil }
            try OmniPluginManifest.assertSafeRegex(pat, fieldName: "declarative.imageUrlRegex")
            guard let re = try? NSRegularExpression(pattern: pat, options: .caseInsensitive) else { return nil }
            var seen = Set<String>()
            var resources: [[String: Any]] = []
            for m in re.matches(in: scanBody, range: NSRange(scanBody.startIndex..., in: scanBody)).prefix(200) {
                let r = m.numberOfRanges > 1 ? m.range(at: 1) : m.range(at: 0)
                guard let swRange = Range(r, in: scanBody) else { continue }
                let src = String(scanBody[swRange]).trimmingCharacters(in: .whitespacesAndNewlines)
                if (src.hasPrefix("http://") || src.hasPrefix("https://")) && seen.insert(src).inserted {
                    resources.append(["id": "p\(resources.count + 1)", "url": src, "previewUrl": src, "watermark": "original"])
                }
            }
            guard !resources.isEmpty else { return nil }
            return [
                "kind": "images", "platform": platform.isEmpty ? "网络视频" : platform,
                "url": url, "contentId": contentId.isEmpty ? "decl-\(Int(Date().timeIntervalSince1970))" : contentId,
                "title": title, "author": author, "resources": resources, "pluginId": plugin.id
            ]
        }

        let media = firstRegex(scanBody, decl.mediaUrlRegex ?? "")
        guard media.hasPrefix("http://") || media.hasPrefix("https://") else { return nil }
        let ext = URL(string: media).map { guessExt($0, fallback: defaultExt) } ?? defaultExt
        let isAudio = capability == "extractAudio" || ["mp3", "m4a", "flac", "opus", "wav", "ogg", "aac"].contains(ext)
        return [
            "kind": isAudio ? "audio" : "video", "title": title, "author": author, "thumbnailUrl": thumb,
            "platform": platform.isEmpty ? "网络视频" : platform, "url": url, "pluginId": plugin.id,
            "formats": [["formatId": "plugin-\(plugin.id)-html", "qualityLabel": isAudio ? "插件音频" : "插件解析", "ext": ext, "url": media, "hasAudio": ext != "gif", "hasVideo": !isAudio]]
        ]
    }

    /// 在受控 JavaScriptCore 中执行跨端 JS 插件（默认禁止 unverified_local 任意脚本）。
    public func executeJS(
        plugin: OmniPluginManifest,
        hook: String,
        url: String,
        platform: String,
        contentId: String,
        extraContext: [String: Any] = [:],
        timeoutSec: TimeInterval = 15,
        allowPrivate: Bool = false,
        httpOverride: HttpOverride? = nil
    ) async throws -> [String: Any]? {
        try plugin.assertAuthorized()
        let trust = (plugin.trustLevel ?? OmniPluginManifest.trustUnverifiedLocal).lowercased()
        let trustedForJSC = trust == OmniPluginManifest.trustBuiltin || trust == OmniPluginManifest.trustVerifiedOfficial
        if !trustedForJSC && !allowUntrustedLocalJS {
            throw OmniPlatform.error(
                "ACCESS_DENIED",
                "iOS 无法强制终止 JavaScriptCore 死循环，默认禁止运行未验证本地 JS 插件（\(plugin.id)）"
            )
        }
        guard let scriptBody = plugin.script, !scriptBody.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            throw OmniPlatform.error("PLUGIN_ERROR", "JS 插件 \(plugin.id) 缺少脚本内容")
        }
        let bootstrap = bootstrapReader()
        guard !bootstrap.isEmpty else {
            throw OmniPlatform.error("PLUGIN_ERROR", "缺少 omni_bridge_bootstrap.js 引导脚本")
        }

        let deadline = Date().addingTimeInterval(max(0.5, timeoutSec))
        return try await withCheckedThrowingContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                do {
                    guard let jsCtx = JSContext() else {
                        throw OmniPlatform.error("PLUGIN_ERROR", "无法初始化 JavaScriptCore")
                    }
                    var jsExceptionMessage: String?
                    jsCtx.exceptionHandler = { _, exc in
                        jsExceptionMessage = exc?.toString() ?? "JS exception"
                    }

                    var rpcCount = 0
                    let hostBridge: @convention(block) (String, String) -> String = { op, payloadJson in
                        rpcCount += 1
                        if rpcCount > Self.maxRpcCalls {
                            return "{\"ok\":false,\"code\":\"PLUGIN_ERROR\",\"error\":\"超过单次执行 RPC 上限\"}"
                        }
                        let remaining = deadline.timeIntervalSinceNow
                        if remaining <= 0 {
                            return "{\"ok\":false,\"code\":\"PLUGIN_ERROR\",\"error\":\"插件执行超时\"}"
                        }
                        return self.handleJSHostCall(
                            plugin: plugin,
                            op: op,
                            payloadJson: payloadJson,
                            platform: platform,
                            timeoutSec: remaining,
                            allowPrivate: allowPrivate,
                            httpOverride: httpOverride
                        )
                    }
                    jsCtx.setObject(hostBridge, forKeyedSubscript: "__omni_host_call" as NSString)
                    jsCtx.evaluateScript("var module = { exports: {} }; var exports = module.exports;")
                    jsCtx.evaluateScript(bootstrap)
                    jsCtx.evaluateScript(scriptBody)
                    jsCtx.evaluateScript("if (typeof OmniPlugin !== 'undefined' && OmniPlugin) { globalThis.OmniPlugin = OmniPlugin; }")

                    if let ex = jsExceptionMessage {
                        throw OmniPlatform.error("PLUGIN_ERROR", "JS 插件加载失败: \(ex)")
                    }

                    var ctxObj: [String: Any] = [
                        "url": url,
                        "platform": platform,
                        "contentId": contentId,
                        "capability": hook,
                        "host": "ios",
                        "config": (plugin.config ?? [:]).mapValues(\.anyValue),
                    ]
                    for (k, v) in extraContext {
                        ctxObj[k] = v
                    }
                    let ctxData = try JSONSerialization.data(withJSONObject: ctxObj)
                    let ctxStr = String(data: ctxData, encoding: .utf8) ?? "{}"

                    guard let invoker = jsCtx.objectForKeyedSubscript("__omni_invoke_plugin"),
                          let raw = invoker.call(withArguments: [hook, ctxStr])?.toString() else {
                        if let ex = jsExceptionMessage {
                            throw OmniPlatform.error("PLUGIN_ERROR", "JS 插件执行异常: \(ex)")
                        }
                        continuation.resume(returning: nil)
                        return
                    }
                    if let ex = jsExceptionMessage {
                        throw OmniPlatform.error("PLUGIN_ERROR", "JS 插件执行异常: \(ex)")
                    }

                    guard let resData = raw.data(using: .utf8),
                          let envelope = (try? JSONSerialization.jsonObject(with: resData)) as? [String: Any] else {
                        continuation.resume(returning: nil)
                        return
                    }
                    if (envelope["skipped"] as? Bool) == true {
                        continuation.resume(returning: nil)
                        return
                    }
                    continuation.resume(returning: envelope["result"] as? [String: Any])
                } catch {
                    continuation.resume(throwing: error)
                }
            }
        }
    }

    private func handleJSHostCall(
        plugin: OmniPluginManifest,
        op: String,
        payloadJson: String,
        platform: String,
        timeoutSec: TimeInterval,
        allowPrivate: Bool,
        httpOverride: HttpOverride?
    ) -> String {
        let payload = (payloadJson.data(using: .utf8).flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] }) ?? [:]

        func encode(_ obj: [String: Any]) -> String {
            guard let data = try? JSONSerialization.data(withJSONObject: obj),
                  let str = String(data: data, encoding: .utf8) else {
                return "{\"ok\":false,\"error\":\"encode failed\"}"
            }
            return str
        }

        do {
            switch op {
            case "http.request":
                let rawUrl = payload["url"] as? String ?? ""
                let method = (payload["method"] as? String ?? "GET").uppercased()
                guard ["GET", "POST", "HEAD"].contains(method) else {
                    return encode(["ok": false, "code": "INVALID_INPUT", "error": "不支持的 HTTP 方法: \(method)"])
                }
                let headers = payload["headers"] as? [String: String] ?? [:]
                let body = payload["body"] as? String
                let (status, finalUrl, respHeaders, text) = try brokerFetchSync(
                    plugin: plugin,
                    rawUrl: rawUrl,
                    site: platform,
                    method: method,
                    headers: headers,
                    body: body,
                    timeout: timeoutSec,
                    allowPrivate: allowPrivate,
                    httpOverride: httpOverride
                )
                return encode(["ok": true, "data": ["status": status, "url": finalUrl, "headers": respHeaders, "body": text]])

            case "url.parse":
                let comps = URLComponents(string: payload["url"] as? String ?? "")
                var queryMap: [String: String] = [:]
                for item in comps?.queryItems ?? [] { queryMap[item.name] = item.value ?? "" }
                return encode(["ok": true, "data": [
                    "scheme": comps?.scheme ?? "",
                    "host": comps?.host ?? "",
                    "path": comps?.path ?? "",
                    "query": queryMap,
                    "fragment": comps?.fragment ?? "",
                ]])

            case "crypto.sha256":
                let text = payload["text"] as? String ?? ""
                let hex = SHA256.hash(data: Data(text.utf8)).map { String(format: "%02x", $0) }.joined()
                return encode(["ok": true, "data": hex])

            case "crypto.md5":
                let text = payload["text"] as? String ?? ""
                let hex = Insecure.MD5.hash(data: Data(text.utf8)).map { String(format: "%02x", $0) }.joined()
                return encode(["ok": true, "data": hex])

            case "log":
                return encode(["ok": true, "data": true])

            default:
                return encode(["ok": false, "code": "INVALID_INPUT", "error": "未知宿主操作: \(op)"])
            }
        } catch {
            let msg = error.localizedDescription
            let errCode = msg.contains("ACCESS_DENIED") ? "ACCESS_DENIED" : "PLUGIN_ERROR"
            return encode(["ok": false, "code": errCode, "error": msg])
        }
    }

    private func brokerFetchAsync(
        plugin: OmniPluginManifest,
        rawUrl: String,
        site: String,
        method: String,
        headers: [String: String],
        body: String?,
        timeout: TimeInterval,
        allowPrivate: Bool,
        httpOverride: HttpOverride?
    ) async throws -> (Int, String) {
        let deadline = Date().addingTimeInterval(max(0.5, timeout))
        var currentUrlStr = rawUrl
        var currentMethod = method
        var currentBody = body

        for hop in 0...Self.maxRedirectHops {
            try Task.checkCancellation()
            let rem = deadline.timeIntervalSinceNow
            guard rem > 0 else {
                throw OmniPlatform.error("PLUGIN_ERROR", "插件网络请求超时")
            }
            let currentURL = try assertPublicHttpURL(currentUrlStr, allowPrivate: allowPrivate)
            let allowSession = try validateNetworkPermission(plugin: plugin, targetURL: currentURL)
            var req = buildBrokerRequest(
                url: currentURL,
                method: currentMethod,
                headers: headers,
                body: currentBody,
                site: site,
                allowSessionCookies: allowSession
            )
            req.timeoutInterval = rem

            if let override = httpOverride {
                var cleanHeaders: [String: String] = [:]
                for (k, v) in req.allHTTPHeaderFields ?? [:] { cleanHeaders[k] = v }
                let (status, text) = override(currentURL.absoluteString, currentMethod, cleanHeaders, currentBody)
                guard text.utf8.count <= Self.maxResponseBytes else {
                    throw OmniPlatform.error("PLUGIN_ERROR", "插件响应体超过 4MB 限制")
                }
                return (status, text)
            }

            let session = try getSharedAsyncSession()
            let (asyncBytes, resp) = try await session.bytes(for: req)
            guard let http = resp as? HTTPURLResponse else {
                throw OmniPlatform.error("NETWORK_ERROR", "没有有效的网络响应")
            }
            if [301, 302, 303, 307, 308].contains(http.statusCode),
               let loc = http.value(forHTTPHeaderField: "Location"),
               !loc.isEmpty,
               let nextURL = URL(string: loc, relativeTo: currentURL)?.absoluteURL {
                if hop >= Self.maxRedirectHops {
                    throw OmniPlatform.error("PLUGIN_ERROR", "插件重定向超过 \(Self.maxRedirectHops) 跳上限")
                }
                currentUrlStr = nextURL.absoluteString
                if http.statusCode == 303 || ([301, 302].contains(http.statusCode) && currentMethod == "POST") {
                    currentMethod = "GET"
                    currentBody = nil
                }
                continue
            }
            if http.expectedContentLength > Int64(Self.maxResponseBytes) {
                throw OmniPlatform.error("PLUGIN_ERROR", "插件响应体超过 4MB 限制")
            }
            var data = Data()
            data.reserveCapacity(min(Int(max(0, http.expectedContentLength)), 65536))
            var checkCounter = 0
            for try await byte in asyncBytes {
                data.append(byte)
                if data.count > Self.maxResponseBytes {
                    throw OmniPlatform.error("PLUGIN_ERROR", "插件响应体超过 4MB 限制")
                }
                checkCounter += 1
                if (checkCounter & 4095) == 0 {
                    try Task.checkCancellation()
                    if deadline.timeIntervalSinceNow <= 0 {
                        throw OmniPlatform.error("PLUGIN_ERROR", "插件网络请求超时")
                    }
                }
            }
            return (http.statusCode, String(data: data, encoding: .utf8) ?? "")
        }
        throw OmniPlatform.error("PLUGIN_ERROR", "插件重定向超过 \(Self.maxRedirectHops) 跳上限")
    }

    private func brokerFetchSync(
        plugin: OmniPluginManifest,
        rawUrl: String,
        site: String,
        method: String,
        headers: [String: String],
        body: String?,
        timeout: TimeInterval,
        allowPrivate: Bool,
        httpOverride: HttpOverride?
    ) throws -> (Int, String, [String: String], String) {
        let deadline = Date().addingTimeInterval(max(0.2, timeout))
        var currentUrlStr = rawUrl
        var currentMethod = method
        var currentBody = body

        for hop in 0...Self.maxRedirectHops {
            let rem = deadline.timeIntervalSinceNow
            guard rem > 0 else {
                throw OmniPlatform.error("PLUGIN_ERROR", "插件网络请求超时")
            }
            let currentURL = try assertPublicHttpURL(currentUrlStr, allowPrivate: allowPrivate)
            let allowSession = try validateNetworkPermission(plugin: plugin, targetURL: currentURL)
            var req = buildBrokerRequest(
                url: currentURL,
                method: currentMethod,
                headers: headers,
                body: currentBody,
                site: site,
                allowSessionCookies: allowSession
            )
            req.timeoutInterval = rem

            if let override = httpOverride {
                let (status, text) = override(currentURL.absoluteString, currentMethod, req.allHTTPHeaderFields ?? [:], currentBody)
                guard text.utf8.count <= Self.maxResponseBytes else {
                    throw OmniPlatform.error("PLUGIN_ERROR", "插件响应体超过 4MB 限制")
                }
                return (status, currentURL.absoluteString, [:], text)
            }

            let config = try OmniNetwork.configuration()
            config.httpCookieStorage = nil
            config.httpShouldSetCookies = false
            config.timeoutIntervalForRequest = rem
            config.timeoutIntervalForResource = rem
            let delegate = BrokerSyncStreamDelegate(maxBytes: Self.maxResponseBytes)
            let session = URLSession(configuration: config, delegate: delegate, delegateQueue: nil)
            defer { session.finishTasksAndInvalidate() }
            let task = session.dataTask(with: req)
            task.resume()
            let (http, data) = try delegate.wait(task: task, timeout: rem)

            if [301, 302, 303, 307, 308].contains(http.statusCode),
               let loc = http.value(forHTTPHeaderField: "Location"),
               !loc.isEmpty,
               let nextURL = URL(string: loc, relativeTo: currentURL)?.absoluteURL {
                if hop >= Self.maxRedirectHops {
                    throw OmniPlatform.error("PLUGIN_ERROR", "插件重定向超过 \(Self.maxRedirectHops) 跳上限")
                }
                currentUrlStr = nextURL.absoluteString
                if http.statusCode == 303 || ([301, 302].contains(http.statusCode) && currentMethod == "POST") {
                    currentMethod = "GET"
                    currentBody = nil
                }
                continue
            }

            var safeHeaders: [String: String] = [:]
            for (k, v) in http.allHeaderFields {
                let lk = String(describing: k).lowercased()
                if lk != "set-cookie" && lk != "set-cookie2" { safeHeaders[lk] = String(describing: v) }
            }
            return (http.statusCode, currentURL.absoluteString, safeHeaders, String(data: data, encoding: .utf8) ?? "")
        }
        throw OmniPlatform.error("PLUGIN_ERROR", "插件重定向超过 \(Self.maxRedirectHops) 跳上限")
    }

    public func toVideoMetadata(_ dict: [String: Any], fallbackUrl: String, fallbackSite: String, pluginId: String) -> VideoMetadata? {
        guard let rows = dict["formats"] as? [[String: Any]], !rows.isEmpty else { return nil }
        let resolvedUrl = (dict["url"] as? String)?.isEmpty == false ? (dict["url"] as! String) : fallbackUrl
        let resolvedSite = (dict["platform"] as? String)?.isEmpty == false ? (dict["platform"] as! String) : fallbackSite
        let mediaId = (dict["mediaId"] as? String)?.isEmpty == false ? (dict["mediaId"] as! String) : "plugin:\(pluginId)"
        let providerId = (dict["providerId"] as? String)?.isEmpty == false ? (dict["providerId"] as! String) : "plugin:\(pluginId)"
        let durationMs: Int64
        if let ms = dict["durationMs"] as? Int64 { durationMs = ms }
        else if let ms = dict["durationMs"] as? Int { durationMs = Int64(ms) }
        else if let sec = dict["duration"] as? Double { durationMs = Int64(sec * 1000.0) }
        else if let sec = dict["duration"] as? Int { durationMs = Int64(sec) * 1000 }
        else { durationMs = 0 }
        let durationText = (dict["durationText"] as? String)?.isEmpty == false
            ? (dict["durationText"] as! String)
            : OmniSourceRefStore.formatDurationText(durationMs)

        var videoOptions: [FormatOption] = []
        var audioOptions: [FormatOption] = []
        for (idx, f) in rows.enumerated() {
            let streamUrl = (f["url"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            let existingRef = (f["sourceRef"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            guard !streamUrl.isEmpty || !existingRef.isEmpty else { continue }
            let opaqueId = OmniSourceRefStore.sanitizeOpaqueFormatId(
                (f["formatId"] as? String) ?? (f["format_id"] as? String),
                prefix: "plugin-\(pluginId)",
                index: idx
            )
            let width = NativeMediaParser.number(f["width"])
            let height = NativeMediaParser.number(f["height"])
            let fps = NativeMediaParser.number(f["fps"])
            let rawContainer = (f["container"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            let rawExt = (f["ext"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            let ext = !rawContainer.isEmpty ? rawContainer : (!rawExt.isEmpty ? rawExt : "mp4")
            let hasVideo = (f["hasVideo"] as? Bool) ?? true
            let hasAudio = (f["hasAudio"] as? Bool) ?? true
            let isVideoOnly = ((f["isVideoOnly"] as? Bool) == true) || (hasVideo && !hasAudio)
            let isAudioOnly = ((f["isAudioOnly"] as? Bool) == true) || (hasAudio && !hasVideo)
            let sizeBytes: Int64? = (f["sizeBytes"] as? Int64)
                ?? (f["sizeBytes"] as? Int).map { Int64($0) }
                ?? (f["filesizeBytes"] as? Int64)
                ?? (f["filesizeBytes"] as? Int).map { Int64($0) }
            let headers = (f["httpHeaders"] as? [String: String]) ?? [:]
            let sref: String
            if !existingRef.isEmpty && sourceRefs.resolve(existingRef) != nil {
                sref = existingRef
            } else {
                sref = sourceRefs.register(
                    providerId: providerId,
                    mediaId: mediaId,
                    platform: resolvedSite,
                    originalUrl: resolvedUrl,
                    formatId: opaqueId,
                    mediaUrl: streamUrl,
                    headers: headers,
                    container: ext,
                    width: width,
                    height: height,
                    fps: fps,
                    hasVideo: !isAudioOnly,
                    hasAudio: !isVideoOnly,
                    sizeBytes: sizeBytes
                )
            }
            let label = (f["qualityLabel"] as? String)?.isEmpty == false
                ? (f["qualityLabel"] as! String)
                : (height > 0 ? "\(height)p" : (isAudioOnly ? "音频" : "默认"))
            let uiSafeUrl: String? = (!streamUrl.isEmpty && !OmniSourceRefStore.isSensitiveMediaURL(streamUrl)) ? streamUrl : nil
            let opt = FormatOption(
                formatId: opaqueId,
                resolutionLabel: label,
                ext: ext,
                width: width,
                height: height,
                fps: fps,
                approximateSize: OmniSourceRefStore.formatSizeText(sizeBytes),
                note: (f["note"] as? String)?.isEmpty == false ? (f["note"] as! String) : "插件: \(pluginId)",
                isAudioOnly: isAudioOnly,
                isVideoOnly: isVideoOnly,
                sizeBytes: sizeBytes,
                sourceRef: sref,
                sourceUrl: uiSafeUrl,
                sourceHeaders: nil,
                vcodec: f["vcodec"] as? String,
                acodec: f["acodec"] as? String,
                dynamicRange: f["dynamicRange"] as? String,
                bitrateKbps: (f["bitrateKbps"] as? Double) ?? (f["videoBitrateKbps"] as? Double)
            )
            if isAudioOnly { audioOptions.append(opt) } else { videoOptions.append(opt) }
        }
        guard !videoOptions.isEmpty || !audioOptions.isEmpty else { return nil }
        var meta = VideoMetadata(
            url: resolvedUrl,
            title: (dict["title"] as? String)?.isEmpty == false ? (dict["title"] as! String) : fallbackUrl,
            author: dict["author"] as? String ?? "",
            durationText: durationText,
            thumbnailUrl: dict["thumbnailUrl"] as? String ?? "",
            siteName: resolvedSite,
            isGif: (dict["isGif"] as? Bool) == true || (!videoOptions.isEmpty && videoOptions.allSatisfy { $0.ext.lowercased() == "gif" }),
            availableVideoFormats: videoOptions,
            availableAudioFormats: audioOptions,
            mediaId: mediaId,
            expectedDurationMs: durationMs > 0 ? durationMs : nil
        )
        meta.providerId = providerId
        return meta
    }

    func toImagePost(_ dict: [String: Any], fallbackUrl: String, fallbackSite: String, pluginId: String) -> ImagePost? {
        guard let rows = dict["resources"] as? [[String: Any]], !rows.isEmpty else { return nil }
        let resources: [PostImageResource] = rows.enumerated().compactMap { idx, row in
            guard let src = row["url"] as? String, !src.isEmpty else { return nil }
            return PostImageResource(
                id: (row["id"] as? String) ?? "p\(idx + 1)",
                url: src,
                width: NativeMediaParser.number(row["width"]),
                height: NativeMediaParser.number(row["height"]),
                previewUrl: row["previewUrl"] as? String ?? src
            )
        }
        guard !resources.isEmpty else { return nil }
        return ImagePost(
            url: (dict["url"] as? String)?.isEmpty == false ? (dict["url"] as! String) : fallbackUrl,
            platform: (dict["platform"] as? String)?.isEmpty == false ? (dict["platform"] as! String) : fallbackSite,
            contentId: (dict["contentId"] as? String)?.isEmpty == false ? (dict["contentId"] as! String) : "plugin-\(pluginId)",
            title: (dict["title"] as? String)?.isEmpty == false ? (dict["title"] as! String) : fallbackUrl,
            author: dict["author"] as? String ?? "",
            resources: resources
        )
    }

    private func renderTemplate(_ tpl: String, url: String, contentId: String, platform: String) -> String {
        let encoded = url.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? url
        return tpl
            .replacingOccurrences(of: "{url}", with: url)
            .replacingOccurrences(of: "{encodedUrl}", with: encoded)
            .replacingOccurrences(of: "{contentId}", with: contentId)
            .replacingOccurrences(of: "{platform}", with: platform)
    }

    private func getDotPath(_ root: Any, _ path: String) -> Any? {
        guard !path.isEmpty else { return nil }
        var cur: Any = root
        for part in path.split(separator: ".") {
            let key = String(part)
            if let dict = cur as? [String: Any], let next = dict[key] {
                cur = next
            } else if let arr = cur as? [Any], let idx = Int(key), arr.indices.contains(idx) {
                cur = arr[idx]
            } else {
                return nil
            }
        }
        return cur
    }

    private func firstRegex(_ text: String, _ pattern: String) -> String {
        guard !pattern.isEmpty,
              (try? OmniPluginManifest.assertSafeRegex(pattern, fieldName: "declarative.regex")) != nil,
              let re = try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive, .dotMatchesLineSeparators]),
              let m = re.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)) else {
            return ""
        }
        let r = m.numberOfRanges > 1 ? m.range(at: 1) : m.range(at: 0)
        guard let sw = Range(r, in: text) else { return "" }
        return String(text[sw]).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private func guessExt(_ url: URL, fallback: String) -> String {
        let ext = url.pathExtension.lowercased()
        let known: Set<String> = ["m3u8", "webm", "mp4", "mov", "m4v", "gif", "mp3", "m4a", "flac", "opus"]
        return known.contains(ext) ? ext : fallback
    }
}
