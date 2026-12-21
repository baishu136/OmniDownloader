import SwiftUI

/// Windows 1.0 / Android 1.0 同款哑光金规格徽标判定规则。
enum FormatSpecBadges {
    static func goldBackground(dark: Bool) -> Color {
        dark
            ? Color(red: 0xF5 / 255.0, green: 0xC4 / 255.0, blue: 0x51 / 255.0, opacity: 0x26 / 255.0)
            : Color(red: 0xC9 / 255.0, green: 0x8A / 255.0, blue: 0x00 / 255.0, opacity: 0x28 / 255.0)
    }

    static func goldBorder(dark: Bool) -> Color {
        dark
            ? Color(red: 0xE0 / 255.0, green: 0xAE / 255.0, blue: 0x3B / 255.0, opacity: 0x55 / 255.0)
            : Color(red: 0xB0 / 255.0, green: 0x7A / 255.0, blue: 0x00 / 255.0, opacity: 0x6E / 255.0)
    }

    static func goldText(dark: Bool) -> Color {
        dark
            ? Color(red: 0xF7 / 255.0, green: 0xD8 / 255.0, blue: 0x7C / 255.0)
            : Color(red: 0x7A / 255.0, green: 0x4B / 255.0, blue: 0x00 / 255.0)
    }

    static func tierBadgeText(for format: FormatOption) -> String? {
        let shortEdge = min(format.width, format.height)
        if shortEdge >= 4320 { return "8K" }
        if shortEdge >= 3240 { return "6K" }
        if shortEdge >= 2880 { return "5K" }
        if shortEdge >= 2160 { return "4K" }
        let fid = format.formatId.lowercased()
        if fid.hasPrefix("bili_127_") || fid.hasPrefix("127-") { return "8K" }
        if fid.hasPrefix("bili_120_") || fid.hasPrefix("120-") { return "4K" }
        let upper = format.resolutionLabel.uppercased()
        if upper.contains("8K") || upper.contains("4320") { return "8K" }
        if upper.contains("6K") { return "6K" }
        if upper.contains("5K") { return "5K" }
        if upper.contains("4K") || upper.contains("2160") { return "4K" }
        return nil
    }

    static func neutralTierText(for format: FormatOption) -> String {
        let shortEdge = min(format.width, format.height)
        if shortEdge > 0 { return "\(shortEdge)p" }
        return format.resolutionLabel
    }

    static func codecBadgeTag(_ raw: String?) -> String {
        let v = (raw ?? "").lowercased()
        if v.hasPrefix("av01") || v == "av1" { return "AV1" }
        if v.hasPrefix("hev") || v.hasPrefix("hvc") || v.contains("hevc") || v.contains("265") { return "HEVC" }
        if v.hasPrefix("avc") || v.contains("264") { return "AVC" }
        if v.hasPrefix("vp9") || v.hasPrefix("vp09") { return "VP9" }
        return ""
    }

    static func premiumBadges(for format: FormatOption) -> [String] {
        var badges: [String] = []
        if let tier = tierBadgeText(for: format) {
            badges.append(tier)
        }
        let combined = "\(format.dynamicRange ?? "") \(format.note) \(format.resolutionLabel)".uppercased()
        let fid = format.formatId.lowercased()
        if combined.contains("DOLBY") || combined.contains("DOVI") || fid.hasPrefix("126-") || fid.hasPrefix("bili_126_") {
            badges.append("Dolby Vision")
        } else if combined.contains("HDR10+") {
            badges.append("HDR10+")
        } else if combined.contains("HLG") {
            badges.append("HLG")
        } else if fid.hasPrefix("125-") || fid.hasPrefix("bili_125_") ||
                    (!(format.dynamicRange ?? "").isEmpty && (format.dynamicRange ?? "").uppercased() != "SDR") ||
                    combined.contains("HDR") {
            badges.append("HDR")
        }

        let hiResExt = ["flac", "alac", "wav", "dsf", "ape"].contains(format.ext.lowercased())
        let hiResTokens = ["HI-RES", "HIRES", "HI RES", "无损", "LOSSLESS", "ATMOS", "24BIT", "96KHZ", "192KHZ", "FLAC", "ALAC", "臻彩", "高码率"]
        if hiResExt || (format.bitrateKbps ?? 0) >= 20_000 || hiResTokens.contains(where: { combined.contains($0) }) {
            badges.append("Hi-Res")
        }
        if format.fps >= 100 && badges.count < 3 {
            badges.append("\(format.fps)FPS")
        }
        return badges
    }

    static func audioPremiumBadges(for format: AudioFormat) -> [String] {
        format == .flac ? ["Hi-Res"] : []
    }
}

/// 哑光金规格标签视图。
struct GoldSpecBadge: View {
    let text: String
    @Environment(\.colorScheme) private var colorScheme

    var body: some View {
        let dark = colorScheme == .dark
        Text(text)
            .font(.system(size: 10, weight: .semibold))
            .tracking(0.24)
            .foregroundColor(FormatSpecBadges.goldText(dark: dark))
            .padding(.horizontal, 6)
            .padding(.vertical, 2)
            .background(FormatSpecBadges.goldBackground(dark: dark))
            .overlay(
                RoundedRectangle(cornerRadius: 4, style: .continuous)
                    .stroke(FormatSpecBadges.goldBorder(dark: dark), lineWidth: 0.6)
            )
            .clipShape(RoundedRectangle(cornerRadius: 4, style: .continuous))
    }
}
