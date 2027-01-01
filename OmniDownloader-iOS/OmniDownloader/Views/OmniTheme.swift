import SwiftUI
import UIKit

/// 同心圆角常量：外卡片 16pt → 封面/内嵌容器 10pt → 胶囊/微控件 8pt。
enum OmniRadius {
    static let card: CGFloat = 16
    static let inner: CGFloat = 10
    static let control: CGFloat = 8
    static let hairline: CGFloat = 1.0 / max(1.0, UIScreen.main.scale)
}

/// FlClash 风格极简无彩色语义色板 + 低饱和克制语义色（浅色 / 深色 / AMOLED）。
enum OmniPalette {
    private static var currentAccentHex: String = AccentPalette.normalize(UserDefaults.standard.string(forKey: AppSettings.Keys.accentColor))
    private static var currentAmoled: Bool = UserDefaults.standard.bool(forKey: AppSettings.Keys.amoledEnabled)

    static func applyAccent(_ hex: String, amoled: Bool) {
        currentAccentHex = AccentPalette.normalize(hex)
        currentAmoled = amoled
        configureNativeAppearance()
    }

    private static func adaptive(_ light: UInt32, _ dark: UInt32) -> Color {
        Color(UIColor { traits in
            let value = traits.userInterfaceStyle == .dark ? dark : light
            return UIColor(red: CGFloat((value >> 16) & 255) / 255,
                           green: CGFloat((value >> 8) & 255) / 255,
                           blue: CGFloat(value & 255) / 255, alpha: 1)
        })
    }

    private static func adaptiveDynamic(_ resolver: @escaping (Bool) -> UIColor) -> Color {
        Color(UIColor { traits in resolver(traits.userInterfaceStyle == .dark) })
    }

    /// 默认采用高对比无彩色黑白反转；用户显式指定自定义强调色时尊重其配置。
    static let primary = adaptiveDynamic { isDark in
        if currentAccentHex == "system" {
            return isDark
                ? UIColor(red: 0xF4 / 255.0, green: 0xF4 / 255.0, blue: 0xF6 / 255.0, alpha: 1)
                : UIColor(red: 0x11 / 255.0, green: 0x11 / 255.0, blue: 0x13 / 255.0, alpha: 1)
        }
        return AccentPalette.derivedColors(hex: currentAccentHex, isDark: isDark).primary
    }

    static let onPrimary = adaptiveDynamic { isDark in
        if currentAccentHex == "system" {
            return isDark
                ? UIColor(red: 0x0E / 255.0, green: 0x0E / 255.0, blue: 0x10 / 255.0, alpha: 1)
                : UIColor.white
        }
        return AccentPalette.derivedColors(hex: currentAccentHex, isDark: isDark).onPrimary
    }

    static let primaryContainer = adaptiveDynamic { isDark in
        if currentAccentHex == "system" {
            return isDark
                ? UIColor(red: 0x26 / 255.0, green: 0x26 / 255.0, blue: 0x2B / 255.0, alpha: 1)
                : UIColor(red: 0xEC / 255.0, green: 0xEC / 255.0, blue: 0xEF / 255.0, alpha: 1)
        }
        return AccentPalette.derivedColors(hex: currentAccentHex, isDark: isDark).container
    }

    static let onPrimaryContainer = adaptiveDynamic { isDark in
        if currentAccentHex == "system" {
            return isDark
                ? UIColor(red: 0xF2 / 255.0, green: 0xF2 / 255.0, blue: 0xF5 / 255.0, alpha: 1)
                : UIColor(red: 0x18 / 255.0, green: 0x18 / 255.0, blue: 0x1B / 255.0, alpha: 1)
        }
        return AccentPalette.derivedColors(hex: currentAccentHex, isDark: isDark).onContainer
    }

    static let tertiary = adaptive(0x52525B, 0xA1A1AA)

    static let background = adaptiveDynamic { isDark in
        if isDark {
            return currentAmoled
                ? UIColor.black
                : UIColor(red: 0x0C / 255.0, green: 0x0C / 255.0, blue: 0x0E / 255.0, alpha: 1)
        }
        return UIColor(red: 0xF6 / 255.0, green: 0xF6 / 255.0, blue: 0xF7 / 255.0, alpha: 1)
    }

    static let surface = adaptiveDynamic { isDark in
        if isDark {
            return currentAmoled
                ? UIColor(red: 0x0B / 255.0, green: 0x0B / 255.0, blue: 0x0D / 255.0, alpha: 1)
                : UIColor(red: 0x15 / 255.0, green: 0x15 / 255.0, blue: 0x18 / 255.0, alpha: 1)
        }
        return UIColor.white
    }

    static let surfaceVariant = adaptiveDynamic { isDark in
        if isDark {
            return currentAmoled
                ? UIColor(red: 0x15 / 255.0, green: 0x15 / 255.0, blue: 0x18 / 255.0, alpha: 1)
                : UIColor(red: 0x20 / 255.0, green: 0x20 / 255.0, blue: 0x24 / 255.0, alpha: 1)
        }
        return UIColor(red: 0xEE / 255.0, green: 0xEE / 255.0, blue: 0xF1 / 255.0, alpha: 1)
    }

    static let onSurface = adaptive(0x111113, 0xF4F4F6)
    static let secondary = adaptive(0x66666E, 0x9898A2)

    /// 1px 半透明细线层级边界。
    static let hairline = adaptiveDynamic { isDark in
        if isDark {
            return UIColor.white.withAlphaComponent(currentAmoled ? 0.14 : 0.10)
        }
        return UIColor.black.withAlphaComponent(0.08)
    }

    /// 液态玻璃边缘高光细线。
    static let glassStroke = adaptiveDynamic { isDark in
        isDark
            ? UIColor.white.withAlphaComponent(0.16)
            : UIColor.black.withAlphaComponent(0.09)
    }

    static let outline = adaptiveDynamic { isDark in
        if isDark {
            return currentAmoled
                ? UIColor(red: 0x28 / 255.0, green: 0x28 / 255.0, blue: 0x2E / 255.0, alpha: 1)
                : UIColor(red: 0x30 / 255.0, green: 0x30 / 255.0, blue: 0x36 / 255.0, alpha: 1)
        }
        return UIColor(red: 0xD6 / 255.0, green: 0xD6 / 255.0, blue: 0xDC / 255.0, alpha: 1)
    }

    /// 克制低饱和语义色：仅用于已完成/暂停/失败状态标签、错误提示与删除高亮。
    static let success = adaptive(0x2D7A56, 0x62B88C)
    static let warning = adaptive(0x9A6B25, 0xD4A455)
    static let error = adaptive(0xB83B3B, 0xE06C6C)

    static func configureNativeAppearance() {
        let tintColor = UIColor(primary)
        UITableView.appearance().backgroundColor = .clear
        UITextView.appearance().backgroundColor = .clear
        UINavigationBar.appearance().tintColor = tintColor
    }
}

/// 1px 细线平面卡片（同心圆角，无投影）。
struct OmniCard: ViewModifier {
    var radius: CGFloat = OmniRadius.card
    var fill: Color = OmniPalette.surface

    func body(content: Content) -> some View {
        content
            .background(fill)
            .clipShape(RoundedRectangle(cornerRadius: radius, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: radius, style: .continuous)
                    .stroke(OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline))
            )
    }
}

/// 顶层悬浮液态玻璃材质（用于悬浮底栏、批量操作栏、Undo Toast；支持「液态玻璃材质」开关纯色降级）。
struct OmniLiquidGlass<S: InsettableShape>: ViewModifier {
    let shape: S
    var shadowRadius: CGFloat = 14
    var shadowY: CGFloat = 6
    @AppStorage(AppSettings.Keys.liquidGlassEnabled) private var liquidGlassEnabled = true
    @Environment(\.colorScheme) private var colorScheme

    func body(content: Content) -> some View {
        content
            .background {
                if liquidGlassEnabled {
                    shape
                        .fill(.ultraThinMaterial)
                        .overlay(
                            shape.fill(
                                colorScheme == .dark
                                    ? Color.white.opacity(0.03)
                                    : Color.white.opacity(0.52)
                            )
                        )
                } else {
                    shape.fill(OmniPalette.surface)
                }
            }
            .overlay(
                shape.strokeBorder(
                    settings.liquidGlassEnabled ? OmniPalette.glassStroke : OmniPalette.hairline,
                    lineWidth: max(0.66, OmniRadius.hairline)
                )
            )
            .shadow(
                color: Color.black.opacity(colorScheme == .dark ? 0.42 : 0.08),
                radius: shadowRadius,
                x: 0,
                y: shadowY
            )
    }
}

/// 底部向上柔和遮罩，确保列表内容在悬浮液态玻璃底栏下方自然隐入。
struct OmniBottomFadeScrim: View {
    var height: CGFloat = 96

    var body: some View {
        LinearGradient(
            stops: [
                .init(color: OmniPalette.background.opacity(0), location: 0.0),
                .init(color: OmniPalette.background.opacity(0.84), location: 0.58),
                .init(color: OmniPalette.background, location: 1.0)
            ],
            startPoint: .top,
            endPoint: .bottom
        )
        .frame(height: height)
        .allowsHitTesting(false)
        .accessibilityHidden(true)
    }
}

extension View {
    func omniCard(radius: CGFloat = OmniRadius.card, fill: Color = OmniPalette.surface) -> some View {
        modifier(OmniCard(radius: radius, fill: fill))
    }

    func omniLiquidGlass<S: InsettableShape>(
        in shape: S,
        shadowRadius: CGFloat = 14,
        shadowY: CGFloat = 6
    ) -> some View {
        modifier(OmniLiquidGlass(shape: shape, shadowRadius: shadowRadius, shadowY: shadowY))
    }

    @ViewBuilder func omniScrollBackground() -> some View { omniHideScrollBackground() }
    @ViewBuilder func omniTabBarVisibility() -> some View { omniHideTabBarOnPush() }
}

/// 极简无彩色滑动胶囊分段选择器（matchedGeometryEffect + microSpring）。
struct OmniTaskTabs: View {
    @Binding var selection: Int
    let titles: [String]
    @Namespace private var namespace
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        HStack(spacing: 3) {
            ForEach(Array(titles.enumerated()), id: \.offset) { index, title in
                let isSelected = selection == index
                Button {
                    guard selection != index else { return }
                    OmniHaptics.selection()
                    withAnimation(OmniMotion.resolve(OmniMotion.microSpring, reduceMotion: reduceMotion)) {
                        selection = index
                    }
                } label: {
                    ZStack {
                        if isSelected && reduceMotion {
                            Capsule().fill(OmniPalette.primary)
                        } else if isSelected {
                            Capsule()
                                .fill(OmniPalette.primary)
                                .matchedGeometryEffect(id: "omni.seg.pill", in: namespace)
                        }
                        Text(title)
                            .font(.caption.weight(isSelected ? .semibold : .medium))
                            .foregroundColor(isSelected ? OmniPalette.onPrimary : OmniPalette.secondary)
                            .lineLimit(1)
                            .minimumScaleFactor(0.82)
                            .padding(.horizontal, 10)
                            .omniNumericTransition()
                    }
                    .frame(maxWidth: .infinity, minHeight: 32, maxHeight: 32)
                    .contentShape(Capsule())
                }
                .buttonStyle(.plain)
                .accessibilityAddTraits(isSelected ? .isSelected : [])
            }
        }
        .padding(3)
        .frame(height: 38)
        .fixedSize(horizontal: false, vertical: true)
        .background(OmniPalette.surface, in: Capsule())
        .overlay(Capsule().stroke(OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline)))
    }
}
