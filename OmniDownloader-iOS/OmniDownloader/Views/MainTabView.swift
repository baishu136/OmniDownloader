import SwiftUI
import UIKit

/// 三段式液态玻璃悬浮底栏主框架：解析 / 任务 / 设置（取消独立批量标签页与浮动加号按钮）。
@MainActor
struct MainTabView: View {
    @EnvironmentObject private var settings: AppSettings
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.verticalSizeClass) private var verticalSizeClass
    @AppStorage("omni.language") private var language = "system"
    @StateObject private var tabBarState = FloatingTabBarState()
    @State private var selection = 0
    @State private var visitedTabs: Set<Int> = [0]
    @State private var showAgreementPrompt = false
    @State private var agreementIsUpdate = false
    @Namespace private var tabNamespace

    private var agreementStatus: UserAgreementStatus {
        UserAgreementService.evaluateStatus(
            acceptedVersion: settings.acceptedUserAgreementVersion,
            acceptedSha256: settings.acceptedUserAgreementHash,
            current: UserAgreementService.current
        )
    }

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        ZStack(alignment: .bottom) {
            OmniPalette.background.ignoresSafeArea()

            // 首屏仅挂载解析页以加速冷启动；任务/设置页首次切入后常驻，保留滚动位置且快速连点可随时打断。
            ZStack {
                HomeView(onOpenTasks: { selectTab(1) })
                    .opacity(selection == 0 ? 1 : 0)
                    .allowsHitTesting(selection == 0)
                    .accessibilityHidden(selection != 0)

                if visitedTabs.contains(1) {
                    TasksView()
                        .opacity(selection == 1 ? 1 : 0)
                        .allowsHitTesting(selection == 1)
                        .accessibilityHidden(selection != 1)
                }

                if visitedTabs.contains(2) {
                    SettingsView()
                        .opacity(selection == 2 ? 1 : 0)
                        .allowsHitTesting(selection == 2)
                        .accessibilityHidden(selection != 2)
                }
            }
            .animation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion), value: selection)

            // 底部向上渐隐遮罩 + 单一居中三段式液态玻璃悬浮胶囊底栏
            if !tabBarState.isHidden {
                VStack(spacing: 0) {
                    Spacer(minLength: 0)
                    ZStack(alignment: .bottom) {
                        OmniBottomFadeScrim(height: 92)
                            .ignoresSafeArea(edges: .bottom)

                        FloatingLiquidTabBar(
                            selection: $selection,
                            namespace: tabNamespace,
                            language: language,
                            onSelect: selectTab
                        )
                        .padding(.horizontal, 20)
                        .padding(.bottom, verticalSizeClass == .compact ? 4 : 10)
                    }
                }
                .transition(
                    reduceMotion
                        ? .opacity
                        : .opacity.combined(with: .offset(y: 24))
                )
            }
        }
        .environmentObject(tabBarState)
        .tint(OmniPalette.primary)
        .animation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion), value: tabBarState.isHidden)
        .onReceive(NotificationCenter.default.publisher(for: .omniAnalyzeURL)) { _ in selectTab(0) }
        .onReceive(NotificationCenter.default.publisher(for: .omniAnalyzeImages)) { _ in selectTab(0) }
        .onReceive(NotificationCenter.default.publisher(for: .omniShowImages)) { _ in selectTab(0) }
        .onOpenURL { url in
            let value: URL?
            if url.scheme == "omnidownloader",
               let raw = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems?.first(where: { $0.name == "url" })?.value {
                value = URL(string: raw)
            } else {
                value = url
            }
            guard let value = value, ["https", "http"].contains(value.scheme ?? "") else { return }
            selectTab(0)
            NotificationCenter.default.post(name: .omniAnalyzeURL, object: value.absoluteString)
        }
        .onAppear {
            let status = agreementStatus
            if status != .accepted {
                agreementIsUpdate = status == .needsUpdateAcceptance
                showAgreementPrompt = true
            }
        }
        .overlay {
            if showAgreementPrompt {
                UserAgreementView(
                    document: UserAgreementService.current,
                    requireConsent: true,
                    isUpdate: agreementIsUpdate,
                    onAccept: {
                        let doc = UserAgreementService.current
                        settings.acceptUserAgreement(version: doc.version, sha256: doc.sha256)
                        showAgreementPrompt = false
                    }
                )
            }
        }
    }

    private func selectTab(_ index: Int) {
        guard selection != index else { return }
        visitedTabs.insert(index)
        OmniHaptics.selection()
        omniHideKeyboard()
        withAnimation(OmniMotion.resolve(OmniMotion.microSpring, reduceMotion: reduceMotion)) {
            selection = index
        }
    }
}

/// 独立观察聚合活跃计数的悬浮胶囊底栏，避免单任务进度刷新触发布局层重绘。
@MainActor
private struct FloatingLiquidTabBar: View {
    @Binding var selection: Int
    let namespace: Namespace.ID
    let language: String
    let onSelect: (Int) -> Void

    @ObservedObject private var aggregate = TaskProgressStore.shared.aggregate
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    private struct TabItem {
        let index: Int
        let titleKey: String
        let icon: String
        let activeIcon: String
        let accessibilityId: String
    }

    private let items: [TabItem] = [
        TabItem(index: 0, titleKey: "解析", icon: "link", activeIcon: "link", accessibilityId: "omni.tab.parse"),
        TabItem(index: 1, titleKey: "任务", icon: "arrow.down.circle", activeIcon: "arrow.down.circle.fill", accessibilityId: "omni.tab.tasks"),
        TabItem(index: 2, titleKey: "设置", icon: "gearshape", activeIcon: "gearshape.fill", accessibilityId: "omni.tab.settings")
    ]

    var body: some View {
        HStack(spacing: 4) {
            ForEach(items, id: \.index) { item in
                tabButton(for: item)
            }
        }
        .padding(5)
        .omniLiquidGlass(in: Capsule(), shadowRadius: 18, shadowY: 8)
        .fixedSize(horizontal: true, vertical: true)
    }

    private func tabButton(for item: TabItem) -> some View {
        let isSelected = selection == item.index
        return Button {
            onSelect(item.index)
        } label: {
            HStack(spacing: 6) {
                tabIcon(for: item, isSelected: isSelected)
                Text(L(item.titleKey))
                    .font(.system(size: 13, weight: isSelected ? .semibold : .medium))
                    .lineLimit(1)
            }
            .foregroundColor(isSelected ? OmniPalette.onPrimary : OmniPalette.secondary)
            .padding(.horizontal, 14)
            .frame(minWidth: 84, minHeight: 44, maxHeight: 44)
            .background(tabSelectionBackground(isSelected: isSelected))
            .contentShape(Capsule())
        }
        .buttonStyle(OmniFluidPressStyle(scale: 0.95))
        .accessibilityIdentifier(item.accessibilityId)
        .accessibilityLabel(L(item.titleKey))
        .accessibilityAddTraits(isSelected ? .isSelected : [])
    }

    @ViewBuilder
    private func tabSelectionBackground(isSelected: Bool) -> some View {
        if isSelected {
            Capsule()
                .fill(OmniPalette.primary)
                .matchedGeometryEffect(id: "omni.floating.tab.pill", in: namespace)
        }
    }

    private func tabIcon(for item: TabItem, isSelected: Bool) -> some View {
        ZStack(alignment: .topTrailing) {
            Image(systemName: isSelected ? item.activeIcon : item.icon)
                .font(.system(size: 15, weight: isSelected ? .semibold : .medium))
                .frame(width: 20, height: 20)

            if item.index == 1 {
                let badgeText = aggregate.activeCount > 99 ? "99+" : "\(aggregate.activeCount)"
                let badgeFg = isSelected ? OmniPalette.primary : OmniPalette.onPrimary
                let badgeBg = isSelected ? OmniPalette.onPrimary : OmniPalette.primary
                let badgeScale: CGFloat = aggregate.activeCount > 0 ? 1 : (reduceMotion ? 1 : 0.4)
                Text(badgeText)
                    .font(.system(size: 9.5, weight: .bold).monospacedDigit())
                    .foregroundColor(badgeFg)
                    .padding(.horizontal, 4.5)
                    .frame(minWidth: 15, minHeight: 15)
                    .background(badgeBg, in: Capsule())
                    .offset(x: 9, y: -6)
                    .scaleEffect(badgeScale)
                    .opacity(aggregate.activeCount > 0 ? 1 : 0)
                    .animation(OmniMotion.resolve(OmniMotion.microSpring, reduceMotion: reduceMotion), value: aggregate.activeCount)
                    .omniNumericTransition()
            }
        }
    }
}
