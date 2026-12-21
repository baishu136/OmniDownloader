import Foundation

/// 重复文件自动处理策略（对齐 Android 1.0）。
public enum DuplicateFilePolicy: String, Codable, CaseIterable, Identifiable {
    case rename = "rename"
    case skip = "skip"
    case overwrite = "overwrite"

    public var id: String { rawValue }

    public var label: String {
        switch self {
        case .rename: return OmniLocalization.text("自动重命名")
        case .skip: return OmniLocalization.text("跳过已存在")
        case .overwrite: return OmniLocalization.text("覆盖原文件")
        }
    }

    public static func fromKey(_ raw: String?) -> DuplicateFilePolicy {
        switch (raw ?? "").trimmingCharacters(in: .whitespacesAndNewlines).lowercased() {
        case "skip": return .skip
        case "overwrite": return .overwrite
        default: return .rename
        }
    }

    /// 生成不冲突的唯一文件名：`base_1.ext` .. `base_9999.ext`。
    public static func uniqueURL(in directory: URL, baseName: String, ext: String) -> URL {
        let suffix = ext.isEmpty ? "" : ".\(ext)"
        let initial = directory.appendingPathComponent("\(baseName)\(suffix)")
        if !FileManager.default.fileExists(atPath: initial.path) {
            return initial
        }
        for index in 1...9999 {
            let candidate = directory.appendingPathComponent("\(baseName)_\(index)\(suffix)")
            if !FileManager.default.fileExists(atPath: candidate.path) {
                return candidate
            }
        }
        let stamp = Int(Date().timeIntervalSince1970 * 1000)
        return directory.appendingPathComponent("\(baseName)_\(stamp)\(suffix)")
    }
}
