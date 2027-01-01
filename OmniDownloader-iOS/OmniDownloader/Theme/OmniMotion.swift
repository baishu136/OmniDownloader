import SwiftUI
import UIKit

/// OmniDownloader iOS 统一动效规范（FlClash 极简物理曲线 × 零过冲大转场 × 无障碍降级）。
/// 所有动效仅驱动 GPU 合成属性（opacity / offset / scaleEffect / clipShape / matchedGeometryEffect）。
enum OmniMotion {
    /// 大转场（Tab 切换、解析结果展开、合集分集抽屉、底部 Sheet、Undo Toast）：零过冲稳健减速。
    static let largeTransition = Animation.timingCurve(0.05, 0.7, 0.1, 1.0, duration: 0.30)

    /// 临界阻尼弹簧（用于需要自然物理收敛且禁止过冲的容器展开/收起）。
    static let criticalSpring = Animation.spring(response: 0.34, dampingFraction: 1.0, blendDuration: 0.12)

    /// 局部微交互（底栏选中胶囊、分段滑块、开关、多选栏浮出）：极克制微弹性，可随时打断。
    static let microSpring = Animation.spring(response: 0.34, dampingFraction: 0.86, blendDuration: 0.12)

    /// 按钮/卡片按压反馈：0.14s 非阻塞瞬时响应。
    static let press = Animation.timingCurve(0.2, 0.0, 0.0, 1.0, duration: 0.14)

    /// 系统「减弱动态效果」开启时的降级过渡（0.12s 纯透明度，禁用位移与缩放弹性）。
    static let reducedMotionFade = Animation.easeOut(duration: 0.12)

    // 兼容既有调用别称
    static let quick = press
    static let smooth = largeTransition
    static let sheet = largeTransition
    static let subtleFade = reducedMotionFade

    static func resolve(_ animation: Animation, reduceMotion: Bool) -> Animation {
        reduceMotion ? reducedMotionFade : animation
    }

    static func numeric(reduceMotion: Bool) -> Animation? {
        reduceMotion ? nil : microSpring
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

private struct TabIndexKey: EnvironmentKey {
    static let defaultValue = 0
}

extension EnvironmentValues {
    var omniTabIndex: Int {
        get { self[TabIndexKey.self] }
        set { self[TabIndexKey.self] = newValue }
    }
}

// 标签页会常驻。外部分享切回首页时，后台设置子页仍然在导航栈中。
@MainActor
final class FloatingTabBarState: ObservableObject {
    @Published private var hiddenDepth: [Int: Int] = [:]

    func isHidden(in tab: Int) -> Bool { hiddenDepth[tab, default: 0] > 0 }

    func pushHidden(in tab: Int) {
        hiddenDepth[tab, default: 0] += 1
    }

    func popHidden(in tab: Int) {
        guard let depth = hiddenDepth[tab] else { return }
        hiddenDepth[tab] = depth > 1 ? depth - 1 : nil
    }
}

private struct HideFloatingTabBarModifier: ViewModifier {
    @EnvironmentObject private var tabBarState: FloatingTabBarState
    @Environment(\.omniTabIndex) private var tabIndex
    @State private var hiddenTab: Int?

    func body(content: Content) -> some View {
        content
            .onAppear {
                guard hiddenTab == nil else { return }
                hiddenTab = tabIndex
                tabBarState.pushHidden(in: tabIndex)
            }
            .onDisappear {
                guard let tab = hiddenTab else { return }
                hiddenTab = nil
                tabBarState.popHidden(in: tab)
            }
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

/// 统一按压微缩反馈（0.95 缩放 + 0.14s 响应，非阻塞、可打断，遵循 Reduce Motion）。
struct OmniFluidPressStyle: ButtonStyle {
    var scale: CGFloat = 0.95
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.isEnabled) private var isEnabled

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .scaleEffect(configuration.isPressed && isEnabled && !reduceMotion ? scale : 1.0)
            .opacity(configuration.isPressed && isEnabled ? 0.84 : 1.0)
            .animation(OmniMotion.resolve(OmniMotion.press, reduceMotion: reduceMotion), value: configuration.isPressed)
    }
}

/// iPad / 横屏宽屏居中限宽容器，防止卡片在宽屏上无限拉伸。
struct OmniResponsiveContainer: ViewModifier {
    var maxWidth: CGFloat = 720

    func body(content: Content) -> some View {
        content
            .frame(maxWidth: maxWidth)
            .frame(maxWidth: .infinity)
    }
}

@available(iOS 17.0, *)
private struct OmniNumericTransition: ViewModifier {
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    func body(content: Content) -> some View {
        content.contentTransition(reduceMotion ? .identity : .numericText())
    }
}

extension View {
    /// 宽屏居中限宽适配（iPhone 满宽，iPad 分屏/横屏居中收敛）。
    func omniResponsiveWidth(_ maxWidth: CGFloat = 720) -> some View {
        modifier(OmniResponsiveContainer(maxWidth: maxWidth))
    }

    /// iOS 17+ 数值滚轮平滑过渡（百分比、速度、任务计数）。
    @ViewBuilder func omniNumericTransition() -> some View {
        if #available(iOS 17.0, *) {
            self.modifier(OmniNumericTransition())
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

    /// iOS 17+ 符号微弹反馈（切换状态、复制成功等）。
    @ViewBuilder func omniSymbolBounce<V: Equatable>(value: V) -> some View {
        if #available(iOS 17.0, *) {
            self.symbolEffect(.bounce, value: value)
        } else {
            self
        }
    }

    /// 跨版本隐藏根页面系统导航栏，避免在自定义大标题上方残留空白顶栏。
    @ViewBuilder func omniHideNavigationBar() -> some View {
        if #available(iOS 16.0, *) {
            self.toolbar(.hidden, for: .navigationBar)
        } else {
            self.navigationBarHidden(true)
        }
    }

    /// 二级页面推入时自动隐藏自定义悬浮底栏（并兼容系统 TabBar 隐藏）。
    @ViewBuilder func omniHideTabBarOnPush() -> some View {
        if #available(iOS 16.0, *) {
            self
                .toolbar(.hidden, for: .tabBar)
                .modifier(HideFloatingTabBarModifier())
        } else {
            self
                .modifier(HideFloatingTabBarModifier())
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
