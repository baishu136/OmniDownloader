import Foundation
import UIKit
import ImageIO

final class OmniImageCache {
    static let shared = OmniImageCache()

    private struct Flight {
        let id: UUID
        let task: Task<UIImage?, Never>
        var readers: Int
    }

    private enum Lookup {
        case cached(UIImage)
        case pending(Flight)
    }

    private let download: @Sendable (URL, String) async throws -> Data
    private let cache: NSCache<NSString, UIImage> = {
        let store = NSCache<NSString, UIImage>()
        store.countLimit = 180
        store.totalCostLimit = 48 * 1024 * 1024
        return store
    }()

    private let lock = NSLock()
    private var inFlight: [String: Flight] = [:]
    private var memoryObserver: NSObjectProtocol?

    init(download: @escaping @Sendable (URL, String) async throws -> Data = { url, platform in
        try await OmniNetwork.data(url, site: platform, timeout: 8).0
    }) {
        self.download = download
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

    static func cacheKey(url: String, maxPixelSize: Int, site: String = "") -> String {
        "\(maxPixelSize)|\(site.utf8.count):\(site)|\(url)"
    }

    func cachedImage(for url: String, maxPixelSize: Int, site: String = "") -> UIImage? {
        cache.object(forKey: Self.cacheKey(url: url, maxPixelSize: maxPixelSize, site: site) as NSString)
    }

    func store(_ image: UIImage, for url: String, maxPixelSize: Int, site: String = "") {
        let cost = Self.estimatedCost(of: image)
        cache.setObject(image, forKey: Self.cacheKey(url: url, maxPixelSize: maxPixelSize, site: site) as NSString, cost: cost)
    }

    func clear() {
        lock.lock()
        let pending = inFlight
        inFlight.removeAll()
        cache.removeAllObjects()
        lock.unlock()
        for flight in pending.values { flight.task.cancel() }
    }

    func load(candidates: [String], site: String, maxPixelSize: Int = 360) async -> UIImage? {
        for candidate in candidates {
            if let hit = cachedImage(for: candidate, maxPixelSize: maxPixelSize, site: site) {
                return hit
            }
        }
        for candidate in candidates {
            if Task.isCancelled { return nil }
            guard let address = URL(string: candidate), NativeMediaParser.safeURL(candidate) else { continue }
            let key = Self.cacheKey(url: candidate, maxPixelSize: maxPixelSize, site: site)
            let lookup = acquire(key: key) { [download] in
                let host = address.host?.lowercased() ?? ""
                let platform = site.isEmpty && (host == "pximg.net" || host.hasSuffix(".pximg.net")) ? "Pixiv" : site
                guard let data = try? await download(address, platform), !Task.isCancelled else { return nil }
                return Self.downsample(data: data, maxPixelSize: maxPixelSize)
            }
            let flight: Flight
            switch lookup {
            case .cached(let image): return image
            case .pending(let pending): flight = pending
            }
            let image = await withTaskCancellationHandler(operation: {
                await flight.task.value
            }, onCancel: {
                self.release(key: key, id: flight.id)
            })
            guard !Task.isCancelled else { return nil }
            if let image = image { return image }
        }
        return nil
    }

    private func acquire(key: String, work: @escaping @Sendable () async -> UIImage?) -> Lookup {
        lock.lock()
        defer { lock.unlock() }
        // 首次查缓存到拿锁之间，上一个请求可能已经写入并移出了 inFlight。
        if let image = cache.object(forKey: key as NSString) { return .cached(image) }
        if var existing = inFlight[key] {
            existing.readers += 1
            inFlight[key] = existing
            return .pending(existing)
        }
        let id = UUID()
        let task = Task.detached(priority: .utility) { [weak self] () -> UIImage? in
            guard !Task.isCancelled else { return nil }
            let image = await work()
            return self?.finish(image, key: key, id: id)
        }
        let flight = Flight(id: id, task: task, readers: 1)
        inFlight[key] = flight
        return .pending(flight)
    }

    // 共用封面只在最后一张卡片离屏时取消。旧请求不得清除同地址的新请求。
    private func release(key: String, id: UUID) {
        lock.lock()
        guard var flight = inFlight[key], flight.id == id else { lock.unlock(); return }
        flight.readers -= 1
        inFlight[key] = flight.readers == 0 ? nil : flight
        lock.unlock()
        if flight.readers == 0 { flight.task.cancel() }
    }

    private func finish(_ image: UIImage?, key: String, id: UUID) -> UIImage? {
        lock.lock()
        defer { lock.unlock() }
        guard inFlight[key]?.id == id else { return nil }
        inFlight.removeValue(forKey: key)
        if let image = image {
            cache.setObject(image, forKey: key as NSString, cost: Self.estimatedCost(of: image))
        }
        return image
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
        guard !Task.isCancelled, resolved > 0 else { return nil }
        remember(resolved, for: path)
        return resolved
    }

    private func remember(_ size: Int64, for path: String) {
        lock.lock()
        defer { lock.unlock() }
        if sizes.count >= 512 { sizes.removeAll() }
        sizes[path] = size
    }
}
