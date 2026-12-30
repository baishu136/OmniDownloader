import SwiftUI

private actor ExtractorCatalog {
    static let shared = ExtractorCatalog()

    private lazy var names: [String] = {
        guard let url = Bundle.main.url(forResource: "ytdlp-extractors", withExtension: "txt"),
              let text = try? String(contentsOf: url, encoding: .utf8) else { return [] }
        return text.components(separatedBy: .newlines).filter { !$0.isEmpty }
    }()

    func matches(_ query: String) -> [String] {
        guard !Task.isCancelled else { return [] }
        if query.isEmpty { return names }
        return names.filter { $0.localizedCaseInsensitiveContains(query) }
    }
}

struct PlatformCatalogView: View {
    @Environment(\.dismiss) private var dismiss
    @AppStorage("omni.language") private var language = "system"
    @State private var query = ""
    @State private var extractors = [String]()

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    private var search: String { query.trimmingCharacters(in: .whitespacesAndNewlines) }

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
        let term = search
        let platforms = OmniPlatform.all.filter {
            term.isEmpty || $0.localizedCaseInsensitiveContains(term) || L($0).localizedCaseInsensitiveContains(term)
        }
        OmniNavigationContainer {
            List {
                if !platforms.isEmpty {
                    Section(
                        header: Text(term.isEmpty ? L("常用平台（22 项）") : L("平台") + " · \(platforms.count)"),
                        footer: Text(L("iOS 使用原生与 WebKit 引擎，未内置 Python/yt-dlp；受登录、DRM 或签名限制的媒体可能无法下载。"))
                    ) {
                        ForEach(platforms, id: \.self) { site in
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
                    ForEach(extractors, id: \.self) { item in
                        Text(item)
                            .font(.subheadline)
                    }
                }
            }
            .searchable(text: $query, prompt: L("搜索平台或解析器"))
            .task(id: term) {
                let matches = await ExtractorCatalog.shared.matches(term)
                guard !Task.isCancelled, search == term else { return }
                extractors = matches
            }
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
