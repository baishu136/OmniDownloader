import SwiftUI

/// 支持平台与 yt-dlp 解析器参考名录（顶部列出与 Windows/Android 1.0 完全一致的 22 个核心平台）。
struct PlatformCatalogView: View {
    @Environment(\.dismiss) private var dismiss
    @AppStorage("omni.language") private var language = "system"
    @State private var query = ""

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    private let extractors: [String] = {
        guard let url = Bundle.main.url(forResource: "ytdlp-extractors", withExtension: "txt"),
              let text = try? String(contentsOf: url, encoding: .utf8) else { return [] }
        return text.components(separatedBy: .newlines).filter { !$0.isEmpty }
    }()

    private func engineBadge(_ site: String) -> String {
        switch site {
        case "哔哩哔哩", "抖音", "微博", "Pixiv", "X (Twitter)":
            return L("原生引擎")
        case "YouTube", "快手", "小红书", "TikTok", "Instagram", "Pinterest", "Facebook", "小黑盒":
            return L("网页验证")
        default:
            return L("通用/受限")
        }
    }

    var body: some View {
        OmniNavigationContainer {
            List {
                if query.isEmpty {
                    Section(
                        header: Text(L("常用平台（22 项）")),
                        footer: Text(L("iOS 使用原生与 WebKit 引擎，未内置 Python/yt-dlp；受登录、DRM 或签名限制的媒体可能无法下载。"))
                    ) {
                        ForEach(OmniPlatform.all, id: \.self) { site in
                            HStack(spacing: 10) {
                                Circle()
                                    .fill(OmniPlatform.dotColor(site))
                                    .frame(width: 8, height: 8)
                                Text(L(site))
                                    .font(.subheadline)
                                Spacer()
                                Text(engineBadge(site))
                                    .font(.caption2.weight(.medium))
                                    .foregroundColor(OmniPalette.secondary)
                                    .padding(.horizontal, 7)
                                    .padding(.vertical, 3)
                                    .background(OmniPalette.surfaceVariant, in: Capsule())
                            }
                        }
                    }
                }

                Section(header: Text("yt-dlp " + L("参考名录") + " · \(extractors.count)")) {
                    ForEach(extractors.filter { query.isEmpty || $0.localizedCaseInsensitiveContains(query) }, id: \.self) { item in
                        Text(item)
                            .font(.subheadline)
                    }
                }
            }
            .searchable(text: $query, prompt: L("搜索平台或解析器"))
            .navigationTitle(L("支持平台"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button(L("完成")) { dismiss() }
                }
            }
        }
        .omniLargeSheet()
    }
}
