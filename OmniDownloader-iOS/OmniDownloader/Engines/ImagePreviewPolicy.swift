import Foundation

/// 图文缩略图低分辨率预览 URL 策略（对齐 Android 1.0 ImagePreviewPolicy）。
/// 仅影响列表/网格缩略图加载速度与内存占用，绝不影响原图下载与全屏查看。
enum ImagePreviewPolicy {
    static func thumbnailURL(for originalURL: String, previewURL: String? = nil) -> String {
        guard var components = URLComponents(string: originalURL),
              components.scheme?.lowercased() == "https",
              components.user == nil,
              components.password == nil,
              components.port == nil,
              let host = components.host?.lowercased() else {
            return originalURL
        }
        let path = components.path
        let lowerPath = path.lowercased()

        // 1. X (Twitter) 图片：切换 name=small
        if host == "pbs.twimg.com" && path.hasPrefix("/media/") {
            var items = components.queryItems ?? []
            items.removeAll { $0.name == "name" }
            items.append(URLQueryItem(name: "name", value: "small"))
            components.queryItems = items
            return components.string ?? originalURL
        }

        // 2. Pixiv：校验同 host 的 master/square 预览链接
        if host.hasSuffix(".pximg.net"), let preview = previewURL, !preview.isEmpty,
           let pComp = URLComponents(string: preview),
           pComp.scheme?.lowercased() == "https",
           pComp.host?.lowercased() == host,
           pComp.user == nil, pComp.password == nil,
           let origMatch = pixivIdPage(path),
           let prevMatch = pixivIdPage(pComp.path),
           origMatch == prevMatch,
           pComp.path.range(of: #"_(?:master|square)\d+"#, options: .regularExpression) != nil {
            return preview
        }

        // 3. Instagram / Facebook CDN：同域族且末段文件名一致
        if (host.hasSuffix(".cdninstagram.com") || host.hasSuffix(".fbcdn.net")),
           let preview = previewURL, !preview.isEmpty,
           let pComp = URLComponents(string: preview),
           pComp.scheme?.lowercased() == "https",
           let pHost = pComp.host?.lowercased(),
           (pHost.hasSuffix(".cdninstagram.com") || pHost.hasSuffix(".fbcdn.net")),
           URL(string: originalURL)?.lastPathComponent == URL(string: preview)?.lastPathComponent {
            return preview
        }

        // 4. 微博 sinaimg：large/mw2000/mw1024/original/oslarge -> /mw690/
        if host.hasSuffix(".sinaimg.cn"), components.query == nil,
           let range = path.range(of: #"^/(?:large|mw2000|mw1024|original|oslarge)/"#, options: .regularExpression) {
            components.path = path.replacingCharacters(in: range, with: "/mw690/")
            return components.string ?? originalURL
        }

        // 5. Pinterest：/originals/ -> /564x/
        if host == "i.pinimg.com", components.query == nil, path.hasPrefix("/originals/") {
            components.path = "/564x/" + String(path.dropFirst("/originals/".count))
            return components.string ?? originalURL
        }

        // 6. B站 hdslb：追加 @640w_640h_0e.webp
        if (host == "hdslb.com" || host.hasSuffix(".hdslb.com")), components.query == nil,
           [".png", ".jpg", ".jpeg", ".webp"].contains(where: { lowerPath.hasSuffix($0) }) {
            components.path = path + "@640w_640h_0e.webp"
            return components.string ?? originalURL
        }

        return originalURL
    }

    private static func pixivIdPage(_ path: String) -> String? {
        guard let regex = try? NSRegularExpression(pattern: #"/(\d+)_p(\d+)"#),
              let match = regex.firstMatch(in: path, range: NSRange(path.startIndex..., in: path)),
              let idRange = Range(match.range(at: 1), in: path),
              let pageRange = Range(match.range(at: 2), in: path) else { return nil }
        return "\(path[idRange])_p\(path[pageRange])"
    }
}
