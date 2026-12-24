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
        for plugin in store.matchingPlugins(url: current, platform: platform, capability: "beforeAnalyze") {
            if Task.isCancelled { break }
            let remaining = deadline.timeIntervalSinceNow
            guard remaining > 0 else { break }
            guard plugin.kind == "js", !breaker.isOpen(site: platform, resolverId: "plugin:\(plugin.id)") else { continue }
            do {
                let res = try await runtime.executeJS(
                    plugin: plugin,
                    hook: "beforeAnalyze",
                    url: current,
                    platform: platform,
                    contentId: specs.extractContentId(current, platform: platform),
                    timeoutSec: min(specs.pluginTimeoutSec(), remaining)
                )
                if let rewritten = res?["url"] as? String,
                   rewritten.hasPrefix("http://") || rewritten.hasPrefix("https://") {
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

    public func tryPluginVideo(_ url: String, platform: String) async -> VideoMetadata? {
        let deadline = Date().addingTimeInterval(analyzeBudgetSec())
        for plugin in store.matchingPlugins(url: url, platform: platform, capability: "extractVideo") {
            if Task.isCancelled { return nil }
            let remaining = deadline.timeIntervalSinceNow
            guard remaining > 0 else { return nil }
            guard ["declarative", "js"].contains(plugin.kind),
                  !breaker.isOpen(site: platform, resolverId: "plugin:\(plugin.id)") else { continue }
            let cid = specs.extractContentId(url, platform: platform)
            let cap = min(specs.pluginTimeoutSec(), remaining)
            do {
                let raw: [String: Any]?
                if plugin.kind == "declarative" {
                    raw = try await runtime.executeDeclarative(
                        plugin: plugin, url: url, platform: platform, capability: "extractVideo",
                        contentId: cid, timeoutSec: cap
                    )
                } else {
                    raw = try await runtime.executeJS(
                        plugin: plugin, hook: "extractVideo", url: url, platform: platform,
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
        let deadline = Date().addingTimeInterval(analyzeBudgetSec())
        for plugin in store.matchingPlugins(url: url, platform: platform, capability: "extractImages") {
            if Task.isCancelled { return nil }
            let remaining = deadline.timeIntervalSinceNow
            guard remaining > 0 else { return nil }
            guard ["declarative", "js"].contains(plugin.kind),
                  !breaker.isOpen(site: platform, resolverId: "plugin:\(plugin.id)") else { continue }
            let cid = specs.extractContentId(url, platform: platform)
            let cap = min(specs.pluginTimeoutSec(), remaining)
            do {
                let raw: [String: Any]?
                if plugin.kind == "declarative" {
                    raw = try await runtime.executeDeclarative(
                        plugin: plugin, url: url, platform: platform, capability: "extractImages",
                        contentId: cid, timeoutSec: cap
                    )
                } else {
                    raw = try await runtime.executeJS(
                        plugin: plugin, hook: "extractImages", url: url, platform: platform,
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
