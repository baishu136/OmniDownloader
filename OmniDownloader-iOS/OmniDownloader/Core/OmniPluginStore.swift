import Foundation
import Combine

/// iOS 统一插件仓库：发现内置示例插件、持久化用户可编辑插件、导出可跨端互通 .omniplugin.json。
public final class OmniPluginStore: ObservableObject {
    public static let defaultBuiltinResolvers: [BuiltinResolverState] = [
        BuiltinResolverState(id: "builtin:bilibili", name: "哔哩哔哩原生提取器", description: "内置 B 站视频/分P/合集/番剧与动态图文提取器", enabled: true, priority: 110),
        BuiltinResolverState(id: "builtin:platform", name: "国内与社交原生提取器", description: "内置抖音、微博、X、Pixiv 原生直连提取器", enabled: true, priority: 105),
        BuiltinResolverState(id: "builtin:webview", name: "WKWebView 网页抓流引擎", description: "内置 YouTube 播放器与多平台脚本抓流引擎", enabled: true, priority: 95),
        BuiltinResolverState(id: "builtin:images", name: "原生图文解析引擎", description: "内置 Pixiv/B站/微博/X 及多平台图文解析", enabled: true, priority: 100),
    ]

    @Published public private(set) var plugins: [StoredOmniPlugin] = []
    @Published public private(set) var builtinResolvers: [BuiltinResolverState] = defaultBuiltinResolvers

    private let lock = NSLock()
    private let builtinLoader: () -> [OmniPluginManifest]
    private let rootDir: URL
    private var userDir: URL { rootDir.appendingPathComponent("plugins", isDirectory: true) }
    private var stateFile: URL { rootDir.appendingPathComponent("plugin_state.json") }
    private var pluginMap: [String: StoredOmniPlugin] = [:]
    private var resolverOverrides: [String: PluginOverrideRecord] = [:]

    public init(builtinLoader: @escaping () -> [OmniPluginManifest], rootDir: URL) {
        self.builtinLoader = builtinLoader
        self.rootDir = rootDir
        try? FileManager.default.createDirectory(at: userDir, withIntermediateDirectories: true)
        reload()
    }

    public static func makeDefault() -> OmniPluginStore {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? FileManager.default.temporaryDirectory
        let rootDir = base.appendingPathComponent("OmniCore", isDirectory: true)
        return OmniPluginStore(builtinLoader: loadBundledBuiltins, rootDir: rootDir)
    }

    private static func loadBundledBuiltins() -> [OmniPluginManifest] {
        var result: [OmniPluginManifest] = []
        let builtinIds = ["omni-direct-media", "omni-og-media-sample"]
        for id in builtinIds {
            guard let data = OmniCoreSpecs.loadBundledResource(
                subpath: "OmniCore/builtin_plugins/\(id)/plugin.json",
                fallbackName: "\(id).plugin.json"
            ),
            let text = String(data: data, encoding: .utf8),
            var manifest = try? OmniPluginManifest.parseAndValidate(text) else {
                continue
            }
            if manifest.script == nil, let entry = manifest.entry, !entry.isEmpty,
               let scriptData = OmniCoreSpecs.loadBundledResource(
                subpath: "OmniCore/builtin_plugins/\(id)/\(entry)",
                fallbackName: "\(id)_\(entry)"
               ),
               let scriptText = String(data: scriptData, encoding: .utf8) {
                manifest.script = scriptText
            }
            result.append(manifest)
        }
        return result
    }

    private func readState() -> PluginStateFile {
        guard let data = try? Data(contentsOf: stateFile),
              let state = try? JSONDecoder().decode(PluginStateFile.self, from: data) else {
            return PluginStateFile()
        }
        return state
    }

    private func writeState(_ state: PluginStateFile) {
        try? FileManager.default.createDirectory(at: rootDir, withIntermediateDirectories: true)
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        if let data = try? encoder.encode(state) {
            try? data.write(to: stateFile, options: .atomic)
        }
    }

    public func reload() {
        lock.lock()
        let state = readState()
        resolverOverrides = state.resolvers
        var merged: [String: StoredOmniPlugin] = [:]

        for var manifest in builtinLoader() {
            manifest.trustLevel = OmniPluginManifest.trustBuiltin
            manifest.authorized = true
            merged[manifest.id] = StoredOmniPlugin(manifest: manifest, builtin: true, overridden: false)
        }

        if let folders = try? FileManager.default.contentsOfDirectory(at: userDir, includingPropertiesForKeys: nil) {
            for folder in folders.sorted(by: { $0.lastPathComponent < $1.lastPathComponent }) {
                let mf = folder.appendingPathComponent("plugin.json")
                guard let data = try? Data(contentsOf: mf),
                      let text = String(data: data, encoding: .utf8),
                      var manifest = try? OmniPluginManifest.parseAndValidate(text) else { continue }
                if manifest.script == nil, let entry = manifest.entry, !entry.isEmpty {
                    let scriptURL = folder.appendingPathComponent(entry).standardizedFileURL
                    if scriptURL.path.hasPrefix(folder.standardizedFileURL.path + "/"),
                       let scriptText = try? String(contentsOf: scriptURL, encoding: .utf8) {
                        manifest.script = scriptText
                    }
                }
                let effTrust = manifest.trustLevel == OmniPluginManifest.trustBlocked
                    ? OmniPluginManifest.trustBlocked
                    : OmniPluginManifest.trustUnverifiedLocal
                manifest.trustLevel = effTrust
                if effTrust == OmniPluginManifest.trustBlocked {
                    manifest.enabled = false
                    manifest.authorized = false
                }
                let wasBuiltin = merged[manifest.id]?.builtin == true
                merged[manifest.id] = StoredOmniPlugin(manifest: manifest, builtin: wasBuiltin, overridden: wasBuiltin)
            }
        }

        for (id, ov) in state.plugins {
            guard let existing = merged[id] else { continue }
            var m = existing.manifest
            if ov.trustLevel == OmniPluginManifest.trustBlocked {
                m.trustLevel = OmniPluginManifest.trustBlocked
            }
            if let auth = ov.authorized { m.authorized = auth }
            if let en = ov.enabled { m.enabled = en }
            if let pr = ov.priority { m.priority = max(0, min(1000, pr)) }
            if m.trustLevel == OmniPluginManifest.trustBlocked {
                m.enabled = false
                m.authorized = false
            } else if OmniPluginManifest.codePluginKinds.contains(m.kind), m.authorized == false {
                m.enabled = false
            }
            merged[id] = StoredOmniPlugin(manifest: m, builtin: existing.builtin, overridden: existing.overridden)
        }

        pluginMap = merged
        let sortedPlugins = merged.values.sorted {
            $0.manifest.priority != $1.manifest.priority ? $0.manifest.priority > $1.manifest.priority : $0.manifest.id < $1.manifest.id
        }
        let resolvers = Self.defaultBuiltinResolvers.map { base -> BuiltinResolverState in
            let ov = resolverOverrides[base.id]
            return BuiltinResolverState(
                id: base.id,
                name: base.name,
                description: base.description,
                enabled: ov?.enabled ?? base.enabled,
                priority: max(0, min(1000, ov?.priority ?? base.priority))
            )
        }.sorted { $0.priority != $1.priority ? $0.priority > $1.priority : $0.id < $1.id }
        lock.unlock()

        let publish = {
            self.plugins = sortedPlugins
            self.builtinResolvers = resolvers
        }
        if Thread.isMainThread { publish() } else { DispatchQueue.main.async(execute: publish) }
    }

    public func getPlugin(_ id: String) -> StoredOmniPlugin? {
        lock.lock(); defer { lock.unlock() }
        return pluginMap[id]
    }

    public func isResolverEnabled(_ id: String) -> Bool {
        let key = id.hasPrefix("builtin:") ? id : "builtin:\(id)"
        lock.lock(); defer { lock.unlock() }
        return resolverOverrides[key]?.enabled ?? true
    }

    @discardableResult
    public func upsertPlugin(_ jsonText: String, fromExternalImport: Bool = false) throws -> StoredOmniPlugin {
        var manifest = try OmniPluginManifest.parseAndValidate(jsonText)
        let effTrust = manifest.trustLevel == OmniPluginManifest.trustBlocked
            ? OmniPluginManifest.trustBlocked
            : OmniPluginManifest.trustUnverifiedLocal
        manifest.trustLevel = effTrust
        if effTrust == OmniPluginManifest.trustBlocked {
            manifest.enabled = false
            manifest.authorized = false
        } else if fromExternalImport && OmniPluginManifest.codePluginKinds.contains(manifest.kind) {
            manifest.enabled = false
            manifest.authorized = false
        } else if OmniPluginManifest.codePluginKinds.contains(manifest.kind) && manifest.authorized == false {
            manifest.enabled = false
        }
        let folder = userDir.appendingPathComponent(manifest.id, isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)

        var entry = manifest.entry ?? ""
        if entry.isEmpty {
            switch manifest.kind {
            case "js", "webview_capture": entry = "index.js"
            case "ytdlp", "python": entry = "extractor.py"
            default: entry = ""
            }
        }
        if let script = manifest.script, !entry.isEmpty {
            let scriptURL = folder.appendingPathComponent(entry).standardizedFileURL
            guard scriptURL.path.hasPrefix(folder.standardizedFileURL.path + "/") else {
                throw OmniPlatform.error("INVALID_INPUT", "非法插件脚本路径")
            }
            try FileManager.default.createDirectory(at: scriptURL.deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data(script.utf8).write(to: scriptURL, options: .atomic)
        }

        manifest.entry = entry.isEmpty ? nil : entry
        manifest.script = nil
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        let mfData = try encoder.encode(manifest)
        try mfData.write(to: folder.appendingPathComponent("plugin.json"), options: .atomic)

        lock.lock()
        var state = readState()
        state.plugins.removeValue(forKey: manifest.id)
        writeState(state)
        lock.unlock()

        reload()
        guard let saved = getPlugin(manifest.id) else {
            throw OmniPlatform.error("INVALID_INPUT", "保存插件失败")
        }
        return saved
    }

    @discardableResult
    public func importPlugin(_ jsonText: String) throws -> StoredOmniPlugin {
        try upsertPlugin(jsonText, fromExternalImport: true)
    }

    public func setEnabled(_ id: String, enabled: Bool) {
        lock.lock()
        var state = readState()
        if id.hasPrefix("builtin:") {
            var ov = state.resolvers[id] ?? PluginOverrideRecord()
            ov.enabled = enabled
            state.resolvers[id] = ov
        } else {
            if enabled, pluginMap[id]?.manifest.trustLevel == OmniPluginManifest.trustBlocked {
                lock.unlock()
                return
            }
            var ov = state.plugins[id] ?? PluginOverrideRecord()
            ov.enabled = enabled
            if enabled { ov.authorized = true }
            state.plugins[id] = ov
        }
        writeState(state)
        lock.unlock()
        reload()
    }

    public func deleteOrReset(_ id: String) {
        let folder = userDir.appendingPathComponent(id, isDirectory: true)
        try? FileManager.default.removeItem(at: folder)
        lock.lock()
        var state = readState()
        state.plugins.removeValue(forKey: id)
        writeState(state)
        lock.unlock()
        reload()
    }

    public func exportPluginJson(_ id: String) throws -> String {
        guard let stored = getPlugin(id) else {
            throw OmniPlatform.error("INVALID_INPUT", "插件不存在: \(id)")
        }
        var manifest = stored.manifest
        if manifest.script?.isEmpty == true { manifest.script = nil }
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        let data = try encoder.encode(manifest)
        return String(data: data, encoding: .utf8) ?? "{}"
    }

    public func matchingPlugins(url: String, platform: String, capability: String) -> [OmniPluginManifest] {
        lock.lock()
        let list = pluginMap.values.map(\.manifest)
        lock.unlock()
        return list
            .filter { $0.matches(url: url, platform: platform, capability: capability, target: "ios") }
            .sorted { $0.priority != $1.priority ? $0.priority > $1.priority : $0.id < $1.id }
    }
}
