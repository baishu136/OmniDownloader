import Foundation

/// 链接嗅探与重定向解析工具
public class UrlSniffer {
    
    private static let urlPattern = #"https?://(?:(?!(?<!=)https?://)[^\s<>"'“”‘’，。；、（）【】！？「」『』])+"#
    private static let urlRegex = try! NSRegularExpression(pattern: urlPattern, options: .caseInsensitive)
    private static let batchRegex = try! NSRegularExpression(
        pattern: urlPattern + #"|(?<![A-Za-z0-9])(?:BV[0-9A-Za-z]{10}|av[0-9]+)(?![A-Za-z0-9])"#,
        options: .caseInsensitive
    )

    private static func shareText(_ text: String) -> String {
        text.replacingOccurrences(of: "\u{200B}", with: "")
            .replacingOccurrences(of: "\u{FEFF}", with: "")
            .replacingOccurrences(of: #"\/"#, with: "/")
            .replacingOccurrences(of: #"\://"#, with: "://")
    }

    private static func cleanShare(_ raw: String) -> String? {
        var value = raw
        while let last = value.last, ",;!?".contains(last) { value.removeLast() }
        if let last = value.last, ")]}".contains(last) {
            var excess: [Character: Int] = [")": 0, "]": 0, "}": 0]
            let pairs: [Character: Character] = ["(": ")", "[": "]", "{": "}"]
            for character in value {
                if let closing = pairs[character] { excess[closing, default: 0] -= 1 }
                else if excess[character] != nil { excess[character, default: 0] += 1 }
            }
            while let tail = value.last {
                if excess[tail, default: 0] > 0 { excess[tail, default: 0] -= 1 }
                else if !",;!?".contains(tail) { break }
                value.removeLast()
            }
        }
        if value.lowercased().hasPrefix("bv") { return "https://www.bilibili.com/video/BV" + String(value.dropFirst(2)) }
        if value.lowercased().hasPrefix("av") { return "https://www.bilibili.com/video/" + value.lowercased() }
        if let separator = value.range(of: "://") {
            value = value[..<separator.lowerBound].lowercased() + String(value[separator.lowerBound...])
        }
        guard let parts = httpComponents(value) else { return nil }
        return xhsTarget(value, components: parts) ?? value
    }

    // URLComponents decodes the wrapper once without interpreting '+' as a space.
    private static func xhsTarget(_ value: String, components: URLComponents? = nil) -> String? {
        guard let parts = components ?? httpComponents(value), parts.path == "/login" || parts.path == "/signin",
              OmniPlatform.detect(value) == "小红书",
              let raw = parts.queryItems?.first(where: { ["redirectPath", "redirect_path", "redirect_uri"].contains($0.name) })?.value
        else { return nil }
        let target = raw.hasPrefix("/") && !raw.hasPrefix("//") ? "https://www.xiaohongshu.com" + raw : raw
        guard let content = httpComponents(target), OmniPlatform.detect(target) == "小红书",
              content.path.range(of: #"^/(?:explore|discovery/item|item)/[a-zA-Z0-9]+/?$"#, options: .regularExpression) != nil
        else { return nil }
        return target
    }

    static func batchLinks(from text: String, limit: Int = .max) -> [String] {
        guard limit > 0 else { return [] }
        let input = shareText(text)
        let source = input as NSString
        var seen = Set<String>()
        var links = [String]()
        batchRegex.enumerateMatches(in: input, range: NSRange(location: 0, length: source.length)) { match, _, stop in
            if Task.isCancelled { stop.pointee = true; return }
            guard let match, let link = cleanShare(source.substring(with: match.range)),
                  NativeMediaParser.safeURL(link), seen.insert(link).inserted else { return }
            links.append(link)
            if links.count == limit { stop.pointee = true }
        }
        return links
    }

    public static func extractFirstUrl(from text: String) -> String? {
        let input = shareText(text)
        let source = input as NSString
        let range = NSRange(location: 0, length: source.length)
        var first: String?
        urlRegex.enumerateMatches(in: input, range: range) { match, _, stop in
            guard let match, let link = cleanShare(source.substring(with: match.range)) else { return }
            first = link
            stop.pointee = true
        }
        if let first { return first }
        guard let match = batchRegex.firstMatch(in: input, range: range), match.range == range else { return nil }
        return cleanShare(input)
    }

    /// 解析短链（如 b23.tv, v.douyin.com, ksh.com 等）并获取最终重定向的目标真实地址
    public static func resolveRedirects(for urlString: String) async -> String {
        guard let url = URL(string: urlString.trimmingCharacters(in: .whitespacesAndNewlines)) else {
            return urlString
        }
        
        if let target = xhsTarget(urlString) { return target }
        let site=OmniPlatform.detect(urlString)
        guard site != "通用媒体",OmniPlatform.identifier(urlString).isEmpty else{return urlString}
        do {
            // 优先直接发 GET 展开短链，避免部分国内短链对 HEAD 返回异常/无 ID 页面后跳过 GET 兜底
            if let final = try? await OmniNetwork.data(url, site: site, timeout: 7).1.url,
               NativeMediaParser.safeURL(final.absoluteString),
               !OmniPlatform.identifier(final.absoluteString).isEmpty || final != url {
                return xhsTarget(final.absoluteString) ?? final.absoluteString
            }
            if Task.isCancelled { return urlString }
            let config = try OmniNetwork.configuration()
            config.timeoutIntervalForRequest = 7
            config.timeoutIntervalForResource = 7
            let session = URLSession(configuration: config, delegate: OmniNetwork.RedirectGuard(site), delegateQueue: nil)
            defer { session.finishTasksAndInvalidate() }
            var request = OmniNetwork.request(url, site: site)
            request.httpMethod = "HEAD"
            let (_, response) = try await session.data(for: request)
            if let final = response.url, NativeMediaParser.safeURL(final.absoluteString), final != url {
                return xhsTarget(final.absoluteString) ?? final.absoluteString
            }
        } catch {}
        return urlString
    }

    /// 检测所属媒体站点
    public static func detectSite(from urlString: String) -> String {
        OmniPlatform.detect(urlString)
    }

    /// 异步拉取网页并提取 title 标签 (用于添加中转站时自动回填标题)
    public static func fetchWebTitle(from urlString: String) async -> String? {
        var cleanUrl = urlString.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleanUrl.isEmpty else { return nil }
        if !cleanUrl.lowercased().hasPrefix("http://") && !cleanUrl.lowercased().hasPrefix("https://") {
            cleanUrl = "https://" + cleanUrl
        }
        guard let url = URL(string: cleanUrl) else { return nil }

        func fallbackHost() -> String {
            if let host = url.host?.lowercased() {
                let cleanHost = host.hasPrefix("www.") ? String(host.dropFirst(4)) : host
                let parts = cleanHost.split(separator: ".")
                if let first = parts.first {
                    return first.prefix(1).uppercased() + first.dropFirst()
                }
            }
            return OmniLocalization.text("备用网站")
        }

        var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 6.0)
        request.setValue("Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1", forHTTPHeaderField: "User-Agent")
        request.setValue("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8", forHTTPHeaderField: "Accept")
        request.setValue("zh-CN,zh;q=0.9,en;q=0.8", forHTTPHeaderField: "Accept-Language")

        do {
            let (data, response) = try await OmniNetwork.data(url,site:OmniPlatform.detect(cleanUrl),timeout:6)
            guard let httpResp = response as? HTTPURLResponse, httpResp.statusCode == 200 else {
                return fallbackHost()
            }
            let maxBytes = min(data.count, 64 * 1024)
            let subData = data.prefix(maxBytes)

            let htmlString = String(data: subData, encoding: .utf8) ?? String(data: subData, encoding: .isoLatin1) ?? ""
            let pattern = #"<title[^>]*>(.*?)</title>"#
            if let regex = try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive, .dotMatchesLineSeparators]) {
                let nsHtml = htmlString as NSString
                if let match = regex.firstMatch(in: htmlString, options: [], range: NSRange(location: 0, length: nsHtml.length)) {
                    let rawTitle = nsHtml.substring(with: match.range(at: 1)).trimmingCharacters(in: .whitespacesAndNewlines)
                    let decodedTitle = rawTitle
                        .replacingOccurrences(of: "&amp;", with: "&")
                        .replacingOccurrences(of: "&quot;", with: "\"")
                        .replacingOccurrences(of: "&#39;", with: "'")
                        .replacingOccurrences(of: "&lt;", with: "<")
                        .replacingOccurrences(of: "&gt;", with: ">")
                        .replacingOccurrences(of: "\\s+", with: " ", options: .regularExpression)
                        .trimmingCharacters(in: .whitespacesAndNewlines)

                    let lower = decodedTitle.lowercased()
                    if !decodedTitle.isEmpty &&
                        !lower.contains("404 not found") &&
                        !lower.contains("just a moment") &&
                        !lower.contains("attention required") &&
                        !lower.contains("security check") {
                        return String(decodedTitle.prefix(50))
                    }
                }
            }
            return fallbackHost()
        } catch {
            return fallbackHost()
        }
    }

    /// 解析中转站提取的直链或携带 JWT Payload (如 SnapCDN/X2Twitter/TwitterSaver) 的长链接
    public static func unpackDirectMediaUrl(rawUrl: String, defaultTitle: String = "") -> (url: String, title: String) {
        let fallbackTitle = defaultTitle.isEmpty ? OmniLocalization.text("中转下载视频") : defaultTitle
        let trimmed = rawUrl.trimmingCharacters(in: .whitespacesAndNewlines)
        if let tokenVal = httpComponents(trimmed)?.queryItems?.first(where: { $0.name == "token" })?.value {
            if tokenVal.hasPrefix("eyJ") && tokenVal.contains(".") {
                let parts = tokenVal.split(separator: ".")
                if parts.count >= 2 {
                    var payload = String(parts[1])
                    // Base64 padding
                    let padding = payload.count % 4
                    if padding > 0 {
                        payload += String(repeating: "=", count: 4 - padding)
                    }
                    payload = payload.replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
                    if let data = Data(base64Encoded: payload),
                       let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] {
                        let realUrl = json["url"] as? String ?? ""
                        let filename = json["filename"] as? String ?? ""
                        let title = filename.isEmpty ? fallbackTitle : (filename as NSString).deletingPathExtension
                        if httpComponents(realUrl) != nil {
                            if isM3u8Url(urlString: realUrl) && (trimmed.contains("snapcdn") || trimmed.contains("get?token")) {
                                return (trimmed, title)
                            }
                            return (realUrl, title)
                        }
                    }
                }
            }
        }
        return (trimmed, fallbackTitle)
    }

    private static func httpComponents(_ text: String) -> URLComponents? {
        guard let parts = URLComponents(string: text),
              let scheme = parts.scheme?.lowercased(), scheme == "https" || scheme == "http",
                let host = parts.host, !host.isEmpty, parts.user == nil,
                parts.port.map({ (1...65535).contains($0) }) ?? true else { return nil }
        return parts
    }

    public static func isM3u8Url(urlString: String) -> Bool {
        guard let parts = httpComponents(urlString) else { return false }
        let path = parts.percentEncodedPath.lowercased()
        return path.hasSuffix(".m3u8") || path.contains("/hls/") || path.contains(".m3u8/") ||
            parts.queryItems?.contains { $0.name.lowercased() == "format" && $0.value?.lowercased() == "m3u8" } == true
    }

    public static func isDirectMediaUrl(urlString: String) -> Bool {
        guard let parts = httpComponents(urlString), let host = parts.host?.lowercased() else { return false }
        let path = parts.percentEncodedPath.lowercased()
        if [".mp4", ".m4a", ".mp3", ".webm", ".flv", ".m3u8"].contains(where: { path.hasSuffix($0) }) { return true }
        let api = ["/api/", "/ajax/", "/extract/", "/video-tool", "cnsimpleextract", "dodownload", "getdownloadinfo"]
        if api.contains(where: { path.contains($0) }) { return false }
        if OmniPlatform.owns(host, "googlevideo.com") {
            return path == "/videoplayback" || path == "/videoplayback/"
        }
        return [
            "dl.snapcdn.app", "video.twimg.com", "byteoversea.com", "ibytedtos.com",
            "tiktokcdn.com", "douyinvod.com", "snssdk.com", "yximgs.com", "xhscdn.com", "fbcdn.net", "twcdn.net"
        ].contains { OmniPlatform.owns(host, $0) }
    }
}
