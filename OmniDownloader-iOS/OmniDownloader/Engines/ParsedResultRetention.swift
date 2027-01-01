import Foundation

/// 解析结果保留策略（对齐 Android 1.0 ParsedResultRetention）：
/// - 未清空或更换输入链接时保留结果，默认 TTL 15 分钟；
/// - 自动从签名流 URL 中提取最早过期时间戳并提前 30 秒失效。
enum ParsedResultRetention {
    static let defaultTTLMs: Int64 = 15 * 60 * 1000
    static let safetyMarginMs: Int64 = 30_000

    static let builder = Builder()

    actor Builder {
        func video(_ metadata: VideoMetadata, input: String, scope: String) -> Entry<VideoMetadata> {
            ParsedResultRetention.makeVideoEntry(metadata, inputURL: input, scope: scope)
        }

        func images(_ post: ImagePost, input: String, scope: String) -> Entry<ImagePost> {
            ParsedResultRetention.makeImageEntry(post, inputURL: input, scope: scope)
        }
    }

    struct Entry<T> {
        let key: String
        let scope: String
        let value: T
        let expiresAtMs: Int64

        func isValid(for url: String, scope currentScope: String, nowMs: Int64 = ParsedResultRetention.nowMs()) -> Bool {
            key == ParsedResultRetention.keyOf(url) && scope == currentScope && nowMs < expiresAtMs
        }
    }

    static func nowMs() -> Int64 {
        Int64(Date().timeIntervalSince1970 * 1000)
    }

    static func keyOf(_ raw: String) -> String {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        return UrlSniffer.extractFirstUrl(from: trimmed) ?? trimmed
    }

    static func makeVideoEntry(_ metadata: VideoMetadata, inputURL: String, scope: String, nowMs: Int64 = nowMs()) -> Entry<VideoMetadata> {
        let rows = metadata.multiMediaList.isEmpty ? [metadata] : metadata.multiMediaList
        var urls: [String] = []
        for row in rows {
            for f in row.availableVideoFormats { if let s = f.sourceUrl { urls.append(s) } }
            for f in row.availableAudioFormats { if let s = f.sourceUrl { urls.append(s) } }
        }
        return Entry(key: keyOf(inputURL), scope: scope, value: metadata, expiresAtMs: earliestExpiry(urls: urls, nowMs: nowMs))
    }

    static func makeImageEntry(_ post: ImagePost, inputURL: String, scope: String, nowMs: Int64 = nowMs()) -> Entry<ImagePost> {
        var expiry = earliestExpiry(urls: post.resources.lazy.map(\.url), nowMs: nowMs)
        if let archive = post.frameArchive {
            expiry = min(expiry, earliestExpiry(urls: [archive], nowMs: nowMs))
        }
        return Entry(key: keyOf(inputURL), scope: scope, value: post, expiresAtMs: expiry)
    }

    static func earliestExpiry<URLs: Sequence>(urls: URLs, nowMs: Int64) -> Int64 where URLs.Element == String {
        var result = nowMs + defaultTTLMs
        let decimalKeys: Set<String> = ["expires", "expire", "deadline", "x-expires", "e", "validto"]
        let hexKeys: Set<String> = ["oe", "wstime"]
        for raw in urls {
            if Task.isCancelled { return nowMs }
            guard raw.contains("?"), let items = URLComponents(string: raw)?.queryItems else { continue }
            for item in items {
                guard let value = item.value, !value.isEmpty else { continue }
                let lowerName = item.name.lowercased()
                var epochMs: Int64?
                if decimalKeys.contains(lowerName), let num = Int64(value) {
                    epochMs = normalizeEpochMs(num)
                } else if hexKeys.contains(lowerName), (8...10).contains(value.count), let num = Int64(value, radix: 16) {
                    epochMs = normalizeEpochMs(num)
                }
                if let candidate = epochMs {
                    let safe = candidate - safetyMarginMs
                    if safe < result { result = safe }
                }
            }
        }
        return result
    }

    private static func normalizeEpochMs(_ value: Int64) -> Int64? {
        if value >= 1_600_000_000 && value <= 4_102_444_800 { return value * 1000 }
        if value >= 1_600_000_000_000 && value <= 4_102_444_800_000 { return value }
        return nil
    }
}
