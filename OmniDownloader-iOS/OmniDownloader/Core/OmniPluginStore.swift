import Foundation
import Combine
import CryptoKit

public struct ExtensionVersionSnapshot: Codable, Hashable, Identifiable {
    public var id: String { dirName ?? version }
    public var version: String
    public var sha256: String
    public var trustLevel: String
    public var installedAtMs: Int64
    public var dirName: String?
}

public struct ExtensionDiagnosticsSnapshot {
    public var hostCoreVersion: String
    public var totalPlugins: Int
    public var enabledPlugins: Int
    public var blockedPlugins: Int
    public var pinnedSnapshotCount: Int
    public var recoveredOnBootCount: Int
    public var rollbackCapableIds: [String]
}

private struct ExtensionVersionRecord: Codable {
    var activeVersion: String = ""
    var versions: [ExtensionVersionSnapshot] = []
}

private struct ExtensionVersionHistoryFile: Codable {
    var extensions: [String: ExtensionVersionRecord] = [:]
}

/// iOS 统一插件仓库（V2 事务版）：发现内置插件、事务校验/多版本快照/原子回滚、崩溃恢复与跨端互通 .omniplugin.json。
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
    private let hostCoreVersion: String
    private var userDir: URL { rootDir.appendingPathComponent("plugins", isDirectory: true) }
    private var stagingRoot: URL { rootDir.appendingPathComponent("staging", isDirectory: true) }
    private var versionsRoot: URL { rootDir.appendingPathComponent("versions", isDirectory: true) }
    private var stateFile: URL { rootDir.appendingPathComponent("plugin_state.json") }
    private var historyFile: URL { rootDir.appendingPathComponent("extension_versions.json") }
    private var pluginMap: [String: StoredOmniPlugin] = [:]
    private var resolverOverrides: [String: PluginOverrideRecord] = [:]
    private var pinnedSnapshots: [String: (pluginId: String, version: String)] = [:]
    public private(set) var recoveredOnBootCount: Int = 0

    public init(builtinLoader: @escaping () -> [OmniPluginManifest], rootDir: URL, hostCoreVersion: String = "2.0.0") {
        self.builtinLoader = builtinLoader
        self.rootDir = rootDir
        self.hostCoreVersion = hostCoreVersion
        try? FileManager.default.createDirectory(at: userDir, withIntermediateDirectories: true)
        try? FileManager.default.createDirectory(at: stagingRoot, withIntermediateDirectories: true)
        try? FileManager.default.createDirectory(at: versionsRoot, withIntermediateDirectories: true)
        recoveredOnBootCount = recoverIncompleteTransactions()
        reload()
    }

    @discardableResult
    public func recoverIncompleteTransactions() -> Int {
        var count = 0
        let fm = FileManager.default
        if let items = try? fm.contentsOfDirectory(at: stagingRoot, includingPropertiesForKeys: nil) {
            for item in items {
                if (try? fm.removeItem(at: item)) != nil { count += 1 }
            }
        }
        // 阶段 5 崩溃恢复：若原子切换中途崩溃导致活动目录缺失而 `.{id}.bak.*` 仍在，先自动恢复活动目录再清理遗留临时目录
        if let entries = try? fm.contentsOfDirectory(at: userDir, includingPropertiesForKeys: nil) {
            let sorted = entries.sorted { $0.lastPathComponent < $1.lastPathComponent }
            for entry in sorted {
                let name = entry.lastPathComponent
                guard name.hasPrefix(".") else { continue }
                for marker in [".bak.", ".rbbak."] {
                    if let range = name.range(of: marker) {
                        let pid = String(name[name.index(after: name.startIndex)..<range.lowerBound])
                        let active = userDir.appendingPathComponent(pid, isDirectory: true)
                        if !pid.isEmpty && !fm.fileExists(atPath: active.path) {
                            if (try? fm.moveItem(at: entry, to: active)) != nil {
                                count += 1
                            }
                        }
                        break
                    }
                }
            }
            if let leftovers = try? fm.contentsOfDirectory(at: userDir, includingPropertiesForKeys: nil) {
                for entry in leftovers {
                    let name = entry.lastPathComponent
                    guard name.hasPrefix(".") else { continue }
                    if name.contains(".swap.") || name.contains(".bak.") || name.contains(".rb.") || name.contains(".rbbak.") {
                        if (try? fm.removeItem(at: entry)) != nil { count += 1 }
                    }
                }
            }
        }
        return count
    }

    public func pinRunningVersion(taskKey: String, pluginId: String, version: String) {
        lock.lock(); defer { lock.unlock() }
        pinnedSnapshots[taskKey] = (pluginId, version)
    }

    public func unpinRunningVersion(taskKey: String) {
        lock.lock(); defer { lock.unlock() }
        pinnedSnapshots.removeValue(forKey: taskKey)
    }

    public func diagnosticsSnapshot() -> ExtensionDiagnosticsSnapshot {
        lock.lock(); defer { lock.unlock() }
        let hist = readHistory()
        let all = Array(pluginMap.values)
        let rollbackIds = all.compactMap { stored -> String? in
            guard let rec = hist.extensions[stored.id] else { return nil }
            let hasAlt = rec.versions.contains { snap in
                snap.version != rec.activeVersion &&
                    FileManager.default.fileExists(atPath: snapshotDir(stored.id, snap).appendingPathComponent("plugin.json").path)
            }
            return hasAlt ? stored.id : nil
        }.sorted()
        return ExtensionDiagnosticsSnapshot(
            hostCoreVersion: hostCoreVersion,
            totalPlugins: all.count,
            enabledPlugins: all.filter { $0.manifest.enabled }.count,
            blockedPlugins: all.filter { $0.manifest.trustLevel == OmniPluginManifest.trustBlocked }.count,
            pinnedSnapshotCount: pinnedSnapshots.count,
            recoveredOnBootCount: recoveredOnBootCount,
            rollbackCapableIds: rollbackIds
        )
    }

    public static func compareVersions(_ left: String, _ right: String) -> Int {
        func split(_ value: String) -> ([String], [String]) {
            let version = value.trimmingCharacters(in: .whitespacesAndNewlines)
                .drop(while: { $0 == "v" || $0 == "V" }).prefix(while: { $0 != "+" })
            guard !version.isEmpty else { return ([], []) }
            let parts = version.split(separator: "-", maxSplits: 1, omittingEmptySubsequences: false)
            let core = parts[0].split(separator: ".").map(String.init)
            let pre = parts.count == 2 ? parts[1].split(separator: ".").map(String.init) : []
            return (core, pre)
        }
        func compareIdentifier(_ a: String, _ b: String) -> Int {
            let numericA = a.utf8.allSatisfy { (48...57).contains($0) }
            let numericB = b.utf8.allSatisfy { (48...57).contains($0) }
            if numericA != numericB { return numericA ? -1 : 1 }
            let x = numericA ? String(a.drop(while: { $0 == "0" })) : a.lowercased()
            let y = numericB ? String(b.drop(while: { $0 == "0" })) : b.lowercased()
            if numericA && x.count != y.count { return x.count < y.count ? -1 : 1 }
            if x == y { return 0 }
            return x < y ? -1 : 1
        }
        let (a, aPre) = split(left), (b, bPre) = split(right)
        for i in 0..<max(a.count, b.count) {
            let cmp = compareIdentifier(i < a.count ? a[i] : "0", i < b.count ? b[i] : "0")
            if cmp != 0 { return cmp }
        }
        if aPre.isEmpty != bPre.isEmpty { return aPre.isEmpty ? 1 : -1 }
        for (x, y) in zip(aPre, bPre) {
            let cmp = compareIdentifier(x, y)
            if cmp != 0 { return cmp }
        }
        if aPre.count == bPre.count { return 0 }
        return aPre.count < bPre.count ? -1 : 1
    }

    private func computePayloadSha256(_ manifest: OmniPluginManifest) -> String {
        let data: Data
        if let s = manifest.script, !s.isEmpty {
            data = Data(s.utf8)
        } else if let decl = manifest.declarative {
            let encoder = JSONEncoder()
            encoder.outputFormatting = [.sortedKeys]
            data = (try? encoder.encode(decl)) ?? Data("\(manifest.id)|\(manifest.version)|\(manifest.kind)".utf8)
        } else {
            data = Data("\(manifest.id)|\(manifest.version)|\(manifest.kind)".utf8)
        }
        let digest = SHA256.hash(data: data)
        return digest.map { String(format: "%02x", $0) }.joined()
    }

    private func readHistory() -> ExtensionVersionHistoryFile {
        guard let data = try? Data(contentsOf: historyFile),
              let hist = try? JSONDecoder().decode(ExtensionVersionHistoryFile.self, from: data) else {
            return ExtensionVersionHistoryFile()
        }
        return hist
    }

    private func writeHistory(_ hist: ExtensionVersionHistoryFile) {
        let enc = JSONEncoder()
        enc.outputFormatting = [.prettyPrinted, .sortedKeys]
        if let data = try? enc.encode(hist) {
            try? data.write(to: historyFile, options: .atomic)
        }
    }

    private func sanitizeVersionFolder(_ version: String) -> String {
        let safeVer = version.map { ($0.isLetter || $0.isNumber || $0 == "." || $0 == "_" || $0 == "-") ? $0 : "_" }
        let verStr = String(safeVer).trimmingCharacters(in: CharacterSet(charactersIn: "."))
        return verStr.isEmpty ? "1.0.0" : verStr
    }

    private func versionDir(_ pluginId: String, _ version: String, dirName: String? = nil) -> URL {
        let leaf = (dirName?.isEmpty == false) ? sanitizeVersionFolder(dirName!) : sanitizeVersionFolder(version)
        return versionsRoot.appendingPathComponent(pluginId, isDirectory: true)
            .appendingPathComponent(leaf, isDirectory: true)
    }

    private func snapshotDir(_ pluginId: String, _ snap: ExtensionVersionSnapshot) -> URL {
        versionDir(pluginId, snap.version, dirName: snap.dirName)
    }

    public func listVersions(_ pluginId: String) -> [ExtensionVersionSnapshot] {
        lock.lock(); defer { lock.unlock() }
        return (readHistory().extensions[pluginId]?.versions ?? []).reversed()
    }

    public func canRollback(_ pluginId: String) -> Bool {
        lock.lock(); defer { lock.unlock() }
        guard let rec = readHistory().extensions[pluginId] else { return false }
        return rec.versions.contains {
            $0.version != rec.activeVersion &&
                FileManager.default.fileExists(atPath: snapshotDir(pluginId, $0).appendingPathComponent("plugin.json").path)
        }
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
                if folder.lastPathComponent.hasPrefix(".") { continue }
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
            } else if ov.trustLevel == OmniPluginManifest.trustUnverifiedLocal && m.trustLevel == OmniPluginManifest.trustBlocked {
                m.trustLevel = OmniPluginManifest.trustUnverifiedLocal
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

    private func atomicSwapActiveFolder(pluginId: String, sourceDir: URL, prefix: String) throws {
        let fm = FileManager.default
        let activeDir = userDir.appendingPathComponent(pluginId, isDirectory: true)
        let suffix = String(UUID().uuidString.prefix(8))
        let swapDir = userDir.appendingPathComponent(".\(pluginId).\(prefix).\(suffix)", isDirectory: true)
        let backupDir = userDir.appendingPathComponent(".\(pluginId).\(prefix == "rb" ? "rbbak" : "bak").\(suffix)", isDirectory: true)
        try? fm.removeItem(at: swapDir)
        try? fm.removeItem(at: backupDir)
        try fm.copyItem(at: sourceDir, to: swapDir)
        let hadActive = fm.fileExists(atPath: activeDir.path)
        if hadActive {
            try fm.moveItem(at: activeDir, to: backupDir)
        }
        do {
            try fm.moveItem(at: swapDir, to: activeDir)
        } catch {
            if hadActive && fm.fileExists(atPath: backupDir.path) && !fm.fileExists(atPath: activeDir.path) {
                try? fm.moveItem(at: backupDir, to: activeDir)
            }
            try? fm.removeItem(at: swapDir)
            throw error
        }
        try? fm.removeItem(at: backupDir)
    }

    @discardableResult
    public func upsertPlugin(_ jsonText: String, fromExternalImport: Bool = false) throws -> StoredOmniPlugin {
        var manifest = try OmniPluginManifest.parseAndValidate(jsonText)
        let apiVer = manifest.apiVersion ?? 1
        guard apiVer >= 1 && apiVer <= 2 else {
            throw OmniPlatform.error("INCOMPATIBLE_EXTENSION", "不支持的扩展协议版本 apiVersion=\(apiVer)")
        }
        if let minCore = manifest.minCoreVersion, !minCore.isEmpty, Self.compareVersions(hostCoreVersion, minCore) < 0 {
            throw OmniPlatform.error("INCOMPATIBLE_EXTENSION", "扩展 \(manifest.id) 要求核心版本 >= \(minCore)")
        }
        if let targets = manifest.targets, !targets.isEmpty {
            let lowered = targets.map { $0.lowercased() }
            if !lowered.contains("*") && !lowered.contains("ios") {
                throw OmniPlatform.error("INCOMPATIBLE_EXTENSION", "扩展 \(manifest.id) 不支持 iOS 平台（targets=\(targets.joined(separator: ","))）")
            }
        }
        let actualSha = computePayloadSha256(manifest)
        if let declared = manifest.sha256?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased(),
           !declared.isEmpty, declared != actualSha {
            throw OmniPlatform.error("INTEGRITY_FAILED", "扩展 \(manifest.id) SHA-256 完整性校验失败")
        }
        manifest.sha256 = actualSha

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

        // 在同一锁事务内完成配置继承、暂存校验、不可变版本快照落盘与原子切换，避免并发读-改-写竞争
        lock.lock()
        do {
            let prevStored = pluginMap[manifest.id]
            var hist = readHistory()
            if let prev = prevStored?.manifest {
                if let prevCfg = prev.config, !prevCfg.isEmpty {
                    var mergedCfg = manifest.config ?? [:]
                    for (k, v) in prevCfg { mergedCfg[k] = v }
                    manifest.config = mergedCfg
                }
                let oldDir = versionDir(prev.id, prev.version)
                if !FileManager.default.fileExists(atPath: oldDir.appendingPathComponent("plugin.json").path) {
                    try? writeManifestFolder(oldDir, manifest: prev)
                }
                var rec = hist.extensions[prev.id] ?? ExtensionVersionRecord()
                if !rec.versions.contains(where: { $0.version == prev.version }) {
                    rec.versions.append(ExtensionVersionSnapshot(
                        version: prev.version,
                        sha256: computePayloadSha256(prev),
                        trustLevel: prev.trustLevel ?? OmniPluginManifest.trustUnverifiedLocal,
                        installedAtMs: Int64(Date().timeIntervalSince1970 * 1000),
                        dirName: sanitizeVersionFolder(prev.version)
                    ))
                    hist.extensions[prev.id] = rec
                }
            }

            let stageDir = stagingRoot.appendingPathComponent("tx_\(UUID().uuidString.prefix(10))", isDirectory: true)
            defer { try? FileManager.default.removeItem(at: stageDir) }
            try writeManifestFolder(stageDir, manifest: manifest)

            // 暂存健康检查：重新解析 staged plugin.json，确保可完整加载后再切换
            let stagedData = try Data(contentsOf: stageDir.appendingPathComponent("plugin.json"))
            guard let stagedText = String(data: stagedData, encoding: .utf8) else {
                throw OmniPlatform.error("INTEGRITY_FAILED", "暂存清单 UTF-8 解码失败")
            }
            _ = try OmniPluginManifest.parseAndValidate(stagedText)

            let pinnedVers = Set(pinnedSnapshots.values.filter { $0.pluginId == manifest.id }.map(\.version))
            var targetDirName = sanitizeVersionFolder(manifest.version)
            var newVerDir = versionDir(manifest.id, manifest.version, dirName: targetDirName)
            if FileManager.default.fileExists(atPath: newVerDir.path) {
                if pinnedVers.contains(manifest.version) {
                    targetDirName = "\(sanitizeVersionFolder(manifest.version))__\(actualSha.prefix(8))"
                    newVerDir = versionDir(manifest.id, manifest.version, dirName: targetDirName)
                } else {
                    try? FileManager.default.removeItem(at: newVerDir)
                }
            }
            try FileManager.default.createDirectory(at: newVerDir.deletingLastPathComponent(), withIntermediateDirectories: true)
            if !FileManager.default.fileExists(atPath: newVerDir.path) {
                try FileManager.default.copyItem(at: stageDir, to: newVerDir)
            }

            try atomicSwapActiveFolder(pluginId: manifest.id, sourceDir: newVerDir, prefix: "swap")

            var rec = hist.extensions[manifest.id] ?? ExtensionVersionRecord()
            rec.versions.removeAll { $0.version == manifest.version && !pinnedVers.contains($0.version) }
            rec.versions.append(ExtensionVersionSnapshot(
                version: manifest.version,
                sha256: actualSha,
                trustLevel: effTrust,
                installedAtMs: Int64(Date().timeIntervalSince1970 * 1000),
                dirName: targetDirName
            ))
            if rec.versions.count > 5 {
                var kept: [ExtensionVersionSnapshot] = []
                let dropCount = rec.versions.count - 5
                for (idx, snap) in rec.versions.enumerated() {
                    if idx < dropCount && snap.version != manifest.version && !pinnedVers.contains(snap.version) {
                        try? FileManager.default.removeItem(at: snapshotDir(manifest.id, snap))
                    } else {
                        kept.append(snap)
                    }
                }
                rec.versions = kept
            }
            rec.activeVersion = manifest.version
            hist.extensions[manifest.id] = rec
            writeHistory(hist)

            var state = readState()
            state.plugins.removeValue(forKey: manifest.id)
            writeState(state)
            lock.unlock()
        } catch {
            lock.unlock()
            throw error
        }

        reload()
        guard let saved = getPlugin(manifest.id) else {
            throw OmniPlatform.error("INVALID_INPUT", "保存插件失败")
        }
        return saved
    }

    private func writeManifestFolder(_ folder: URL, manifest original: OmniPluginManifest) throws {
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        var manifest = original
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
    }

    @discardableResult
    public func rollbackPlugin(_ pluginId: String, targetVersion: String? = nil) throws -> StoredOmniPlugin {
        lock.lock()
        do {
            var hist = readHistory()
            guard var rec = hist.extensions[pluginId], !rec.versions.isEmpty else {
                throw OmniPlatform.error("ROLLBACK_UNAVAILABLE", "插件 \(pluginId) 无可回滚历史版本")
            }
            let chosen = rec.versions.reversed().first { snap in
                if let tv = targetVersion, !tv.isEmpty { return snap.version == tv }
                return snap.version != rec.activeVersion
            }
            guard let target = chosen else {
                throw OmniPlatform.error("ROLLBACK_UNAVAILABLE", "插件 \(pluginId) 没有可用的回滚目标版本")
            }
            let preservedCfg = pluginMap[pluginId]?.manifest.config
            let currentlyBlocked = pluginMap[pluginId]?.manifest.trustLevel == OmniPluginManifest.trustBlocked

            let verDir = snapshotDir(pluginId, target)
            let mfURL = verDir.appendingPathComponent("plugin.json")
            guard let data = try? Data(contentsOf: mfURL),
                  let text = String(data: data, encoding: .utf8),
                  var restored = try? OmniPluginManifest.parseAndValidate(text) else {
                throw OmniPlatform.error("ROLLBACK_UNAVAILABLE", "历史版本清单缺失或损坏")
            }
            if let entry = restored.entry, !entry.isEmpty {
                let scriptURL = verDir.appendingPathComponent(entry).standardizedFileURL
                guard scriptURL.path.hasPrefix(verDir.standardizedFileURL.path + "/") else {
                    throw OmniPlatform.error("INTEGRITY_FAILED", "历史版本脚本路径越界")
                }
                if let scriptTxt = try? String(contentsOf: scriptURL, encoding: .utf8) {
                    restored.script = scriptTxt
                }
            }
            if !target.sha256.isEmpty {
                let actualSha = computePayloadSha256(restored)
                if actualSha != target.sha256.lowercased() {
                    throw OmniPlatform.error("INTEGRITY_FAILED", "历史版本 \(target.version) 快照 SHA-256 校验失败，已拒绝回滚")
                }
            }
            if let cfg = preservedCfg, !cfg.isEmpty { restored.config = cfg }
            if currentlyBlocked {
                restored.trustLevel = OmniPluginManifest.trustBlocked
                restored.enabled = false
                restored.authorized = false
            }

            let stageDir = stagingRoot.appendingPathComponent("rb_\(UUID().uuidString.prefix(10))", isDirectory: true)
            defer { try? FileManager.default.removeItem(at: stageDir) }
            try writeManifestFolder(stageDir, manifest: restored)
            try atomicSwapActiveFolder(pluginId: pluginId, sourceDir: stageDir, prefix: "rb")

            rec.activeVersion = target.version
            hist.extensions[pluginId] = rec
            writeHistory(hist)
            lock.unlock()
        } catch {
            lock.unlock()
            throw error
        }

        reload()
        guard let saved = getPlugin(pluginId) else {
            throw OmniPlatform.error("ROLLBACK_UNAVAILABLE", "回滚后加载插件失败")
        }
        return saved
    }

    public func setTrustLevel(_ id: String, trustLevel: String) throws {
        guard trustLevel == OmniPluginManifest.trustBlocked || trustLevel == OmniPluginManifest.trustUnverifiedLocal else {
            throw OmniPlatform.error("ACCESS_DENIED", "禁止手动提升扩展信任等级为 \(trustLevel)")
        }
        lock.lock()
        guard pluginMap[id] != nil else {
            lock.unlock()
            throw OmniPlatform.error("INVALID_INPUT", "插件不存在: \(id)")
        }
        var state = readState()
        var ov = state.plugins[id] ?? PluginOverrideRecord()
        ov.trustLevel = trustLevel
        if trustLevel == OmniPluginManifest.trustBlocked {
            ov.enabled = false
            ov.authorized = false
        }
        state.plugins[id] = ov
        writeState(state)
        lock.unlock()
        reload()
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
        lock.lock()
        let folder = userDir.appendingPathComponent(id, isDirectory: true)
        try? FileManager.default.removeItem(at: folder)
        let hasPinned = pinnedSnapshots.values.contains { $0.pluginId == id }
        if !hasPinned {
            try? FileManager.default.removeItem(at: versionsRoot.appendingPathComponent(id, isDirectory: true))
            var hist = readHistory()
            hist.extensions.removeValue(forKey: id)
            writeHistory(hist)
        }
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
