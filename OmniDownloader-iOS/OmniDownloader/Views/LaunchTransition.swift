import SwiftUI

/// 极简启动遮罩：首帧后立即淡出，不再展示大尺寸品牌图标或阻塞交互。
struct LaunchOverlay: View {
    var body: some View {
        OmniPalette.background
            .ignoresSafeArea()
            .allowsHitTesting(false)
            .accessibilityHidden(true)
    }
}
