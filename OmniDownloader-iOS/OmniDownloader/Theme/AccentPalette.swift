import SwiftUI
import UIKit

/// 强调色预设与动态衍生色板（完全对齐 Android 1.0 AccentPalette）。
enum AccentPalette {
    struct Preset: Identifiable, Equatable {
        let key: String
        let previewHex: String
        let isSystem: Bool
        var id: String { key }
    }

    static let presets: [Preset] = [
        Preset(key: "system", previewHex: "#3B5BDB", isSystem: true),
        Preset(key: "#3B5BDB", previewHex: "#3B5BDB", isSystem: false),
        Preset(key: "#0078D4", previewHex: "#0078D4", isSystem: false),
        Preset(key: "#8B5CF6", previewHex: "#8B5CF6", isSystem: false),
        Preset(key: "#E11D48", previewHex: "#E11D48", isSystem: false),
        Preset(key: "#059669", previewHex: "#059669", isSystem: false),
        Preset(key: "#D97706", previewHex: "#D97706", isSystem: false),
        Preset(key: "#EC4899", previewHex: "#EC4899", isSystem: false),
        Preset(key: "#0891B2", previewHex: "#0891B2", isSystem: false)
    ]

    static func normalize(_ raw: String?) -> String {
        let trimmed = (raw ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.isEmpty || trimmed.caseInsensitiveCompare("system") == .orderedSame || trimmed.caseInsensitiveCompare("auto") == .orderedSame {
            return "system"
        }
        let hex = trimmed.hasPrefix("#") ? String(trimmed.dropFirst()) : trimmed
        let rgb: String
        if hex.count == 6 {
            rgb = hex
        } else if hex.count == 8 {
            rgb = String(hex.dropFirst(2))
        } else {
            return "system"
        }
        let valid = rgb.allSatisfy { ch in
            ("0"..."9").contains(ch) || ("a"..."f").contains(ch) || ("A"..."F").contains(ch)
        }
        return valid ? "#\(rgb.uppercased())" : "system"
    }

    static func isValidHexInput(_ raw: String) -> Bool {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return false }
        let hex = trimmed.hasPrefix("#") ? String(trimmed.dropFirst()) : trimmed
        guard hex.count == 6 || hex.count == 8 else { return false }
        return hex.allSatisfy { ("0"..."9").contains($0) || ("a"..."f").contains($0) || ("A"..."F").contains($0) }
    }

    static func rgb(fromHex hex: String) -> (r: CGFloat, g: CGFloat, b: CGFloat)? {
        let clean = normalize(hex)
        guard clean != "system", clean.hasPrefix("#"), clean.count == 7,
              let value = UInt32(clean.dropFirst(), radix: 16) else { return nil }
        return (
            r: CGFloat((value >> 16) & 0xFF) / 255.0,
            g: CGFloat((value >> 8) & 0xFF) / 255.0,
            b: CGFloat(value & 0xFF) / 255.0
        )
    }

    static func color(fromHex hex: String) -> Color {
        guard let c = rgb(fromHex: hex) else { return Color(UIColor(red: 0x3B / 255.0, green: 0x5B / 255.0, blue: 0xDB / 255.0, alpha: 1)) }
        return Color(red: c.r, green: c.g, blue: c.b)
    }

    /// 相对亮度近似（用于前景对比度与浅色强调色自动压深）。
    static func luminance(r: CGFloat, g: CGFloat, b: CGFloat) -> CGFloat {
        0.2126 * r + 0.7152 * g + 0.0722 * b
    }

    static func lerp(_ a: (r: CGFloat, g: CGFloat, b: CGFloat), _ b: (r: CGFloat, g: CGFloat, b: CGFloat), t: CGFloat) -> (r: CGFloat, g: CGFloat, b: CGFloat) {
        let k = min(1, max(0, t))
        return (a.r + (b.r - a.r) * k, a.g + (b.g - a.g) * k, a.b + (b.b - a.b) * k)
    }

    static func uiColor(_ c: (r: CGFloat, g: CGFloat, b: CGFloat), alpha: CGFloat = 1) -> UIColor {
        UIColor(red: c.r, green: c.g, blue: c.b, alpha: alpha)
    }

    /// 计算主色、容器色及其前景反色（保证深浅两套主题都具备清晰对比度）。
    static func derivedColors(hex: String, isDark: Bool) -> (primary: UIColor, onPrimary: UIColor, container: UIColor, onContainer: UIColor) {
        let base: (r: CGFloat, g: CGFloat, b: CGFloat) = rgb(fromHex: hex) ?? (0x3B / 255.0, 0x5B / 255.0, 0xDB / 255.0)
        let black: (r: CGFloat, g: CGFloat, b: CGFloat) = (0, 0, 0)
        let white: (r: CGFloat, g: CGFloat, b: CGFloat) = (1, 1, 1)
        let darkInk: (r: CGFloat, g: CGFloat, b: CGFloat) = (0x10 / 255.0, 0x13 / 255.0, 0x18 / 255.0)

        if isDark {
            let primary = lerp(base, white, t: 0.42)
            let container = lerp(base, black, t: 0.48)
            let onPrimary = luminance(r: primary.r, g: primary.g, b: primary.b) > 0.45 ? darkInk : white
            let onContainer = lerp(base, white, t: 0.78)
            return (uiColor(primary), uiColor(onPrimary), uiColor(container), uiColor(onContainer))
        } else {
            var primary = base
            for _ in 0..<6 where luminance(r: primary.r, g: primary.g, b: primary.b) > 0.36 {
                primary = lerp(primary, black, t: 0.14)
            }
            let container = lerp(base, white, t: 0.84)
            let onPrimary = luminance(r: primary.r, g: primary.g, b: primary.b) > 0.45 ? darkInk : white
            let onContainer = lerp(base, black, t: 0.56)
            return (uiColor(primary), uiColor(onPrimary), uiColor(container), uiColor(onContainer))
        }
    }
}
