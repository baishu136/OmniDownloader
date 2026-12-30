import Foundation
import Combine
import Security
import CryptoKit
import Network
import WebKit
import SwiftUI

enum OmniPlatform {
    /// 平台顺序与 Windows 1.0 / Android 1.0 PlatformCatalogDialog 完全一致（22 项）。
    static let all = [
        "YouTube", "TikTok", "Instagram", "X (Twitter)", "Facebook",
        "Reddit", "Twitch", "Pinterest", "Pixiv", "TED",
        "Internet Archive", "哔哩哔哩", "抖音", "快手", "小红书",
        "微博", "西瓜视频", "优酷", "爱奇艺", "AcFun", "虎牙", "小黑盒"
    ]
    /// 平台圆点配色（严格对齐 Windows 1.0 / Android 1.0）。
    static func dotColor(_ site: String) -> Color {
        switch site {
        case "YouTube": return Color(red: 1.0, green: 0.0, blue: 0.0)
        case "TikTok": return Color(red: 0.0, green: 0xC2 / 255.0, blue: 0xD6 / 255.0)
        case "Instagram": return Color(red: 0xE1 / 255.0, green: 0x30 / 255.0, blue: 0x6C / 255.0)
        case "X (Twitter)": return Color(red: 0x1D / 255.0, green: 0xA1 / 255.0, blue: 0xF2 / 255.0)
        case "Facebook": return Color(red: 0x18 / 255.0, green: 0x77 / 255.0, blue: 0xF2 / 255.0)
        case "Reddit": return Color(red: 1.0, green: 0x45 / 255.0, blue: 0.0)
        case "Twitch": return Color(red: 0x91 / 255.0, green: 0x46 / 255.0, blue: 1.0)
        case "Pinterest": return Color(red: 0xE6 / 255.0, green: 0.0, blue: 0x23 / 255.0)
        case "Pixiv": return Color(red: 0.0, green: 0x96 / 255.0, blue: 0xFA / 255.0)
        case "TED": return Color(red: 0xE6 / 255.0, green: 0x2B / 255.0, blue: 0x1E / 255.0)
        case "Internet Archive": return Color(red: 0x64 / 255.0, green: 0x74 / 255.0, blue: 0x8B / 255.0)
        case "哔哩哔哩": return Color(red: 0xFB / 255.0, green: 0x72 / 255.0, blue: 0x99 / 255.0)
        case "抖音": return OmniPalette.secondary
        case "快手": return Color(red: 1.0, green: 0x50 / 255.0, blue: 0.0)
        case "小红书": return Color(red: 1.0, green: 0x24 / 255.0, blue: 0x42 / 255.0)
        case "微博": return Color(red: 0xE3 / 255.0, green: 0x4B / 255.0, blue: 0x53 / 255.0)
        case "西瓜视频": return Color(red: 0x3B / 255.0, green: 0x5B / 255.0, blue: 0xDB / 255.0)
        case "优酷": return Color(red: 0x22 / 255.0, green: 0x8B / 255.0, blue: 0xE6 / 255.0)
        case "爱奇艺": return Color(red: 0.0, green: 0xBE / 255.0, blue: 0x06 / 255.0)
        case "AcFun": return Color(red: 0xFD / 255.0, green: 0x4C / 255.0, blue: 0x5B / 255.0)
        case "虎牙": return Color(red: 1.0, green: 0xA2 / 255.0, blue: 0.0)
        case "小黑盒": return Color(red: 0x64 / 255.0, green: 0x74 / 255.0, blue: 0x8B / 255.0)
        default: return OmniPalette.primary
        }
    }
    /// Cookie 与登录管理平台清单（已移除 Pinterest 登录服务）
    static let cookiePlatforms = all.filter { $0 != "Pinterest" }
    static let domains: [String: [String]] = [
        "微博":["weibo.com","weibo.cn","t.cn"], "西瓜视频":["ixigua.com"], "Reddit":["reddit.com","redd.it"], "Twitch":["twitch.tv"], "优酷":["youku.com"], "爱奇艺":["iqiyi.com"], "AcFun":["acfun.cn"], "虎牙":["huya.com"], "TED":["ted.com"], "Internet Archive":["archive.org"],
        "哔哩哔哩": ["bilibili.com", "b23.tv"], "抖音": ["douyin.com", "iesdouyin.com"],
        "快手": ["kuaishou.com", "kwai.com", "gifshow.com", "chenzhongtech.com"],
        "小红书": ["xiaohongshu.com", "xhslink.com", "xhslink.cn", "rednote.com"],
        "YouTube": ["youtube.com", "youtu.be"], "TikTok": ["tiktok.com"], "X (Twitter)": ["x.com", "twitter.com", "t.co"],
        "Instagram": ["instagram.com"], "Facebook": ["facebook.com", "fb.watch", "fb.me"],
        "Pinterest": ["pinterest.com", "pin.it"], "Pixiv": ["pixiv.net"], "小黑盒": ["xiaoheihe.cn", "heybox.cn"]]
    static let homes: [String: String] = ["微博":"https://weibo.com", "西瓜视频":"https://www.ixigua.com", "Reddit":"https://www.reddit.com", "Twitch":"https://www.twitch.tv", "优酷":"https://www.youku.com", "爱奇艺":"https://www.iqiyi.com", "AcFun":"https://www.acfun.cn", "虎牙":"https://www.huya.com", "TED":"https://www.ted.com", "Internet Archive":"https://archive.org", "哔哩哔哩":"https://www.bilibili.com", "抖音":"https://www.douyin.com", "快手":"https://www.kuaishou.com", "小红书":"https://www.xiaohongshu.com", "YouTube":"https://www.youtube.com", "TikTok":"https://www.tiktok.com", "X (Twitter)":"https://x.com", "Instagram":"https://www.instagram.com", "Facebook":"https://www.facebook.com", "Pinterest":"https://www.pinterest.com", "Pixiv":"https://www.pixiv.net", "小黑盒":"https://www.xiaoheihe.cn"]
    static func owns(_ host: String, _ domain: String) -> Bool { host == domain || host.hasSuffix("." + domain) }
    static func detect(_ text: String) -> String {
        let host = URL(string: text)?.host?.lowercased() ?? ""
        return all.first { site in (domains[site] ?? []).contains { owns(host, $0) } } ?? "通用媒体"
    }
    private static let identifierRegexes: [String: NSRegularExpression] = {
        let patterns: [String: String] = [
            "微博": #"/(?:status|detail|[0-9]+)/([a-zA-Z0-9]+)"#,
            "抖音": #"/(?:video|note|share/video|share/note)/(\d+)"#,
            "X (Twitter)": #"/status/(\d+)"#,
            "小红书": #"/(?:explore|discovery/item|item)/([a-zA-Z0-9]+)"#,
            "快手": #"/(?:short-video|photo)/([a-zA-Z0-9]+)"#,
            "Pixiv": #"/artworks/(\d+)"#,
            "哔哩哔哩": #"/(?:video|opus|dynamic)/(BV[a-zA-Z0-9]{10}|av[0-9]+|\d+)"#,
            "Instagram": #"/(?:p|reel)/([a-zA-Z0-9_-]+)"#,
            "TikTok": #"/(?:video|photo)/(\d+)"#,
            "Pinterest": #"/pin/(\d+)"#,
            "Facebook": #"/(?:videos|reel)/(\d+)"#,
            "小黑盒": #"/(?:app/bbs/link|bbs/link)/(\d+)"#
        ]
        var compiled: [String: NSRegularExpression] = [:]
        compiled.reserveCapacity(patterns.count)
        for (site, pattern) in patterns {
            if let regex = try? NSRegularExpression(pattern: pattern) {
                compiled[site] = regex
            }
        }
        return compiled
    }()

    static func identifier(_ text: String) -> String {
        let site = detect(text)
        let parts = URLComponents(string: text)
        if let parts = parts {
            if site=="抖音", let id=parts.queryItems?.first(where: { ["modal_id","aweme_id"].contains($0.name) })?.value,
               !id.isEmpty, id.allSatisfy(\.isNumber), !parts.path.contains("/video/"), !parts.path.contains("/note/") { return id }
            if site=="小黑盒",let id=parts.queryItems?.first(where:{$0.name=="link_id"})?.value,id.allSatisfy(\.isNumber){return id}
            if site=="Facebook",let id=parts.queryItems?.first(where:{$0.name=="v"})?.value,id.allSatisfy(\.isNumber){return id}
            if site=="哔哩哔哩",parts.host=="t.bilibili.com",let id=parts.path.split(separator:"/").first,id.allSatisfy(\.isNumber){return String(id)}
        }
        if site == "YouTube", let parts = parts {
            return parts.queryItems?.first(where: {$0.name == "v"})?.value ?? URL(string:text)?.lastPathComponent ?? ""
        }
        let path = parts?.path ?? ""
        guard let regex = identifierRegexes[site],
              let match = regex.firstMatch(in: path, range: NSRange(path.startIndex..., in: path)),
              let range = Range(match.range(at: 1), in: path) else { return "" }
        return String(path[range])
    }
    static func error(_ code: String, _ message: String) -> NSError { NSError(domain:"OmniDownloader",code:1,userInfo:[NSLocalizedDescriptionKey:"[\(code)] \(OmniLocalization.text(message))"]) }
    static func formatError(_ error: Error) -> String {
        let nsError = error as NSError
        let message = error.localizedDescription
        if message.contains("[") && message.contains("]") { return message }
        let isStorageError = (nsError.domain == NSCocoaErrorDomain && [4, 260, 513, 640, 642].contains(nsError.code)) ||
            (nsError.domain == NSPOSIXErrorDomain && [2, 13, 28, 30, 63].contains(nsError.code)) ||
            message.localizedCaseInsensitiveContains("enoent") ||
            message.localizedCaseInsensitiveContains("no such file or directory")
        return isStorageError ? "[EXPORT_FAILED] \(OmniLocalization.text("文件或保存目录不可用，请检查存储空间或重新选择目录")) (\(message))" : message
    }
}

/// Credentials stay in the device-only Keychain. Browser stores are separate and ephemeral.
final class PlatformSession: ObservableObject {
    static let shared = PlatformSession()
    @Published private(set) var revision = 0
    private let service = "com.omni.downloader.platform-cookies.v2"
    private let defaults = UserDefaults.standard
    private let lock = NSRecursiveLock()
    private var cookieCache: [String: [HTTPCookie]] = [:]
    private func query(_ site: String) -> [String: Any] { [kSecClass as String:kSecClassGenericPassword, kSecAttrService as String:service, kSecAttrAccount as String:site] }
    func enabled(_ site: String) -> Bool { !defaults.bool(forKey:"com.omni.downloader.cookieDisabled." + site) }
    func generation(_ site: String) -> String { "\(defaults.integer(forKey: "omni.cookie.revision."+site))|\(enabled(site))|\(UserDefaults.standard.string(forKey:"omni.proxy") ?? "")" }
    func setEnabled(_ site: String, _ enabled: Bool) { defaults.set(!enabled,forKey:"com.omni.downloader.cookieDisabled."+site); changed(site) }
    private func changed(_ site: String) {
        lock.lock()
        cookieCache.removeValue(forKey: site)
        lock.unlock()
        defaults.set(defaults.integer(forKey:"omni.cookie.revision."+site)+1,forKey:"omni.cookie.revision."+site)
        DispatchQueue.main.async { self.revision += 1 }
        MediaSources.shared.invalidate(site)
    }
    func invalidateCache(_ site: String? = nil) {
        lock.lock()
        if let site = site { cookieCache.removeValue(forKey: site) } else { cookieCache.removeAll() }
        lock.unlock()
    }
    func raw(_ site: String) throws -> Data {
        if site == "YouTube" { return try YouTubeCookies.shared.rawData() }
        var request=query(site);request[kSecReturnData as String]=true;request[kSecMatchLimit as String]=kSecMatchLimitOne
        var item: CFTypeRef?;let status=SecItemCopyMatching(request as CFDictionary,&item)
        if status == errSecItemNotFound { return Data() }
        guard status == errSecSuccess, let data=item as? Data else { throw OmniPlatform.error("COOKIE_INVALID","无法读取本机会话") }
        return data
    }
    private func cachedCookies(for site: String) throws -> [HTTPCookie] {
        lock.lock()
        if let hit = cookieCache[site] {
            lock.unlock()
            return hit
        }
        lock.unlock()
        let parsed = try Self.parse(try raw(site), site: site)
        lock.lock()
        cookieCache[site] = parsed
        lock.unlock()
        return parsed
    }
    func count(_ site: String) -> Int {
        let now = Date()
        return ((try? cachedCookies(for: site)) ?? []).reduce(0) { acc, cookie in
            acc + ((cookie.expiresDate.map { $0 > now } ?? true) ? 1 : 0)
        }
    }
    func cookies(_ site: String) throws -> [HTTPCookie] {
        guard enabled(site) else { return [] }
        let now = Date()
        return try cachedCookies(for: site).filter { $0.expiresDate.map { $0 > now } ?? true }
    }
    static func parse(_ data: Data, site: String) throws -> [HTTPCookie] {
        guard data.count <= 1_048_576, let text=String(data:data,encoding:.utf8) else { throw OmniPlatform.error("COOKIE_INVALID","需要 1MB 以内的 UTF-8 Netscape Cookie 文件") }
        var result: [HTTPCookie]=[]
        for raw in text.components(separatedBy:.newlines) {
            if raw.isEmpty || (raw.hasPrefix("#") && !raw.hasPrefix("#HttpOnly_")) { continue }
            let line=raw.hasPrefix("#HttpOnly_") ? String(raw.dropFirst(10)) : raw
            let fields=line.components(separatedBy:"\t")
            guard fields.count == 7 else { throw OmniPlatform.error("COOKIE_INVALID","Cookie 文件需为 Netscape 七列格式") }
            let host=fields[0].lowercased().trimmingCharacters(in:CharacterSet(charactersIn:"."))
            guard (OmniPlatform.domains[site] ?? []).contains(where:{OmniPlatform.owns(host,$0)}) else { continue }
            guard ["TRUE","FALSE"].contains(fields[1]),["TRUE","FALSE"].contains(fields[3]), let expiry=Double(fields[4]),expiry>=0,fields[2].hasPrefix("/"),!fields[5].isEmpty,!fields[5].contains(";"),!fields[6].contains("\r") else { throw OmniPlatform.error("COOKIE_INVALID","Cookie 属性不合法") }
            if expiry>0 && expiry<=Date().timeIntervalSince1970 { continue }
            var properties: [HTTPCookiePropertyKey:Any]=[.domain:fields[1]=="TRUE" ? "."+host:host,.path:fields[2],.name:fields[5],.value:fields[6],.secure:fields[3]]
            if expiry>0 { properties[.expires]=Date(timeIntervalSince1970:expiry) }
            if raw.hasPrefix("#HttpOnly_") { properties[HTTPCookiePropertyKey(rawValue:"HttpOnly")]="TRUE" }
            if let cookie=HTTPCookie(properties:properties) { result.append(cookie) }
        }
        return result
    }
    func importFile(_ file: URL, site: String) throws {
        let access=file.startAccessingSecurityScopedResource();defer{if access{file.stopAccessingSecurityScopedResource()}}
        if site == "YouTube" { try YouTubeCookies.shared.importFile(file);changed(site);return }
        let size=try file.resourceValues(forKeys:[.fileSizeKey]).fileSize ?? 0
        guard size<=1_048_576 else{throw OmniPlatform.error("COOKIE_INVALID","Cookie 文件不能超过 1MB")}
        try save(try Self.parse(Data(contentsOf:file),site:site),site:site)
    }
    func importHeader(_ header: String, site: String) throws {
        guard let domain=OmniPlatform.domains[site]?.first else{throw OmniPlatform.error("COOKIE_INVALID","未知平台")}
        let pairs=header.split(separator:";").compactMap { part -> HTTPCookie? in
            let pair=part.trimmingCharacters(in:.whitespaces).split(separator:"=",maxSplits:1,omittingEmptySubsequences:false)
            guard pair.count==2,!pair[0].isEmpty else{return nil}
            return HTTPCookie(properties:[.domain:"."+domain,.path:"/",.name:String(pair[0]),.value:String(pair[1]),.secure:"TRUE"])
        }
        try save(pairs,site:site)
    }
    func save(_ cookies: [HTTPCookie], site: String) throws {
        lock.lock();defer{lock.unlock()}
        let allowed=cookies.filter { cookie in let host=cookie.domain.trimmingCharacters(in:CharacterSet(charactersIn:"."));return (OmniPlatform.domains[site] ?? []).contains { OmniPlatform.owns(host,$0) } }
        guard !allowed.isEmpty else { throw OmniPlatform.error("COOKIE_INVALID","没有该平台的有效 Cookie") }
        let lines=allowed.map { c in "\(c.isHTTPOnly ? "#HttpOnly_":"")\(c.domain)\t\(c.domain.hasPrefix(".") ? "TRUE":"FALSE")\t\(c.path)\t\(c.isSecure ? "TRUE":"FALSE")\t\(Int(c.expiresDate?.timeIntervalSince1970 ?? 0))\t\(c.name)\t\(c.value)" }
        let data=Data(("# Netscape HTTP Cookie File\n"+lines.joined(separator:"\n")+"\n").utf8)
        if site == "YouTube" { try YouTubeCookies.shared.saveImportedData(data);changed(site);return }
        let status=SecItemUpdate(query(site) as CFDictionary,[kSecValueData as String:data] as CFDictionary)
        if status == errSecItemNotFound { var item=query(site);item[kSecValueData as String]=data;item[kSecAttrAccessible as String]=kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly;guard SecItemAdd(item as CFDictionary,nil)==errSecSuccess else{throw OmniPlatform.error("COOKIE_INVALID","无法安全保存会话")} }
        else if status != errSecSuccess { throw OmniPlatform.error("COOKIE_INVALID","无法更新会话") }
        changed(site)
    }
    func clear(_ site: String) { if site=="YouTube"{YouTubeCookies.shared.clear()}else{SecItemDelete(query(site) as CFDictionary)};if site=="哔哩哔哩"{defaults.removeObject(forKey:"com.omni.downloader.bilibiliCookie")};changed(site) }
    private static func cookiePathMatches(_ reqPath: String, _ cookiePath: String) -> Bool {
        let r = reqPath.isEmpty ? "/" : reqPath
        let c = cookiePath.isEmpty ? "/" : cookiePath
        return r == c || (c.hasSuffix("/") && r.hasPrefix(c)) || r.hasPrefix(c + "/")
    }
    func header(_ site: String, url: URL) -> String {
        guard url.scheme=="https",let host=url.host else{return ""}
        if (OmniPlatform.domains[site] ?? []).contains(where:{OmniPlatform.owns(host,$0)}) {
            if !enabled(site) { return "" }
            let builtIn = ((try? cookies(site)) ?? []).filter { c in
                let domain=c.domain.trimmingCharacters(in:CharacterSet(charactersIn:"."))
                return (c.domain.hasPrefix(".") ? OmniPlatform.owns(host,domain):host==domain) && Self.cookiePathMatches(url.path, c.path) && (c.expiresDate.map{$0>Date()} ?? true)
            }.map{"\($0.name)=\($0.value)"}.joined(separator:"; ")
            if !builtIn.isEmpty { return builtIn }
        }
        // 内置平台会话为空时，回退至用户已启用的自定义 Cookie 档案（若目标域所属平台已禁用则不回退）。
        if let matched = OmniPlatform.all.first(where: { (OmniPlatform.domains[$0] ?? []).contains { OmniPlatform.owns(host, $0) } }),
           !enabled(matched) {
            return ""
        }
        return CustomCookieStore.matchingHeader(for: url)
    }
}

enum OmniNetwork {
    static let userAgent="Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Safari/605.1.15"
    static func configuration() throws -> URLSessionConfiguration {
        let config=URLSessionConfiguration.ephemeral;config.timeoutIntervalForRequest=15;config.timeoutIntervalForResource=45
        config.httpCookieStorage=nil;config.httpShouldSetCookies=false
        let proxy=UserDefaults.standard.string(forKey:"omni.proxy")?.trimmingCharacters(in:.whitespacesAndNewlines) ?? ""
        if !proxy.isEmpty {
            guard let parts=URLComponents(string:proxy),let host=parts.host,let port=parts.port,let p=NWEndpoint.Port(rawValue:UInt16(clamping:port)),port>0,port<=65535,parts.user==nil,parts.password==nil,["http","https","socks5","socks5h"].contains(parts.scheme ?? "") else{throw OmniPlatform.error("NETWORK_ERROR","代理需为带端口的 HTTP、HTTPS 或 SOCKS5 地址")}
            if #available(iOS 17.0,*) {
                let endpoint=NWEndpoint.hostPort(host:NWEndpoint.Host(host),port:p)
                if parts.scheme?.hasPrefix("socks")==true { config.proxyConfigurations=[ProxyConfiguration(socksv5Proxy:endpoint)] }
                else { config.proxyConfigurations=[ProxyConfiguration(httpCONNECTProxy:endpoint,tlsOptions:parts.scheme=="https" ? NWProtocolTLS.Options():nil)] }
            }else{throw OmniPlatform.error("NETWORK_ERROR","应用内代理需要 iOS 17 或更新版本；当前系统可使用系统代理或 VPN")}
        }
        return config
    }
    static func request(_ url: URL, site: String, headers: [String:String]=[:]) -> URLRequest {
        var request=URLRequest(url:url);request.setValue(userAgent,forHTTPHeaderField:"User-Agent")
        if let home=OmniPlatform.homes[site]{request.setValue(home+"/",forHTTPHeaderField:"Referer")}
        for(key,value)in headers where !["cookie","authorization","proxy-authorization"].contains(key.lowercased()){request.setValue(value,forHTTPHeaderField:key)}
        let cookie=PlatformSession.shared.header(site,url:url);if !cookie.isEmpty{request.setValue(cookie,forHTTPHeaderField:"Cookie")}
        return request
    }
    private static let poolLock = NSLock()
    private static var pooledProxyKey: String?
    private static var pooledSession: URLSession?

    /// 按代理配置复用的共享 URLSession，避免每次缩略图/API 请求重复 TCP/TLS 握手。
    private static func sharedSession() throws -> URLSession {
        let proxy = UserDefaults.standard.string(forKey: "omni.proxy")?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        poolLock.lock()
        if let existing = pooledSession, pooledProxyKey == proxy {
            poolLock.unlock()
            return existing
        }
        poolLock.unlock()

        let config = try configuration()
        config.httpMaximumConnectionsPerHost = 6
        let created = URLSession(configuration: config, delegate: PooledRedirectGuard(), delegateQueue: nil)

        poolLock.lock()
        let stale = pooledSession
        pooledProxyKey = proxy
        pooledSession = created
        poolLock.unlock()
        stale?.finishTasksAndInvalidate()
        return created
    }

    static func invalidatePooledSession() {
        poolLock.lock()
        let stale = pooledSession
        pooledSession = nil
        pooledProxyKey = nil
        poolLock.unlock()
        stale?.finishTasksAndInvalidate()
    }

    private final class DataTaskCancelBox: @unchecked Sendable {
        private let lock = NSLock()
        private var task: URLSessionDataTask?
        private var cancelled = false

        func install(_ value: URLSessionDataTask) {
            lock.lock()
            task = value
            let shouldCancel = cancelled
            lock.unlock()
            if shouldCancel { value.cancel() } else { value.resume() }
        }

        func cancel() {
            lock.lock()
            cancelled = true
            let current = task
            lock.unlock()
            current?.cancel()
        }
    }

    static func data(_ url: URL, site: String,headers:[String:String]=[:],timeout:TimeInterval=12) async throws -> (Data,HTTPURLResponse) {
        try Task.checkCancellation()
        let session = try sharedSession()
        var req = request(url, site: site, headers: headers)
        req.timeoutInterval = timeout
        let box = DataTaskCancelBox()
        let (data, response): (Data, URLResponse) = try await withTaskCancellationHandler(operation: {
            try await withCheckedThrowingContinuation { continuation in
                let task = session.dataTask(with: req) { body, resp, err in
                    if let err = err {
                        continuation.resume(throwing: err)
                    } else if let body = body, let resp = resp {
                        continuation.resume(returning: (body, resp))
                    } else {
                        continuation.resume(throwing: OmniPlatform.error("NETWORK_ERROR", "没有有效的网络响应"))
                    }
                }
                task.taskDescription = site
                box.install(task)
            }
        }, onCancel: { box.cancel() })
        guard let http=response as? HTTPURLResponse else{throw OmniPlatform.error("NETWORK_ERROR","没有有效的网络响应")}
        guard (200...299).contains(http.statusCode) else{throw OmniPlatform.error(http.statusCode==429 ? "RATE_LIMITED":http.statusCode==401 ? "AUTH_REQUIRED":"NETWORK_ERROR","HTTP \(http.statusCode)")}
        guard data.count<=16_777_216 else{throw OmniPlatform.error("EXTRACTOR_CHANGED","平台数据过大")};return(data,http)
    }

    final class PooledRedirectGuard: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
            guard let url = request.url, ["https", "http"].contains(url.scheme ?? ""), url.user == nil, url.password == nil else {
                completionHandler(nil)
                return
            }
            let site = task.taskDescription ?? ""
            var next = request
            next.setValue(nil, forHTTPHeaderField: "Cookie")
            next.setValue(nil, forHTTPHeaderField: "Authorization")
            let cookie = PlatformSession.shared.header(site, url: url)
            if !cookie.isEmpty { next.setValue(cookie, forHTTPHeaderField: "Cookie") }
            completionHandler(next)
        }
    }

    final class RedirectGuard:NSObject,URLSessionTaskDelegate {
        let site:String;init(_ site:String){self.site=site}
        func urlSession(_ session:URLSession,task:URLSessionTask,willPerformHTTPRedirection response:HTTPURLResponse,newRequest request:URLRequest,completionHandler:@escaping(URLRequest?)->Void){
            guard let url=request.url,["https","http"].contains(url.scheme ?? ""),url.user==nil,url.password==nil else{completionHandler(nil);return}
            var next=request;next.setValue(nil,forHTTPHeaderField:"Cookie");next.setValue(nil,forHTTPHeaderField:"Authorization")
            let cookie=PlatformSession.shared.header(site,url:url);if !cookie.isEmpty{next.setValue(cookie,forHTTPHeaderField:"Cookie")};completionHandler(next)
        }
    }
}
