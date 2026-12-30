import Foundation

enum OmniLocalization {
    private static let lock = NSLock()
    private static var cachedSystemCode: String?
    private static let localeObserver: NSObjectProtocol = NotificationCenter.default.addObserver(
        forName: NSLocale.currentLocaleDidChangeNotification,
        object: nil,
        queue: nil
    ) { _ in
        lock.lock()
        cachedSystemCode = nil
        lock.unlock()
    }

    /// 使用 JSONSerialization 替代 JSONDecoder，显著降低 761KB 本地化字典冷启动反序列化耗时。
    private static let values: [String: [String: String]] = {
        _ = localeObserver
        guard let file = Bundle.main.url(forResource: "strings", withExtension: "json"),
              let data = try? Data(contentsOf: file),
              let raw = try? JSONSerialization.jsonObject(with: data, options: []),
              let decoded = raw as? [String: [String: String]] else {
            return [:]
        }
        return decoded
    }()

    private static func resolveCode(for choice: String) -> String {
        if choice == "system" {
            lock.lock()
            if let hit = cachedSystemCode {
                lock.unlock()
                return hit
            }
            lock.unlock()
            let code = normalizeLocale(Locale.preferredLanguages.first ?? "en")
            lock.lock()
            cachedSystemCode = code
            lock.unlock()
            return code
        }
        return normalizeLocale(choice)
    }

    private static func normalizeLocale(_ locale: String) -> String {
        if locale.hasPrefix("zh") {
            return (locale.contains("Hant") || locale.contains("TW") || locale.contains("HK")) ? "zh-TW" : "zh-CN"
        }
        if locale.hasPrefix("ja") { return "ja" }
        return "en"
    }

    static func text(_ source: String, language: String? = nil) -> String {
        let choice = language ?? UserDefaults.standard.string(forKey: "omni.language") ?? "system"
        let code = resolveCode(for: choice)
        return values[code]?[source] ?? source
    }

    static func fmt(_ source: String, _ args: CVarArg..., language: String? = nil) -> String {
        let template = text(source, language: language)
        let normalized = template.contains("%s") ? template.replacingOccurrences(of: "%s", with: "%@") : template
        return String(format: normalized, arguments: args)
    }
}
