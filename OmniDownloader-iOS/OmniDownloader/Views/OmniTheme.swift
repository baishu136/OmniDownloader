import SwiftUI
import UIKit

/// OmniDownloader iOS 1.0 原生设计令牌与动态语义色板（对齐 Android 1.0 AccentPalette / AMOLED）。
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

    static let primary = adaptiveDynamic { isDark in
        if currentAccentHex == "system" {
            let value: UInt32 = isDark ? 0xB3C5FF : 0x3B5BDB
            return UIColor(red: CGFloat((value >> 16) & 255) / 255,
                           green: CGFloat((value >> 8) & 255) / 255,
                           blue: CGFloat(value & 255) / 255, alpha: 1)
        }
        return AccentPalette.derivedColors(hex: currentAccentHex, isDark: isDark).primary
    }

    static let onPrimary = adaptiveDynamic { isDark in
        if currentAccentHex == "system" {
            let value: UInt32 = isDark ? 0x0A2A6B : 0xFFFFFF
            return UIColor(red: CGFloat((value >> 16) & 255) / 255,
                           green: CGFloat((value >> 8) & 255) / 255,
                           blue: CGFloat(value & 255) / 255, alpha: 1)
        }
        return AccentPalette.derivedColors(hex: currentAccentHex, isDark: isDark).onPrimary
    }

    static let primaryContainer = adaptiveDynamic { isDark in
        if currentAccentHex == "system" {
            let value: UInt32 = isDark ? 0x2C4A9E : 0xDCE3FF
            return UIColor(red: CGFloat((value >> 16) & 255) / 255,
                           green: CGFloat((value >> 8) & 255) / 255,
                           blue: CGFloat(value & 255) / 255, alpha: 1)
        }
        return AccentPalette.derivedColors(hex: currentAccentHex, isDark: isDark).container
    }

    static let onPrimaryContainer = adaptiveDynamic { isDark in
        if currentAccentHex == "system" {
            let value: UInt32 = isDark ? 0xDCE3FF : 0x0A1A5C
            return UIColor(red: CGFloat((value >> 16) & 255) / 255,
                           green: CGFloat((value >> 8) & 255) / 255,
                           blue: CGFloat(value & 255) / 255, alpha: 1)
        }
        return AccentPalette.derivedColors(hex: currentAccentHex, isDark: isDark).onContainer
    }

    static let tertiary = adaptive(0x725572, 0xE1BAD9)

    static let background = adaptiveDynamic { isDark in
        if isDark {
            return currentAmoled
                ? UIColor.black
                : UIColor(red: 0x0E / 255.0, green: 0x10 / 255.0, blue: 0x14 / 255.0, alpha: 1)
        }
        return UIColor(red: 0xF5 / 255.0, green: 0xF5 / 255.0, blue: 0xF8 / 255.0, alpha: 1)
    }

    static let surface = adaptiveDynamic { isDark in
        if isDark {
            return currentAmoled
                ? UIColor(red: 0x0C / 255.0, green: 0x0C / 255.0, blue: 0x0F / 255.0, alpha: 1)
                : UIColor(red: 0x19 / 255.0, green: 0x1B / 255.0, blue: 0x22 / 255.0, alpha: 1)
        }
        return UIColor.white
    }

    static let surfaceVariant = adaptiveDynamic { isDark in
        if isDark {
            return currentAmoled
                ? UIColor(red: 0x16 / 255.0, green: 0x17 / 255.0, blue: 0x1C / 255.0, alpha: 1)
                : UIColor(red: 0x26 / 255.0, green: 0x28 / 255.0, blue: 0x31 / 255.0, alpha: 1)
        }
        return UIColor(red: 0xEB / 255.0, green: 0xEC / 255.0, blue: 0xF2 / 255.0, alpha: 1)
    }

    static let onSurface = adaptive(0x16181F, 0xECECF2)
    static let secondary = adaptive(0x5A5E6C, 0xA2A6B5)
    static let outline = adaptiveDynamic { isDark in
        if isDark {
            return currentAmoled
                ? UIColor(red: 0x2C / 255.0, green: 0x2E / 255.0, blue: 0x36 / 255.0, alpha: 1)
                : UIColor(red: 0x38 / 255.0, green: 0x3C / 255.0, blue: 0x47 / 255.0, alpha: 1)
        }
        return UIColor(red: 0xD2 / 255.0, green: 0xD4 / 255.0, blue: 0xDD / 255.0, alpha: 1)
    }
    static let success = adaptive(0x10B981, 0x4ADE80)
    static let warning = adaptive(0xD97706, 0xFBBF24)
    static let error = adaptive(0xDC2626, 0xFF8A80)

    static func configureNativeAppearance() {
        let accentUIColor = UIColor(primary)
        let tabAppearance = UITabBarAppearance()
        tabAppearance.configureWithDefaultBackground()
        tabAppearance.backgroundEffect = UIBlurEffect(style: .systemChromeMaterial)
        if currentAmoled {
            tabAppearance.backgroundColor = UIColor { traits in
                traits.userInterfaceStyle == .dark ? UIColor.black.withAlphaComponent(0.92) : UIColor.white.withAlphaComponent(0.88)
            }
        }
        tabAppearance.stackedLayoutAppearance.selected.iconColor = accentUIColor
        tabAppearance.stackedLayoutAppearance.selected.titleTextAttributes = [.foregroundColor: accentUIColor]
        UITabBar.appearance().standardAppearance = tabAppearance
        if #available(iOS 15.0, *) {
            UITabBar.appearance().scrollEdgeAppearance = tabAppearance
        }
        UITabBar.appearance().tintColor = accentUIColor
        UITableView.appearance().backgroundColor = .clear
        UITextView.appearance().backgroundColor = .clear

        // 同步刷新当前已挂载的 TabBar，避免修改强调色后需重启生效。
        DispatchQueue.main.async {
            for scene in UIApplication.shared.connectedScenes.compactMap({ $0 as? UIWindowScene }) {
                for window in scene.windows {
                    refreshTabBars(in: window, appearance: tabAppearance, tint: accentUIColor)
                }
            }
        }
    }

    private static func refreshTabBars(in view: UIView, appearance: UITabBarAppearance, tint: UIColor) {
        if let tabBar = view as? UITabBar {
            tabBar.standardAppearance = appearance
            if #available(iOS 15.0, *) {
                tabBar.scrollEdgeAppearance = appearance
            }
            tabBar.tintColor = tint
        }
        for child in view.subviews {
            refreshTabBars(in: child, appearance: appearance, tint: tint)
        }
    }
}

struct OmniCard: ViewModifier {
    var radius: CGFloat = 18
    func body(content: Content) -> some View {
        content
            .background(OmniPalette.surface)
            .clipShape(RoundedRectangle(cornerRadius: radius, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: radius, style: .continuous)
                    .stroke(OmniPalette.outline.opacity(0.45), lineWidth: 0.5)
            )
    }
}

extension View {
    func omniCard(radius: CGFloat = 18) -> some View { modifier(OmniCard(radius: radius)) }
    @ViewBuilder func omniScrollBackground() -> some View { omniHideScrollBackground() }
    @ViewBuilder func omniTabBarVisibility() -> some View { omniHideTabBarOnPush() }
}

/// 滑动胶囊分段选择器（使用 matchedGeometryEffect 实现 Apple 原生丝滑滑动指示器）。
struct OmniTaskTabs: View {
    @Binding var selection: Int
    let titles: [String]
    @Namespace private var namespace
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        HStack(spacing: 4) {
            ForEach(Array(titles.enumerated()), id: \.offset) { index, title in
                let isSelected = selection == index
                Button {
                    guard selection != index else { return }
                    OmniHaptics.selection()
                    withAnimation(OmniMotion.resolve(OmniMotion.smooth, reduceMotion: reduceMotion)) {
                        selection = index
                    }
                } label: {
                    ZStack {
                        if isSelected {
                            Capsule()
                                .fill(OmniPalette.surface)
                                .shadow(color: Color.black.opacity(0.06), radius: 3, x: 0, y: 1)
                                .matchedGeometryEffect(id: "omni.seg.pill", in: namespace)
                        }
                        Text(title)
                            .font(.subheadline.weight(isSelected ? .semibold : .medium))
                            .foregroundColor(isSelected ? OmniPalette.onSurface : OmniPalette.secondary)
                            .lineLimit(1)
                            .minimumScaleFactor(0.8)
                            .padding(.horizontal, 10)
                            .omniNumericTransition()
                    }
                    .frame(maxWidth: .infinity, minHeight: 34, maxHeight: 34)
                    .contentShape(Capsule())
                }
                .buttonStyle(.plain)
                .accessibilityAddTraits(isSelected ? .isSelected : [])
            }
        }
        .padding(4)
        .frame(height: 42)
        .fixedSize(horizontal: false, vertical: true)
        .background(OmniPalette.surfaceVariant, in: Capsule())
    }
}
