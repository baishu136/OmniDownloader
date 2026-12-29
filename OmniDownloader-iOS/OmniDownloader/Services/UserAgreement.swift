import Foundation
import CryptoKit

enum UserAgreementStatus: Equatable {
    case accepted
    case needsInitialAcceptance
    case needsUpdateAcceptance
}

enum UserAgreementBlockKind: Equatable {
    case title
    case heading
    case bullet
    case paragraph
}

struct UserAgreementInlineRun: Equatable {
    let text: String
    let isBold: Bool
}

struct UserAgreementBlock: Identifiable, Equatable {
    let id: Int
    let kind: UserAgreementBlockKind
    let runs: [UserAgreementInlineRun]
}

struct UserAgreementDocument: Equatable {
    let version: String
    let effectiveDate: String
    let title: String
    let sha256: String
    let markdown: String
}

enum UserAgreementService {
    static let defaultTitle = "OmniDownloader 用户协议与免责声明"

    static let current: UserAgreementDocument = loadBundled()

    static func normalizeMarkdown(_ raw: String) -> String {
        if raw.isEmpty { return "" }
        return raw
            .replacingOccurrences(of: "\r\n", with: "\n")
            .replacingOccurrences(of: "\r", with: "\n")
            .trimmingCharacters(in: .whitespacesAndNewlines) + "\n"
    }

    static func computeSha256(_ markdown: String) -> String {
        let normalized = normalizeMarkdown(markdown)
        let digest = SHA256.hash(data: Data(normalized.utf8))
        return digest.map { String(format: "%02x", $0) }.joined()
    }

    static func evaluateStatus(
        acceptedVersion: String,
        acceptedSha256: String,
        current: UserAgreementDocument
    ) -> UserAgreementStatus {
        let ver = acceptedVersion.trimmingCharacters(in: .whitespacesAndNewlines)
        let hash = acceptedSha256.trimmingCharacters(in: .whitespacesAndNewlines)
        if ver.isEmpty && hash.isEmpty {
            return .needsInitialAcceptance
        }
        if ver == current.version && hash.lowercased() == current.sha256.lowercased() {
            return .accepted
        }
        return .needsUpdateAcceptance
    }

    static func loadFromStrings(metadataJSON: String, markdown: String) -> UserAgreementDocument {
        let normalizedMd = normalizeMarkdown(markdown)
        let computedHash = computeSha256(normalizedMd)
        var version = ""
        var effectiveDate = ""
        var title = defaultTitle

        if let data = metadataJSON.data(using: .utf8),
           let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] {
            version = (obj["version"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            effectiveDate = (obj["effectiveDate"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            if let rawTitle = (obj["title"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), !rawTitle.isEmpty {
                title = rawTitle
            }
        }
        if effectiveDate.isEmpty { effectiveDate = version }
        if version.isEmpty { version = effectiveDate }
        // 以真实正文摘要为准，避免元数据漏改哈希时漏报协议更新。
        return UserAgreementDocument(
            version: version,
            effectiveDate: effectiveDate,
            title: title,
            sha256: computedHash,
            markdown: normalizedMd
        )
    }

    static func parseMarkdownBlocks(_ markdown: String) -> [UserAgreementBlock] {
        let normalized = normalizeMarkdown(markdown)
        if normalized.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            return []
        }
        var blocks: [UserAgreementBlock] = []
        var paragraphLines: [String] = []

        func flushParagraph() {
            guard !paragraphLines.isEmpty else { return }
            let joined = paragraphLines.joined(separator: " ").trimmingCharacters(in: .whitespacesAndNewlines)
            paragraphLines.removeAll()
            if !joined.isEmpty {
                blocks.append(UserAgreementBlock(id: blocks.count, kind: .paragraph, runs: parseInlineRuns(joined)))
            }
        }

        for rawLine in normalized.components(separatedBy: "\n") {
            let trimmed = rawLine.trimmingCharacters(in: .whitespacesAndNewlines)
            if trimmed.isEmpty {
                flushParagraph()
            } else if trimmed.hasPrefix("# ") {
                flushParagraph()
                let content = String(trimmed.dropFirst(2)).trimmingCharacters(in: .whitespacesAndNewlines)
                blocks.append(UserAgreementBlock(id: blocks.count, kind: .title, runs: parseInlineRuns(content)))
            } else if trimmed.hasPrefix("## ") {
                flushParagraph()
                let content = String(trimmed.dropFirst(3)).trimmingCharacters(in: .whitespacesAndNewlines)
                blocks.append(UserAgreementBlock(id: blocks.count, kind: .heading, runs: parseInlineRuns(content)))
            } else if trimmed.hasPrefix("- ") {
                flushParagraph()
                let content = String(trimmed.dropFirst(2)).trimmingCharacters(in: .whitespacesAndNewlines)
                blocks.append(UserAgreementBlock(id: blocks.count, kind: .bullet, runs: parseInlineRuns(content)))
            } else {
                paragraphLines.append(trimmed)
            }
        }
        flushParagraph()
        return blocks
    }

    static func parseInlineRuns(_ text: String) -> [UserAgreementInlineRun] {
        guard !text.isEmpty else { return [] }
        var runs: [UserAgreementInlineRun] = []
        var start = text.startIndex
        while start < text.endIndex {
            guard let openRange = text.range(of: "**", range: start..<text.endIndex) else {
                let tail = String(text[start..<text.endIndex]).replacingOccurrences(of: "`", with: "")
                if !tail.isEmpty { runs.append(UserAgreementInlineRun(text: tail, isBold: false)) }
                break
            }
            if openRange.lowerBound > start {
                let head = String(text[start..<openRange.lowerBound]).replacingOccurrences(of: "`", with: "")
                if !head.isEmpty { runs.append(UserAgreementInlineRun(text: head, isBold: false)) }
            }
            guard let closeRange = text.range(of: "**", range: openRange.upperBound..<text.endIndex) else {
                let rest = String(text[openRange.lowerBound..<text.endIndex]).replacingOccurrences(of: "`", with: "")
                if !rest.isEmpty { runs.append(UserAgreementInlineRun(text: rest, isBold: false)) }
                break
            }
            let boldText = String(text[openRange.upperBound..<closeRange.lowerBound]).replacingOccurrences(of: "`", with: "")
            if !boldText.isEmpty { runs.append(UserAgreementInlineRun(text: boldText, isBold: true)) }
            start = closeRange.upperBound
        }
        return runs
    }

    private static func readBundledText(name: String, ext: String) -> String {
        let candidates: [URL?] = [
            Bundle.main.url(forResource: name, withExtension: ext, subdirectory: "OmniCore/specs"),
            Bundle.main.url(forResource: name, withExtension: ext)
        ]
        for case let url? in candidates {
            if let text = try? String(contentsOf: url, encoding: .utf8) {
                return text
            }
        }
        return ""
    }

    private static func loadBundled() -> UserAgreementDocument {
        let meta = readBundledText(name: "user_agreement", ext: "json")
        let md = readBundledText(name: "terms_and_disclaimer", ext: "md")
        return loadFromStrings(metadataJSON: meta, markdown: md)
    }
}
