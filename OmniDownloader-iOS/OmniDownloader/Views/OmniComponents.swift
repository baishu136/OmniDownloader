import SwiftUI
import UIKit
import WebKit
import ImageIO
import UniformTypeIdentifiers

/// 兼容旧调用的精致按压样式（委托至 OmniFluidPressStyle 语义）。
struct OmniPressStyle: ButtonStyle {
    var cornerRadius: CGFloat = 14
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.isEnabled) private var enabled

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .scaleEffect(configuration.isPressed && enabled && !reduceMotion ? 0.975 : 1.0)
            .opacity(configuration.isPressed && enabled ? 0.86 : 1.0)
            .clipShape(RoundedRectangle(cornerRadius: cornerRadius, style: .continuous))
            .animation(reduceMotion ? nil : OmniMotion.quick, value: configuration.isPressed)
    }
}

/// 统一主/次操作胶囊按钮，全面采用原生 SF Symbols。
struct OmniAction: View {
    let title: String
    let icon: String
    var prominent: Bool = false
    var disabled: Bool = false
    var tonal: Bool = false
    var action: () -> Void

    var body: some View {
        Button {
            OmniHaptics.lightTap()
            action()
        } label: {
            HStack(spacing: 6) {
                Image(systemName: icon)
                    .font(.subheadline.weight(.semibold))
                Text(title)
                    .font(.subheadline.weight(.semibold))
                    .lineLimit(1)
                    .minimumScaleFactor(0.8)
            }
            .padding(.horizontal, 14)
            .frame(maxWidth: .infinity, minHeight: 46)
            .foregroundColor(
                disabled
                    ? OmniPalette.onSurface.opacity(0.38)
                    : prominent ? (tonal ? OmniPalette.onPrimaryContainer : OmniPalette.onPrimary) : OmniPalette.onSurface
            )
            .background(
                disabled
                    ? OmniPalette.onSurface.opacity(0.10)
                    : prominent ? (tonal ? OmniPalette.primaryContainer : OmniPalette.primary) : OmniPalette.surfaceVariant,
                in: Capsule()
            )
            .contentShape(Capsule())
        }
        .buttonStyle(OmniFluidPressStyle(scale: 0.97))
        .disabled(disabled)
    }
}

/// 22 平台彩色圆点徽标流式布局（顺序严格对齐 Windows / Android 1.0，支持平滑折叠/展开）。
struct OmniPlatformChips: View {
    var sites: [String] = OmniPlatform.all
    var collapsible: Bool = true
    var collapsedCount: Int = 7
    @AppStorage("omni.language") private var language = "system"
    @State private var expanded = false
    @State private var width: CGFloat = 320
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    private var canCollapse: Bool { collapsible && sites.count > collapsedCount }
    private var visibleCount: Int { (!canCollapse || expanded) ? sites.count : collapsedCount }

    private func rows() -> [[Int]] {
        let font = UIFont.preferredFont(forTextStyle: .caption1)
        var result: [[Int]] = [[]], used: CGFloat = 0
        let indices = Array(0..<visibleCount) + (canCollapse ? [-1] : [])
        for index in indices {
            let text = index == -1 ? "" : L(sites[index])
            let natural = index == -1
                ? CGFloat(38)
                : (text as NSString).size(withAttributes: [.font: font]).width + 30
            let next = min(max(width, 60), natural)
            if used > 0 && used + 7 + next > width {
                result.append([])
                used = 0
            }
            result[result.count - 1].append(index)
            used += (used > 0 ? 7 : 0) + next
        }
        return result
    }

    var body: some View {
        let layout = rows()
        let rowHeight = UIFont.preferredFont(forTextStyle: .caption1).lineHeight + 12
        let totalHeight = CGFloat(layout.count) * rowHeight + CGFloat(max(0, layout.count - 1)) * 7

        GeometryReader { geometry in
            VStack(alignment: .leading, spacing: 7) {
                ForEach(Array(layout.enumerated()), id: \.offset) { _, row in
                    HStack(spacing: 7) {
                        ForEach(row, id: \.self) { index in
                            if index == -1 {
                                Button {
                                    OmniHaptics.selection()
                                    withAnimation(OmniMotion.resolve(OmniMotion.smooth, reduceMotion: reduceMotion)) {
                                        expanded.toggle()
                                    }
                                } label: {
                                    Image(systemName: expanded ? "chevron.up" : "ellipsis")
                                        .font(.caption.weight(.semibold))
                                        .foregroundColor(OmniPalette.secondary)
                                        .frame(width: 38, height: rowHeight)
                                        .background(OmniPalette.surfaceVariant, in: Capsule())
                                }
                                .buttonStyle(.plain)
                                .accessibilityLabel(L(expanded ? "收起平台" : "展开平台"))
                            } else {
                                HStack(spacing: 6) {
                                    Circle()
                                        .fill(OmniPlatform.dotColor(sites[index]))
                                        .frame(width: 6.5, height: 6.5)
                                    Text(L(sites[index]))
                                        .font(.caption.weight(.medium))
                                        .lineLimit(1)
                                }
                                .padding(.horizontal, 10)
                                .frame(height: rowHeight)
                                .foregroundColor(OmniPalette.secondary)
                                .background(OmniPalette.surfaceVariant.opacity(0.72), in: Capsule())
                            }
                        }
                    }
                }
            }
            .onAppear { width = max(1, geometry.size.width) }
            .onChange(of: geometry.size.width) { width = max(1, $0) }
        }
        .frame(height: totalHeight)
    }
}

/// 精简页面标题（用于弹出式视图内）。
struct OmniPageHeader: View {
    let title: String
    var back: (() -> Void)? = nil

    var body: some View {
        HStack(spacing: 12) {
            if let back = back {
                Button(action: back) {
                    Image(systemName: "chevron.left")
                        .font(.title3.weight(.semibold))
                        .frame(width: 36, height: 36)
                }
                .buttonStyle(OmniFluidPressStyle())
                .accessibilityLabel(OmniLocalization.text("返回"))
            }
            Text(title)
                .font(.title2.bold())
            Spacer()
        }
        .foregroundColor(OmniPalette.onSurface)
        .padding(.vertical, 4)
    }
}

/// 远程图片异步加载器：缩略图优先走低分辨率预览 URL（ImagePreviewPolicy），失败自动回退原图。
struct OmniRemoteImage: View {
    let url: String
    var site: String = ""
    var previewUrl: String? = nil
    var preferThumbnail: Bool = true
    @State private var image: UIImage?

    private var requestCandidates: [String] {
        guard !url.isEmpty else { return [] }
        if preferThumbnail {
            let thumb = ImagePreviewPolicy.thumbnailURL(for: url, previewURL: previewUrl)
            if thumb != url { return [thumb, url] }
        }
        return [url]
    }

    var body: some View {
        ZStack {
            OmniPalette.surfaceVariant
            if let image = image {
                Image(uiImage: image)
                    .resizable()
                    .scaledToFill()
                    .transition(.opacity)
            } else {
                Image(systemName: "photo")
                    .font(.body)
                    .foregroundColor(OmniPalette.secondary.opacity(0.6))
            }
        }
        .clipped()
        .task(id: "\(url)|\(previewUrl ?? "")|\(preferThumbnail)") {
            image = nil
            for candidate in requestCandidates {
                guard let address = URL(string: candidate), NativeMediaParser.safeURL(candidate) else { continue }
                let platform = site.isEmpty && (address.host ?? "").hasSuffix("pximg.net") ? "Pixiv" : site
                if let pair = try? await OmniNetwork.data(address, site: platform, timeout: 8),
                   !Task.isCancelled,
                   let decoded = UIImage(data: pair.0) {
                    withAnimation(.easeOut(duration: 0.16)) {
                        image = decoded
                    }
                    return
                }
            }
        }
    }
}

struct MediaShareSheet: UIViewControllerRepresentable {
    let items: [Any]
    func makeUIViewController(context: Context) -> UIActivityViewController {
        UIActivityViewController(activityItems: items, applicationActivities: nil)
    }
    func updateUIViewController(_ controller: UIActivityViewController, context: Context) {}
}

/// WebKit 沙箱无脚本渲染动态 GIF / 高清原图预览。
struct ImagePreviewPage: UIViewRepresentable {
    let resource: PostImageResource
    let site: String

    func makeUIView(context: Context) -> WKWebView {
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = .nonPersistent()
        configuration.defaultWebpagePreferences.allowsContentJavaScript = false
        let web = WKWebView(frame: .zero, configuration: configuration)
        web.isOpaque = false
        web.backgroundColor = .black
        web.scrollView.backgroundColor = .black
        return web
    }

    func updateUIView(_ web: WKWebView, context: Context) {
        guard context.coordinator.source != resource.url else { return }
        context.coordinator.source = resource.url
        context.coordinator.task?.cancel()
        if let url = URL(string: resource.url) {
            context.coordinator.task = Task { @MainActor in
                do {
                    let (data, _) = try await OmniNetwork.data(url, site: site, timeout: 20)
                    try Task.checkCancellation()
                    guard let source = CGImageSourceCreateWithData(data as CFData, nil),
                          let type = CGImageSourceGetType(source),
                          let mime = UTType(type as String)?.preferredMIMEType else {
                        throw OmniPlatform.error("NO_MEDIA", OmniLocalization.text("图片无法解码"))
                    }
                    web.load(data, mimeType: mime, characterEncodingName: "UTF-8", baseURL: URL(string: "https://localhost.invalid/")!)
                } catch is CancellationError {
                } catch {
                    web.loadHTMLString("<html><body style='color:white;background:black;font:17px sans-serif'>\(OmniLocalization.text("图片暂时无法加载，请重试或下载原图。"))</body></html>", baseURL: nil)
                }
            }
        }
    }

    func makeCoordinator() -> Coordinator { Coordinator() }
    final class Coordinator { var source = ""; var task: Task<Void, Never>? }
    static func dismantleUIView(_ web: WKWebView, coordinator: Coordinator) {
        coordinator.task?.cancel()
        web.stopLoading()
    }
}

struct ImageGallery: View {
    let resources: [PostImageResource]
    let site: String
    let start: Int
    @Environment(\.presentationMode) private var presentation
    @State private var index = 0

    var body: some View {
        OmniNavigationContainer {
            TabView(selection: $index) {
                ForEach(Array(resources.enumerated()), id: \.element.id) { i, resource in
                    ImagePreviewPage(resource: resource, site: site).tag(i)
                }
            }
            .tabViewStyle(.page(indexDisplayMode: .never))
            .background(Color.black.ignoresSafeArea())
            .navigationTitle("\(index + 1) / \(resources.count)")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(OmniLocalization.text("关闭")) { presentation.wrappedValue.dismiss() }
                }
            }
            .onAppear { index = start }
        }
    }
}
