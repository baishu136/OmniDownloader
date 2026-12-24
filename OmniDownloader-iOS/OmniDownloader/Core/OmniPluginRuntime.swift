import Foundation
import JavaScriptCore
import CryptoKit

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

/// iOS 声明式 JSON 提取器 + 系统内置 JavaScriptCore (JSContext) 跨端 JS 插件运行时。
/// 零子进程、零 JIT、零额外二进制包体，完整兼容 Windows / Android 同源插件脚本。
public final class OmniPluginRuntime {
    public typealias HttpOverride = (_ url: String, _ method: String, _ headers: [String: String], _ body: String?) -> (Int, String)

    private static let maxResponseBytes = 4 * 1024 * 1024
    private let bootstrapReader: () -> String

    public init(bootstrapReader: @escaping () -> String) {
        self.bootstrapReader = bootstrapReader
    }

    public static func makeDefault() -> OmniPluginRuntime {
        OmniPluginRuntime {
            if let data = OmniCoreSpecs.loadBundledResource(
                subpath: "OmniCore/scripts/omni_bridge_bootstrap.js",
                fallbackName: "omni_bridge_bootstrap.js"
            ), let text = String(data: data, encoding: .utf8) {
                return text
            }
            return ""
        }
    }

    public func assertPublicHttpURL(_ rawUrl: String, allowPrivate: Bool = false) throws -> URL {
        let trimmed = rawUrl.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let url = URL(string: trimmed),
              let scheme = url.scheme?.lowercased(), ["http", "https"].contains(scheme),
              let host = url.host?.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: ".")),
              !host.isEmpty else {
            throw OmniPlatform.error("INVALID_INPUT", "仅支持有效的 HTTP/HTTPS 链接")
        }
        if allowPrivate { return url }
        if host == "localhost" || host == "localhost.localdomain" || host.hasSuffix(".local") ||
            host == "127.0.0.1" || host == "::1" || host == "0.0.0.0" ||
            host.hasPrefix("10.") || host.hasPrefix("192.168.") || host.hasPrefix("169.254.") {
            throw OmniPlatform.error("ACCESS_DENIED", "插件禁止访问本地或内网地址")
        }
        if host.hasPrefix("172.") {
            let parts = host.split(separator: ".")
            if parts.count >= 2, let second = Int(parts[1]), (16...31).contains(second) {
                throw OmniPlatform.error("ACCESS_DENIED", "插件禁止访问私网 IP")
            }
        }
        return url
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
        guard let decl = plugin.declarative else { return nil }
        let mode = decl.mode.lowercased()
        let defaultExt = (decl.defaultExt ?? "mp4").isEmpty ? "mp4" : (decl.defaultExt ?? "mp4")

        if mode == "direct_url" {
            guard capability == "extractVideo" else { return nil }
            let parsedURL = try assertPublicHttpURL(url, allowPrivate: allowPrivate)
            let ext = guessExt(parsedURL, fallback: defaultExt)
            let last = parsedURL.lastPathComponent.isEmpty ? "media" : parsedURL.lastPathComponent
            let prefix = plugin.config?["defaultTitlePrefix"]?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            let title = prefix.isEmpty ? last : "\(prefix) · \(last)"
            return [
                "kind": "video",
                "title": String(title.prefix(240)),
                "author": plugin.name,
                "thumbnailUrl": "",
                "platform": platform.isEmpty ? "网络视频" : platform,
                "url": url,
                "pluginId": plugin.id,
                "formats": [[
                    "formatId": "plugin-\(plugin.id)-direct",
                    "qualityLabel": "直链原画",
                    "ext": ext,
                    "url": url,
                    "hasAudio": ext != "gif",
                    "hasVideo": true,
                ]]
            ]
        }

        let reqUrlStr = renderTemplate(decl.requestUrl ?? "{url}", url: url, contentId: contentId, platform: platform)
        let reqURL = try assertPublicHttpURL(reqUrlStr, allowPrivate: allowPrivate)
        let method = (decl.method ?? "GET").uppercased()
        var headers: [String: String] = [:]
        for (k, v) in decl.headers ?? [:] {
            headers[k] = renderTemplate(v, url: url, contentId: contentId, platform: platform)
        }

        let (status, body): (Int, String)
        if let override = httpOverride {
            (status, body) = override(reqURL.absoluteString, method, headers, nil)
        } else {
            (status, body) = try await fetchText(url: reqURL, site: platform, method: method, headers: headers, body: nil, timeout: timeoutSec)
        }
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

            if capability == "extractImages" {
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
            return [
                "kind": "video", "title": title, "author": author, "thumbnailUrl": thumb,
                "platform": platform.isEmpty ? "网络视频" : platform, "url": url, "pluginId": plugin.id,
                "formats": [["formatId": "plugin-\(plugin.id)-json", "qualityLabel": "插件解析", "ext": ext, "url": media, "hasAudio": true, "hasVideo": true]]
            ]
        }

        // http_html
        let title = String((firstRegex(body, decl.titleRegex ?? "").isEmpty ? url : firstRegex(body, decl.titleRegex ?? "")).prefix(240))
        let author = firstRegex(body, decl.authorRegex ?? "")
        let thumb = firstRegex(body, decl.thumbnailRegex ?? "")

        if capability == "extractImages" {
            let pat = decl.imageUrlRegex ?? ""
            guard !pat.isEmpty, let re = try? NSRegularExpression(pattern: pat, options: .caseInsensitive) else { return nil }
            var seen = Set<String>()
            var resources: [[String: Any]] = []
            for m in re.matches(in: body, range: NSRange(body.startIndex..., in: body)).prefix(200) {
                let r = m.numberOfRanges > 1 ? m.range(at: 1) : m.range(at: 0)
                guard let swRange = Range(r, in: body) else { continue }
                let src = String(body[swRange]).trimmingCharacters(in: .whitespacesAndNewlines)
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

        let media = firstRegex(body, decl.mediaUrlRegex ?? "")
        guard media.hasPrefix("http://") || media.hasPrefix("https://") else { return nil }
        let ext = URL(string: media).map { guessExt($0, fallback: defaultExt) } ?? defaultExt
        return [
            "kind": "video", "title": title, "author": author, "thumbnailUrl": thumb,
            "platform": platform.isEmpty ? "网络视频" : platform, "url": url, "pluginId": plugin.id,
            "formats": [["formatId": "plugin-\(plugin.id)-html", "qualityLabel": "插件解析", "ext": ext, "url": media, "hasAudio": true, "hasVideo": true]]
        ]
    }

    /// 在系统内置 JavaScriptCore 中执行跨端 JS 插件（零子进程、零额外依赖）。
    public func executeJS(
        plugin: OmniPluginManifest,
        hook: String,
        url: String,
        platform: String,
        contentId: String,
        timeoutSec: TimeInterval = 15,
        allowPrivate: Bool = false,
        httpOverride: HttpOverride? = nil
    ) async throws -> [String: Any]? {
        guard let scriptBody = plugin.script, !scriptBody.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            throw OmniPlatform.error("PLUGIN_ERROR", "JS 插件 \(plugin.id) 缺少脚本内容")
        }
        let bootstrap = bootstrapReader()
        guard !bootstrap.isEmpty else {
            throw OmniPlatform.error("PLUGIN_ERROR", "缺少 omni_bridge_bootstrap.js 引导脚本")
        }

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

                    let hostBridge: @convention(block) (String, String) -> String = { op, payloadJson in
                        self.handleJSHostCall(
                            op: op,
                            payloadJson: payloadJson,
                            platform: platform,
                            timeoutSec: timeoutSec,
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

                    let ctxObj: [String: Any] = [
                        "url": url,
                        "platform": platform,
                        "contentId": contentId,
                        "capability": hook,
                        "host": "ios",
                        "config": (plugin.config ?? [:]).mapValues(\.anyValue),
                    ]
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
                let reqURL = try assertPublicHttpURL(rawUrl, allowPrivate: allowPrivate)
                let method = (payload["method"] as? String ?? "GET").uppercased()
                guard ["GET", "POST", "HEAD"].contains(method) else {
                    return encode(["ok": false, "code": "INVALID_INPUT", "error": "不支持的 HTTP 方法: \(method)"])
                }
                let headers = payload["headers"] as? [String: String] ?? [:]
                let body = payload["body"] as? String
                if let override = httpOverride {
                    let (status, text) = override(reqURL.absoluteString, method, headers, body)
                    return encode(["ok": true, "data": ["status": status, "url": reqURL.absoluteString, "headers": [:], "body": text]])
                }
                let (status, text) = try fetchTextSync(url: reqURL, site: platform, method: method, headers: headers, body: body, timeout: timeoutSec)
                return encode(["ok": true, "data": ["status": status, "url": reqURL.absoluteString, "headers": [:], "body": text]])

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
            return encode(["ok": false, "code": "PLUGIN_ERROR", "error": error.localizedDescription])
        }
    }

    private func fetchText(url: URL, site: String, method: String, headers: [String: String], body: String?, timeout: TimeInterval) async throws -> (Int, String) {
        let config = try OmniNetwork.configuration()
        config.timeoutIntervalForRequest = timeout
        config.timeoutIntervalForResource = timeout
        let session = URLSession(configuration: config)
        defer { session.finishTasksAndInvalidate() }
        var req = OmniNetwork.request(url, site: site, headers: headers)
        req.httpMethod = method
        if let body, method == "POST" { req.httpBody = Data(body.utf8) }
        let (data, resp) = try await session.data(for: req)
        guard data.count <= Self.maxResponseBytes else {
            throw OmniPlatform.error("PLUGIN_ERROR", "插件响应体超过 4MB 限制")
        }
        let status = (resp as? HTTPURLResponse)?.statusCode ?? 0
        return (status, String(data: data, encoding: .utf8) ?? "")
    }

    private func fetchTextSync(url: URL, site: String, method: String, headers: [String: String], body: String?, timeout: TimeInterval) throws -> (Int, String) {
        let config = try OmniNetwork.configuration()
        config.timeoutIntervalForRequest = timeout
        config.timeoutIntervalForResource = timeout
        let session = URLSession(configuration: config)
        defer { session.finishTasksAndInvalidate() }
        var req = OmniNetwork.request(url, site: site, headers: headers)
        req.httpMethod = method
        if let body, method == "POST" { req.httpBody = Data(body.utf8) }
        let sem = DispatchSemaphore(value: 0)
        var out: Result<(Int, String), Error> = .failure(OmniPlatform.error("NETWORK_ERROR", "请求超时"))
        session.dataTask(with: req) { data, resp, err in
            defer { sem.signal() }
            if let err { out = .failure(err); return }
            let raw = data ?? Data()
            if raw.count > Self.maxResponseBytes {
                out = .failure(OmniPlatform.error("PLUGIN_ERROR", "插件响应体超过 4MB 限制"))
                return
            }
            let status = (resp as? HTTPURLResponse)?.statusCode ?? 0
            out = .success((status, String(data: raw, encoding: .utf8) ?? ""))
        }.resume()
        _ = sem.wait(timeout: .now() + timeout)
        return try out.get()
    }

    public func toVideoMetadata(_ dict: [String: Any], fallbackUrl: String, fallbackSite: String, pluginId: String) -> VideoMetadata? {
        guard let rows = dict["formats"] as? [[String: Any]], !rows.isEmpty else { return nil }
        let options: [FormatOption] = rows.enumerated().compactMap { idx, f in
            guard let streamUrl = f["url"] as? String, !streamUrl.isEmpty else { return nil }
            let label = (f["qualityLabel"] as? String)?.isEmpty == false ? (f["qualityLabel"] as! String) : "默认"
            let ext = (f["ext"] as? String)?.isEmpty == false ? (f["ext"] as! String) : "mp4"
            let headers = f["httpHeaders"] as? [String: String]
            return FormatOption(
                formatId: (f["formatId"] as? String) ?? "plugin-\(pluginId)-\(idx)",
                resolutionLabel: label,
                ext: ext,
                width: NativeMediaParser.number(f["width"]),
                height: NativeMediaParser.number(f["height"]),
                fps: NativeMediaParser.number(f["fps"]),
                note: "插件: \(pluginId)",
                sourceUrl: streamUrl,
                sourceHeaders: headers
            )
        }
        guard !options.isEmpty else { return nil }
        return VideoMetadata(
            url: (dict["url"] as? String)?.isEmpty == false ? (dict["url"] as! String) : fallbackUrl,
            title: (dict["title"] as? String)?.isEmpty == false ? (dict["title"] as! String) : fallbackUrl,
            author: dict["author"] as? String ?? "",
            thumbnailUrl: dict["thumbnailUrl"] as? String ?? "",
            siteName: (dict["platform"] as? String)?.isEmpty == false ? (dict["platform"] as! String) : fallbackSite,
            isGif: (dict["isGif"] as? Bool) == true || options.allSatisfy { $0.ext.lowercased() == "gif" },
            availableVideoFormats: options,
            mediaId: "plugin:\(pluginId)"
        )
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
