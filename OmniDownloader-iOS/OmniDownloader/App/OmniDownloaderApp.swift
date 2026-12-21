import SwiftUI

/// OmniDownloader iOS 1.0 原生应用程序入口
@main
@MainActor
struct OmniDownloaderApp: App {
    @UIApplicationDelegateAdaptor(OmniAppDelegate.self) private var appDelegate
    @Environment(\.scenePhase) private var scenePhase
    @StateObject private var downloadManager = DownloadManager.shared
    @StateObject private var appSettings = AppSettings.shared
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var launched = false

    var body: some Scene {
        WindowGroup {
            MainTabView()
                .preferredColorScheme(appSettings.preferredColorScheme)
                .environmentObject(downloadManager)
                .environmentObject(appSettings)
                .overlay {
                    if !launched {
                        LaunchOverlay()
                            .transition(.opacity)
                    }
                }
                .task {
                    // 首帧立即可用，仅做极短平滑淡出（120ms），避免启动等待。
                    withAnimation(reduceMotion ? nil : .easeOut(duration: 0.14)) {
                        launched = true
                    }
                    await AppUpdates.shared.check()
                }
                .onChange(of: scenePhase) { value in
                    if value == .active {
                        downloadManager.resumeForegroundProcessing()
                    }
                }
                .onAppear {
                    OmniPalette.applyAccent(appSettings.accentColor, amoled: appSettings.amoledEnabled)
                    _ = MediaSaver.shared
                }
        }
    }
}
