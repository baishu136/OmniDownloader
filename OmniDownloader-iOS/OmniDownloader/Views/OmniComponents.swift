import SwiftUI
import UIKit
import WebKit
import ImageIO
import UniformTypeIdentifiers

/// 兼容旧调用的精致按压样式（委托至 0.95 缩放 + 0.14s 非阻塞按压曲线）。
struct OmniPressStyle: ButtonStyle {
    var cornerRadius: CGFloat = OmniRadius.control
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.isEnabled) private var enabled

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .scaleEffect(configuration.isPressed && enabled && !reduceMotion ? 0.95 : 1.0)
            .opacity(configuration.isPressed && enabled ? 0.84 : 1.0)
            .clipShape(RoundedRectangle(cornerRadius: cornerRadius, style: .continuous))
            .animation(OmniMotion.resolve(OmniMotion.press, reduceMotion: reduceMotion), value: configuration.isPressed)
    }
}

/// 统一主/次操作胶囊按钮（极简无彩色高对比反转 + 1px 细线）。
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
            .frame(maxWidth: .infinity, minHeight: 44)
            .foregroundColor(
                disabled
                    ? OmniPalette.onSurface.opacity(0.36)
                    : prominent ? (tonal ? OmniPalette.onPrimaryContainer : OmniPalette.onPrimary) : OmniPalette.onSurface
            )
            .background(
                disabled
                    ? OmniPalette.onSurface.opacity(0.08)
                    : prominent ? (tonal ? OmniPalette.primaryContainer : OmniPalette.primary) : OmniPalette.surfaceVariant,
                in: Capsule()
            )
            .overlay(
                Capsule()
                    .stroke(prominent && !tonal ? Color.clear : OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline))
            )
            .contentShape(Capsule())
        }
        .buttonStyle(OmniFluidPressStyle(scale: 0.95))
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

/// 远程图片异步加载器：内存缓存零闪烁命中 + 缩略图优先走低分辨率预览 URL + 后台 ImageIO 下采样。
struct OmniRemoteImage: View {
    let url: String
    var site: String = ""
    var previewUrl: String? = nil
    var preferThumbnail: Bool = true
    var maxPixelSize: Int = 360
    private struct Request: Equatable {
        let url: String
        let site: String
        let preview: String?
        let thumbnail: Bool
        let pixels: Int
    }

    @State private var loaded: (request: Request, image: UIImage)?
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private var requestCandidates: [String] {
        guard !url.isEmpty else { return [] }
        if preferThumbnail {
            let thumb = ImagePreviewPolicy.thumbnailURL(for: url, previewURL: previewUrl)
            if thumb != url { return [thumb, url] }
        }
        return [url]
    }

    private var cachedHit: UIImage? {
        for candidate in requestCandidates {
            if let hit = OmniImageCache.shared.cachedImage(for: candidate, maxPixelSize: maxPixelSize, site: site) {
                return hit
            }
        }
        return nil
    }

    var body: some View {
        let request = Request(url: url, site: site, preview: previewUrl, thumbnail: preferThumbnail, pixels: maxPixelSize)
        let displayImage = loaded?.request == request ? loaded?.image : cachedHit
        ZStack {
            OmniPalette.surfaceVariant
            if let displayImage = displayImage {
                Image(uiImage: displayImage)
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
        .task(id: request) {
            guard loaded?.request != request, !Task.isCancelled else { return }
            if let hit = displayImage {
                loaded = (request, hit)
                return
            }
            let candidates = requestCandidates
            loaded = nil
            if let decoded = await OmniImageCache.shared.load(candidates: candidates, site: site, maxPixelSize: maxPixelSize),
               !Task.isCancelled {
                withAnimation(reduceMotion ? nil : .easeOut(duration: 0.16)) {
                    loaded = (request, decoded)
                }
            }
        }
        .onDisappear { loaded = nil }
    }
}

struct MediaShareSheet: UIViewControllerRepresentable {
    let items: [Any]
    func makeUIViewController(context: Context) -> UIActivityViewController {
        UIActivityViewController(activityItems: items, applicationActivities: nil)
    }
    func updateUIViewController(_ controller: UIActivityViewController, context: Context) {}
}

// 保留稳定的资源 ID 和页码，避免每次滑动或勾选都复制整组图片。
struct IndexedPostImages: RandomAccessCollection {
    let resources: [PostImageResource]
    var startIndex: Int { resources.startIndex }
    var endIndex: Int { resources.endIndex }
    subscript(index: Int) -> (offset: Int, element: PostImageResource) {
        (index, resources[index])
    }

    func clampedIndex(_ index: Int) -> Int {
        Swift.max(startIndex, Swift.min(index, endIndex - 1))
    }
}

private enum PreviewPhase { case loading, ready, failed }

private struct ImagePreviewPage: View {
    let resource: PostImageResource
    let site: String
    @State private var phase: PreviewPhase = .loading
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private var placeholder: UIImage? {
        let thumbnail = ImagePreviewPolicy.thumbnailURL(for: resource.url, previewURL: resource.previewUrl)
        return OmniImageCache.shared.cachedImage(for: thumbnail, maxPixelSize: 360, site: site)
            ?? OmniImageCache.shared.cachedImage(for: resource.url, maxPixelSize: 360, site: site)
    }

    var body: some View {
        ZStack {
            Color.black
            if phase == .failed {
                VStack(spacing: 12) {
                    Text(OmniLocalization.text("图片暂时无法加载，请重试或下载原图。"))
                        .foregroundColor(.white)
                        .multilineTextAlignment(.center)
                    Button(OmniLocalization.text("重试")) { phase = .loading }
                        .buttonStyle(.borderedProminent)
                        .accessibilityIdentifier("omni.image.retry")
                }
                .padding()
            } else {
                PreviewWebView(resource: resource, site: site) { phase = $0 }
                    .opacity(phase == .ready ? 1 : 0)
                    .allowsHitTesting(phase == .ready)
                if phase == .loading {
                    if let image = placeholder {
                        Image(uiImage: image).resizable().scaledToFit().allowsHitTesting(false)
                    }
                    ProgressView().tint(.white).allowsHitTesting(false)
                }
            }
        }
        .animation(reduceMotion ? nil : .easeOut(duration: 0.14), value: phase)
    }
}

private struct PreviewWebView: UIViewRepresentable {
    let resource: PostImageResource
    let site: String
    let onPhase: (PreviewPhase) -> Void

    func makeUIView(context: Context) -> WKWebView {
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = .nonPersistent()
        configuration.defaultWebpagePreferences.allowsContentJavaScript = false
        let web = WKWebView(frame: .zero, configuration: configuration)
        web.isOpaque = false
        web.backgroundColor = .black
        web.scrollView.backgroundColor = .black
        web.navigationDelegate = context.coordinator
        return web
    }

    func updateUIView(_ web: WKWebView, context: Context) {
        guard context.coordinator.source != resource.url || context.coordinator.site != site else { return }
        context.coordinator.source = resource.url
        context.coordinator.site = site
        context.coordinator.task?.cancel()
        web.stopLoading()
        context.coordinator.task = Task { @MainActor [weak web] in
            do {
                guard let url = URL(string: resource.url), NativeMediaParser.safeURL(resource.url) else {
                    throw URLError(.badURL)
                }
                let (data, _) = try await OmniNetwork.data(url, site: site, timeout: 20)
                try Task.checkCancellation()
                guard let mime = await Self.contentType(for: data) else { throw URLError(.cannotDecodeContentData) }
                try Task.checkCancellation()
                guard let web = web else { return }
                web.load(data, mimeType: mime, characterEncodingName: "UTF-8", baseURL: URL(string: "https://localhost.invalid/")!)
            } catch {
                if !Task.isCancelled { onPhase(.failed) }
            }
        }
    }

    func makeCoordinator() -> Coordinator { Coordinator(onPhase: onPhase) }
    private nonisolated static func contentType(for data: Data) async -> String? {
        guard !Task.isCancelled, let source = CGImageSourceCreateWithData(data as CFData, nil),
              let type = CGImageSourceGetType(source) else { return nil }
        return UTType(type as String)?.preferredMIMEType
    }

    final class Coordinator: NSObject, WKNavigationDelegate {
        let onPhase: (PreviewPhase) -> Void
        var source: String?
        var site: String?
        var task: Task<Void, Never>?

        init(onPhase: @escaping (PreviewPhase) -> Void) { self.onPhase = onPhase }
        func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) { onPhase(.ready) }
        func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) { onPhase(.failed) }
        func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) { onPhase(.failed) }
        func webViewWebContentProcessDidTerminate(_ webView: WKWebView) { onPhase(.failed) }
    }
    static func dismantleUIView(_ web: WKWebView, coordinator: Coordinator) {
        coordinator.task?.cancel()
        web.navigationDelegate = nil
        web.stopLoading()
    }
}

struct ImageGallery: View {
    let resources: IndexedPostImages
    let site: String
    @Environment(\.presentationMode) private var presentation
    @State private var index: Int

    init(resources: [PostImageResource], site: String, start: Int) {
        let images = IndexedPostImages(resources: resources)
        self.resources = images
        self.site = site
        _index = State(initialValue: images.clampedIndex(start))
    }

    var body: some View {
        OmniNavigationContainer {
            TabView(selection: $index) {
                ForEach(resources, id: \.element.id) { i, resource in
                    Group {
                        if abs(i - resources.clampedIndex(index)) <= 1 {
                            ImagePreviewPage(resource: resource, site: site).id(resource.url)
                        } else {
                            Color.black
                        }
                    }
                    .tag(i)
                }
            }
            .tabViewStyle(.page(indexDisplayMode: .never))
            .background(Color.black.ignoresSafeArea())
            .navigationTitle("\(resources.isEmpty ? 0 : resources.clampedIndex(index) + 1) / \(resources.count)")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(OmniLocalization.text("关闭")) { presentation.wrappedValue.dismiss() }
                }
            }
            .onChange(of: resources.count) { _ in index = resources.clampedIndex(index) }
        }
    }
}
