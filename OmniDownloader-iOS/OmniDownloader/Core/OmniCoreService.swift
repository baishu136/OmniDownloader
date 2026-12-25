import Foundation

/// iOS 统一底层核心服务门面：对齐 Windows / Android 规范、插件引擎与熔断保护。
public final class OmniCoreService {
    public static let shared = OmniCoreService()

    public let specs: OmniCoreSpecs
    public let store: OmniPluginStore
    public let runtime: OmniPluginRuntime
    public let breaker: OmniCircuitBreaker

    public init(
        specs: OmniCoreSpecs = .makeDefault(),
        store: OmniPluginStore = .makeDefault(),
        runtime: OmniPluginRuntime = .makeDefault()
    ) {
        self.specs = specs
        self.store = store
        self.runtime = runtime
        self.breaker = OmniCircuitBreaker(specs: specs)
    }

    public func reload() {
        specs.reload()
        store.reload()
        breaker.reset()
    }

    private func analyzeBudgetSec() -> TimeInterval {
        let single = specs.pluginTimeoutSec()
        return max(single, min(single * 2.0, 25.0))
    }

    public func applyBeforeAnalyze(_ rawUrl: String, platform: String) async -> String {
        var current = rawUrl
        let deadline = Date().addingTimeInterval(analyzeBudgetSec())
        var seen = Set<String>()
        let matched = (store.matchingPlugins(url: current, platform: platform, capability: "normalizeUrl")
            + store.matchingPlugins(url: current, platform: platform, capability: "beforeAnalyze"))
            .filter { seen.insert($0.id).inserted }
        for plugin in matched {
            if Task.isCancelled { break }
            let remaining = deadline.timeIntervalSinceNow
            guard remaining > 0 else { break }
            guard plugin.kind == "js", !breaker.isOpen(site: platform, resolverId: "plugin:\(plugin.id)") else { continue }
            let hookName = (plugin.capabilities ?? []).contains("normalizeUrl") ? "normalizeUrl" : "beforeAnalyze"
            let pinKey = "beforeAnalyze:\(plugin.id):\(UUID().uuidString.prefix(8))"
            store.pinRunningVersion(taskKey: pinKey, pluginId: plugin.id, version: plugin.version)
            defer { store.unpinRunningVersion(taskKey: pinKey) }
            do {
                let res = try await runtime.executeJS(
                    plugin: plugin,
                    hook: hookName,
                    url: current,
                    platform: platform,
                    contentId: specs.extractContentId(current, platform: platform),
                    timeoutSec: min(specs.pluginTimeoutSec(), remaining)
                )
                if let rewritten = (res?["url"] as? String ?? res?["normalizedUrl"] as? String),
                   rewritten.hasPrefix("http://") || rewritten.hasPrefix("https://"),
                   (try? runtime.assertPublicHttpURL(rewritten)) != nil {
                    current = rewritten
                }
                breaker.recordSuccess(site: platform, resolverId: "plugin:\(plugin.id)")
            } catch is CancellationError {
                break
            } catch {
                if error.localizedDescription.contains("CANCELLED") { break }
                breaker.recordFailure(site: platform, resolverId: "plugin:\(plugin.id)")
            }
        }
        return current
    }

    public func detectPlatformWithPlugins(_ url: String, builtinSite: String) async -> String {
        if !builtinSite.isEmpty && !["网络视频", "未知平台", "其他", "unknown", "other"].contains(builtinSite) {
            return builtinSite
        }
        let deadline = Date().addingTimeInterval(min(2.0, specs.pluginTimeoutSec()))
        for plugin in store.matchingPlugins(url: url, platform: builtinSite.isEmpty ? "其他" : builtinSite, capability: "detectPlatform") {
            if Task.isCancelled { break }
            let remaining = deadline.timeIntervalSinceNow
            guard remaining > 0, plugin.kind == "js" else { continue }
            let pinKey = "detectPlatform:\(plugin.id):\(UUID().uuidString.prefix(8))"
            store.pinRunningVersion(taskKey: pinKey, pluginId: plugin.id, version: plugin.version)
            defer { store.unpinRunningVersion(taskKey: pinKey) }
            if let res = try? await runtime.executeJS(
                plugin: plugin, hook: "detectPlatform", url: url, platform: builtinSite.isEmpty ? "其他" : builtinSite,
                contentId: specs.extractContentId(url, platform: builtinSite), timeoutSec: remaining
            ) {
                let detected = ((res["platform"] as? String) ?? (res["siteName"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                if !detected.isEmpty && detected.count <= 64 {
                    return detected
                }
            }
        }
        return builtinSite
    }

    public func tryPluginVideo(_ url: String, platform: String) async -> VideoMetadata? {
        if let v = await runVideoOrAudio(url, platform: platform, capability: "extractVideo") {
            return v
        }
        return await runVideoOrAudio(url, platform: platform, capability: "extractAudio")
    }

    private func runVideoOrAudio(_ url: String, platform: String, capability: String) async -> VideoMetadata? {
        let deadline = Date().addingTimeInterval(analyzeBudgetSec())
        for plugin in store.matchingPlugins(url: url, platform: platform, capability: capability) {
            if Task.isCancelled { return nil }
            let remaining = deadline.timeIntervalSinceNow
            guard remaining > 0 else { return nil }
            guard ["declarative", "js"].contains(plugin.kind),
                  !breaker.isOpen(site: platform, resolverId: "plugin:\(plugin.id)") else { continue }
            let cid = specs.extractContentId(url, platform: platform)
            let cap = min(specs.pluginTimeoutSec(), remaining)
            let pinKey = "\(capability):\(plugin.id):\(UUID().uuidString.prefix(8))"
            store.pinRunningVersion(taskKey: pinKey, pluginId: plugin.id, version: plugin.version)
            defer { store.unpinRunningVersion(taskKey: pinKey) }
            do {
                let raw: [String: Any]?
                if plugin.kind == "declarative" {
                    raw = try await runtime.executeDeclarative(
                        plugin: plugin, url: url, platform: platform, capability: capability,
                        contentId: cid, timeoutSec: cap
                    )
                } else {
                    raw = try await runtime.executeJS(
                        plugin: plugin, hook: capability, url: url, platform: platform,
                        contentId: cid, timeoutSec: cap
                    )
                }
                if let raw, var meta = runtime.toVideoMetadata(raw, fallbackUrl: url, fallbackSite: platform, pluginId: plugin.id) {
                    meta.sourceScope = PlatformSession.shared.generation(meta.siteName)
                    breaker.recordSuccess(site: platform, resolverId: "plugin:\(plugin.id)")
                    return meta
                }
            } catch is CancellationError {
                return nil
            } catch {
                if error.localizedDescription.contains("CANCELLED") { return nil }
                breaker.recordFailure(site: platform, resolverId: "plugin:\(plugin.id)")
            }
        }
        return nil
    }

    func tryPluginImages(_ url: String, platform: String) async -> ImagePost? {
        if let post = await runImagesOrProfile(url, platform: platform, capability: "extractImages") {
            return post
        }
        return await runImagesOrProfile(url, platform: platform, capability: "extractProfile")
    }

    func tryPluginProfile(_ url: String, platform: String) async -> ImagePost? {
        await runImagesOrProfile(url, platform: platform, capability: "extractProfile")
    }

    private func runImagesOrProfile(_ url: String, platform: String, capability: String) async -> ImagePost? {
        let deadline = Date().addingTimeInterval(analyzeBudgetSec())
        for plugin in store.matchingPlugins(url: url, platform: platform, capability: capability) {
            if Task.isCancelled { return nil }
            let remaining = deadline.timeIntervalSinceNow
            guard remaining > 0 else { return nil }
            guard ["declarative", "js"].contains(plugin.kind),
                  !breaker.isOpen(site: platform, resolverId: "plugin:\(plugin.id)") else { continue }
            let cid = specs.extractContentId(url, platform: platform)
            let cap = min(specs.pluginTimeoutSec(), remaining)
            let pinKey = "\(capability):\(plugin.id):\(UUID().uuidString.prefix(8))"
            store.pinRunningVersion(taskKey: pinKey, pluginId: plugin.id, version: plugin.version)
            defer { store.unpinRunningVersion(taskKey: pinKey) }
            do {
                let raw: [String: Any]?
                if plugin.kind == "declarative" {
                    raw = try await runtime.executeDeclarative(
                        plugin: plugin, url: url, platform: platform, capability: capability,
                        contentId: cid, timeoutSec: cap
                    )
                } else {
                    raw = try await runtime.executeJS(
                        plugin: plugin, hook: capability, url: url, platform: platform,
                        contentId: cid, timeoutSec: cap
                    )
                }
                if let raw, var post = runtime.toImagePost(raw, fallbackUrl: url, fallbackSite: platform, pluginId: plugin.id) {
                    post.sourceScope = PlatformSession.shared.generation(post.platform)
                    breaker.recordSuccess(site: platform, resolverId: "plugin:\(plugin.id)")
                    return post
                }
            } catch is CancellationError {
                return nil
            } catch {
                if error.localizedDescription.contains("CANCELLED") { return nil }
                breaker.recordFailure(site: platform, resolverId: "plugin:\(plugin.id)")
            }
        }
        return nil
    }

    /// 标准能力 transformFormats：将可用格式列表序列化传入 JS 插件，安全重排/改标，拦截 URL 伪造 formatId 与重复项。
    func applyTransformFormats(_ url: String, platform: String, meta: VideoMetadata) async -> VideoMetadata {
        guard !meta.availableVideoFormats.isEmpty else { return meta }
        let matched = store.matchingPlugins(url: url, platform: platform, capability: "transformFormats")
        guard !matched.isEmpty else { return meta }
        let deadline = Date().addingTimeInterval(min(5.0, specs.pluginTimeoutSec()))
        let byId = Dictionary(uniqueKeysWithValues: meta.availableVideoFormats.map { ($0.formatId, $0) })
        let serialized: [[String: Any]] = meta.availableVideoFormats.map { f in
            [
                "formatId": f.formatId,
                "resolutionLabel": f.resolutionLabel,
                "ext": f.ext,
                "width": f.width,
                "height": f.height,
                "fps": f.fps,
            ]
        }
        for plugin in matched {
            if Task.isCancelled { break }
            let remaining = deadline.timeIntervalSinceNow
            guard remaining > 0, plugin.kind == "js" else { continue }
            let pinKey = "transformFormats:\(plugin.id):\(UUID().uuidString.prefix(8))"
            store.pinRunningVersion(taskKey: pinKey, pluginId: plugin.id, version: plugin.version)
            defer { store.unpinRunningVersion(taskKey: pinKey) }
            guard let res = try? await runtime.executeJS(
                plugin: plugin,
                hook: "transformFormats",
                url: url,
                platform: platform,
                contentId: specs.extractContentId(url, platform: platform),
                extraContext: ["formats": serialized],
                timeoutSec: remaining
            ), let rawFormats = res["formats"] as? [[String: Any]] else {
                continue
            }
            var rebuilt: [FormatOption] = []
            var seenFids = Set<String>()
            for item in rawFormats {
                let fid = (item["formatId"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                if fid.isEmpty || fid.hasPrefix("http://") || fid.hasPrefix("https://") || !seenFids.insert(fid).inserted {
                    continue
                }
                guard var orig = byId[fid] else { continue }
                if let label = (item["resolutionLabel"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), !label.isEmpty {
                    orig.resolutionLabel = label
                }
                rebuilt.append(orig)
            }
            if !rebuilt.isEmpty {
                var updated = meta
                updated.availableVideoFormats = rebuilt
                return updated
            }
        }
        return meta
    }

    public func testPlugin(id: String, url: String, capability: String = "extractVideo") async -> OmniPluginTestResult {
        guard let stored = store.getPlugin(id) else {
            return OmniPluginTestResult(ok: false, matched: false, pluginId: id, platform: "", elapsedMs: 0, summary: "插件不存在: \(id)", rawOutput: "")
        }
        let platform = specs.detectPlatform(url)
        let started = Date()
        guard stored.compatibleWithIOS else {
            return OmniPluginTestResult(
                ok: true, matched: false, pluginId: id, platform: platform,
                elapsedMs: 0, summary: "该插件类型（\(stored.manifest.kind)）仅在 Windows / Android 上运行，iOS 已安全跳过", rawOutput: ""
            )
        }
        let cid = specs.extractContentId(url, platform: platform)
        do {
            let raw: [String: Any]?
            if stored.manifest.kind == "declarative" {
                raw = try await runtime.executeDeclarative(
                    plugin: stored.manifest, url: url, platform: platform, capability: capability,
                    contentId: cid, timeoutSec: specs.pluginTimeoutSec()
                )
            } else {
                raw = try await runtime.executeJS(
                    plugin: stored.manifest, hook: capability, url: url, platform: platform,
                    contentId: cid, timeoutSec: specs.pluginTimeoutSec()
                )
            }
            let ms = Int(Date().timeIntervalSince(started) * 1000)
            if let raw {
                let pretty = (try? JSONSerialization.data(withJSONObject: raw, options: [.prettyPrinted]))
                    .flatMap { String(data: $0, encoding: .utf8) } ?? ""
                return OmniPluginTestResult(ok: true, matched: true, pluginId: id, platform: platform, elapsedMs: ms, summary: "命中成功（平台: \(platform)）", rawOutput: pretty)
            }
            return OmniPluginTestResult(ok: true, matched: false, pluginId: id, platform: platform, elapsedMs: ms, summary: "执行完成，未命中媒体资源", rawOutput: "")
        } catch {
            let ms = Int(Date().timeIntervalSince(started) * 1000)
            return OmniPluginTestResult(ok: false, matched: false, pluginId: id, platform: platform, elapsedMs: ms, summary: error.localizedDescription, rawOutput: "")
        }
    }
}
