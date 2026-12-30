import Foundation
import UIKit
import ImageIO

/// 远程图片内存缓存与后台下采样管线：
/// - 使用 NSCache 按解码后像素字节限额自动回收并响应系统内存告警；
/// - 合并同一 URL 的并发请求，避免合集/多卡重复下载同一封面；
/// - 后台线程经 ImageIO 按目标像素尺寸直接下采样并预解码，消除主线程全尺寸解码卡顿。
final class OmniImageCache {
    static let shared = OmniImageCache()

    private let cache: NSCache<NSString, UIImage> = {
        let store = NSCache<NSString, UIImage>()
        store.countLimit = 180
        store.totalCostLimit = 48 * 1024 * 1024
        return store
    }()

    private let lock = NSLock()
    private var inFlight: [String: Task<UIImage?, Never>] = [:]
    private var memoryObserver: NSObjectProtocol?

    init() {
        memoryObserver = NotificationCenter.default.addObserver(
            forName: UIApplication.didReceiveMemoryWarningNotification,
            object: nil,
            queue: nil
        ) { [weak self] _ in
            self?.clear()
        }
    }

    deinit {
        if let observer = memoryObserver {
            NotificationCenter.default.removeObserver(observer)
        }
    }

    static func cacheKey(url: String, maxPixelSize: Int) -> String {
        "\(maxPixelSize)|\(url)"
    }

    func cachedImage(for url: String, maxPixelSize: Int) -> UIImage? {
        cache.object(forKey: Self.cacheKey(url: url, maxPixelSize: maxPixelSize) as NSString)
    }

    func store(_ image: UIImage, for url: String, maxPixelSize: Int) {
        let cost = Self.estimatedCost(of: image)
        cache.setObject(image, forKey: Self.cacheKey(url: url, maxPixelSize: maxPixelSize) as NSString, cost: cost)
    }

    func clear() {
        cache.removeAllObjects()
    }

    func load(candidates: [String], site: String, maxPixelSize: Int = 360) async -> UIImage? {
        for candidate in candidates {
            if let hit = cachedImage(for: candidate, maxPixelSize: maxPixelSize) {
                return hit
            }
        }
        for candidate in candidates {
            if Task.isCancelled { return nil }
            guard let address = URL(string: candidate), NativeMediaParser.safeURL(candidate) else { continue }
            let key = Self.cacheKey(url: candidate, maxPixelSize: maxPixelSize)
            let task = fetchTask(forKey: key) {
                let platform = site.isEmpty && (address.host ?? "").hasSuffix("pximg.net") ? "Pixiv" : site
                guard let pair = try? await OmniNetwork.data(address, site: platform, timeout: 8) else {
                    return nil
                }
                return Self.downsample(data: pair.0, maxPixelSize: maxPixelSize)
            }
            if let decoded = await task.value {
                return decoded
            }
        }
        return nil
    }

    private func fetchTask(forKey key: String, work: @escaping @Sendable () async -> UIImage?) -> Task<UIImage?, Never> {
        lock.lock()
        if let existing = inFlight[key] {
            lock.unlock()
            return existing
        }
        let task = Task.detached(priority: .utility) { [weak self] () -> UIImage? in
            let decoded = await work()
            if let self = self {
                if let image = decoded {
                    self.cache.setObject(image, forKey: key as NSString, cost: Self.estimatedCost(of: image))
                }
                self.lock.lock()
                self.inFlight.removeValue(forKey: key)
                self.lock.unlock()
            }
            return decoded
        }
        inFlight[key] = task
        lock.unlock()
        return task
    }

    static func downsample(data: Data, maxPixelSize: Int) -> UIImage? {
        guard !data.isEmpty else { return nil }
        let sourceOptions: [CFString: Any] = [kCGImageSourceShouldCache: false]
        guard let source = CGImageSourceCreateWithData(data as CFData, sourceOptions as CFDictionary) else {
            return UIImage(data: data)
        }
        if maxPixelSize > 0 {
            let thumbOptions: [CFString: Any] = [
                kCGImageSourceCreateThumbnailFromImageAlways: true,
                kCGImageSourceShouldCacheImmediately: true,
                kCGImageSourceCreateThumbnailWithTransform: true,
                kCGImageSourceThumbnailMaxPixelSize: max(64, maxPixelSize)
            ]
            if let cgImage = CGImageSourceCreateThumbnailAtIndex(source, 0, thumbOptions as CFDictionary) {
                return UIImage(cgImage: cgImage)
            }
        }
        let fullOptions: [CFString: Any] = [kCGImageSourceShouldCacheImmediately: true]
        if let cgImage = CGImageSourceCreateImageAtIndex(source, 0, fullOptions as CFDictionary) {
            return UIImage(cgImage: cgImage)
        }
        return UIImage(data: data)
    }

    private static func estimatedCost(of image: UIImage) -> Int {
        if let cg = image.cgImage {
            return max(1, cg.bytesPerRow * cg.height)
        }
        return max(1, Int(image.size.width * image.size.height * image.scale * image.scale * 4))
    }
}

/// 已完成任务本地文件字节数异步缓存，避免滚动时在主线程同步调用 FileManager.attributesOfItem。
final class TaskFileSizeCache {
    static let shared = TaskFileSizeCache()

    private let lock = NSLock()
    private var sizes: [String: Int64] = [:]

    func cachedSize(for path: String) -> Int64? {
        lock.lock()
        defer { lock.unlock() }
        return sizes[path]
    }

    func invalidate(_ path: String?) {
        guard let path = path, !path.isEmpty else { return }
        lock.lock()
        sizes.removeValue(forKey: path)
        lock.unlock()
    }

    func resolve(path: String) async -> Int64? {
        if let hit = cachedSize(for: path) {
            return hit > 0 ? hit : nil
        }
        let resolved: Int64 = await Task.detached(priority: .utility) {
            guard let attrs = try? FileManager.default.attributesOfItem(atPath: path),
                  let size = attrs[.size] as? Int64, size > 0 else {
                return 0
            }
            return size
        }.value
        lock.lock()
        if sizes.count >= 512 { sizes.removeAll() }
        sizes[path] = resolved
        lock.unlock()
        return resolved > 0 ? resolved : nil
    }
}
