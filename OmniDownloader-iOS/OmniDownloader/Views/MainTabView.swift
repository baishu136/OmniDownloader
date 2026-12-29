import SwiftUI
import UIKit

/// 原生 iOS TabView 主框架：系统毛玻璃底栏、SF Symbols、任务徽标与轻触觉反馈。
@MainActor
struct MainTabView: View {
    @EnvironmentObject private var manager: DownloadManager
    @EnvironmentObject private var settings: AppSettings
    @Environment(\.colorScheme) private var colorScheme
    @AppStorage("omni.language") private var language = "system"
    @State private var selection = 0
    @State private var showAgreementPrompt = false
    @State private var agreementIsUpdate = false

    private var agreementStatus: UserAgreementStatus {
        UserAgreementService.evaluateStatus(
            acceptedVersion: settings.acceptedUserAgreementVersion,
            acceptedSha256: settings.acceptedUserAgreementHash,
            current: UserAgreementService.current
        )
    }

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    private var activeCount: Int {
        manager.tasks.reduce(into: 0) { count, task in
            switch task.status {
            case .pending, .downloading, .processing: count += 1
            default: break
            }
        }
    }

    /// 以具体 RGB 注入 tint，确保运行时切换强调色立即刷新。
    private var liveTint: Color {
        if settings.accentColor == "system" {
            return colorScheme == .dark
                ? Color(red: 0xB3 / 255.0, green: 0xC5 / 255.0, blue: 1.0)
                : Color(red: 0x3B / 255.0, green: 0x5B / 255.0, blue: 0xDB / 255.0)
        }
        return Color(AccentPalette.derivedColors(hex: settings.accentColor, isDark: colorScheme == .dark).primary)
    }

    var body: some View {
        TabView(selection: $selection) {
            HomeView()
                .tabItem {
                    Label(L("首页"), systemImage: selection == 0 ? "house.fill" : "house")
                }
                .tag(0)

            BatchDownloadView()
                .tabItem {
                    Label(L("批量"), systemImage: "checklist")
                }
                .tag(1)

            TasksView()
                .tabItem {
                    Label(L("任务"), systemImage: selection == 2 ? "arrow.down.circle.fill" : "arrow.down.circle")
                }
                .badge(activeCount)
                .tag(2)

            SettingsView()
                .tabItem {
                    Label(L("设置"), systemImage: selection == 3 ? "gearshape.fill" : "gearshape")
                }
                .tag(3)
        }
        .tint(liveTint)
        .onChange(of: selection) { _ in
            OmniHaptics.selection()
            UIApplication.shared.sendAction(#selector(UIResponder.resignFirstResponder), to: nil, from: nil, for: nil)
        }
        .onReceive(NotificationCenter.default.publisher(for: .omniAnalyzeURL)) { _ in selection = 0 }
        .onReceive(NotificationCenter.default.publisher(for: .omniAnalyzeImages)) { _ in selection = 0 }
        .onReceive(NotificationCenter.default.publisher(for: .omniShowImages)) { _ in selection = 0 }
        .onOpenURL { url in
            let value: URL?
            if url.scheme == "omnidownloader",
               let raw = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems?.first(where: { $0.name == "url" })?.value {
                value = URL(string: raw)
            } else {
                value = url
            }
            guard let value = value, ["https", "http"].contains(value.scheme ?? "") else { return }
            selection = 0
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
}
