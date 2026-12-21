import SwiftUI
import UIKit

/// OmniDownloader iOS 1.0 统一动效规范与渐进增强工具。
/// - 主语言：Apple Fluid Interfaces 零过冲物理弹簧，可随时打断。
/// - 全局响应系统“减少动态效果”（accessibilityReduceMotion）。
enum OmniMotion {
    static let quick = Animation.interactiveSpring(response: 0.26, dampingFraction: 0.88, blendDuration: 0.12)
    static let smooth = Animation.spring(response: 0.36, dampingFraction: 0.86, blendDuration: 0.15)
    static let sheet = Animation.spring(response: 0.40, dampingFraction: 0.88, blendDuration: 0.15)
    static let subtleFade = Animation.easeOut(duration: 0.16)

    static func resolve(_ animation: Animation, reduceMotion: Bool) -> Animation? {
        reduceMotion ? subtleFade : animation
    }

    static func numeric(reduceMotion: Bool) -> Animation? {
        reduceMotion ? nil : smooth
    }
}

/// 跨版本轻触觉反馈封装（不依赖 iOS 17 专有 API）。
enum OmniHaptics {
    static func selection() {
        let generator = UISelectionFeedbackGenerator()
        generator.selectionChanged()
    }

    static func lightTap() {
        let generator = UIImpactFeedbackGenerator(style: .light)
        generator.impactOccurred()
    }

    static func success() {
        let generator = UINotificationFeedbackGenerator()
        generator.notificationOccurred(.success)
    }

    static func warning() {
        let generator = UINotificationFeedbackGenerator()
        generator.notificationOccurred(.warning)
    }
}

/// 兼容 iOS 15 的轻量导航容器：iOS 16+ 使用 NavigationStack，iOS 15 使用 NavigationView(.stack)。
struct OmniNavigationContainer<Content: View>: View {
    @ViewBuilder let content: () -> Content

    var body: some View {
        if #available(iOS 16.0, *) {
            NavigationStack {
                content()
            }
        } else {
            NavigationView {
                content()
            }
            .navigationViewStyle(.stack)
        }
    }
}

/// 精致原生按压微缩反馈（零过冲弹簧 + 柔和透明度变化）。
struct OmniFluidPressStyle: ButtonStyle {
    var scale: CGFloat = 0.97
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.isEnabled) private var isEnabled

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .scaleEffect(configuration.isPressed && isEnabled && !reduceMotion ? scale : 1.0)
            .opacity(configuration.isPressed && isEnabled ? 0.86 : 1.0)
            .animation(reduceMotion ? nil : OmniMotion.quick, value: configuration.isPressed)
    }
}

extension View {
    /// iOS 17+ 数值滚轮平滑过渡（百分比、速度、任务计数）。
    @ViewBuilder func omniNumericTransition() -> some View {
        if #available(iOS 17.0, *) {
            self.contentTransition(.numericText())
        } else {
            self
        }
    }

    /// iOS 16+ 隐藏 ScrollView/List 默认背景以透出自定义底色。
    @ViewBuilder func omniHideScrollBackground() -> some View {
        if #available(iOS 16.0, *) {
            self.scrollContentBackground(.hidden)
        } else {
            self
        }
    }

    /// iOS 16+ 多档位可拖拽 Sheet，默认半屏展开、上拉全屏。
    @ViewBuilder func omniMediumLargeSheet() -> some View {
        if #available(iOS 16.0, *) {
            self.presentationDetents([.medium, .large])
                .presentationDragIndicator(.visible)
        } else {
            self
        }
    }

    /// iOS 16+ 仅允许全屏高度并显示拖拽指示条。
    @ViewBuilder func omniLargeSheet() -> some View {
        if #available(iOS 16.0, *) {
            self.presentationDetents([.large])
                .presentationDragIndicator(.visible)
        } else {
            self
        }
    }

    /// iOS 17+ 符号微弹反馈（切换 Tab、复制成功等）。
    @ViewBuilder func omniSymbolBounce<V: Equatable>(value: V) -> some View {
        if #available(iOS 17.0, *) {
            self.symbolEffect(.bounce, value: value)
        } else {
            self
        }
    }

    /// iOS 16+ 列表进入二级页时自动隐藏底栏。
    @ViewBuilder func omniHideTabBarOnPush() -> some View {
        if #available(iOS 16.0, *) {
            self.toolbar(.hidden, for: .tabBar)
        } else {
            self
        }
    }

    /// iOS 16+ 滚动关闭键盘交互。
    @ViewBuilder func omniScrollDismissKeyboard() -> some View {
        if #available(iOS 16.0, *) {
            self.scrollDismissesKeyboard(.interactively)
        } else {
            self
        }
    }

    /// 跨版本收起当前输入焦点键盘。
    func omniHideKeyboard() {
        UIApplication.shared.sendAction(#selector(UIResponder.resignFirstResponder), to: nil, from: nil, for: nil)
    }
}
