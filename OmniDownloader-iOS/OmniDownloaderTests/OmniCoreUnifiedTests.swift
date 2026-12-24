import XCTest
@testable import OmniDownloader

final class OmniCoreUnifiedTests: XCTestCase {

    func testSpecsLoadEditValidateAndReset() throws {
        let tmp = FileManager.default.temporaryDirectory.appendingPathComponent("omni_ios_specs_\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: tmp) }

        let specs = OmniCoreSpecs(
            defaultReader: { fileName in
                switch fileName {
                case "platforms.json":
                    return Data("""
                    {"schema":"omni-platforms/v1","version":1,"platforms":[{"id":"youtube","name":"YouTube","hosts":["youtube.com","youtu.be"]},{"id":"bilibili","name":"哔哩哔哩","hosts":["bilibili.com","b23.tv"]}]}
                    """.utf8)
                case "policies.json":
                    return Data("""
                    {"schema":"omni-policies/v1","version":1,"router":{"breakerWindowSec":600,"breakerThreshold":3,"breakerOpenSec":900},"limits":{"maxPluginTimeoutMs":15000}}
                    """.utf8)
                case "error_catalog.json":
                    return Data("""
                    {"schema":"omni-error-catalog/v1","version":1,"errors":{"PLUGIN_ERROR":{"numericCode":3011}}}
                    """.utf8)
                default:
                    return Data("{}".utf8)
                }
            },
            overrideDir: tmp
        )

        XCTAssertEqual(specs.detectPlatform("https://b23.tv/Rz4IMft"), "哔哩哔哩")
        XCTAssertEqual(specs.pluginTimeoutSec(), 15.0)

        let updated = specs.getSpecText("policies").replacingOccurrences(of: "15000", with: "8000")
        try specs.saveOverride("policies", jsonText: updated)
        XCTAssertTrue(specs.hasOverride("policies"))
        XCTAssertEqual(specs.pluginTimeoutSec(), 8.0)

        specs.resetOverride("policies")
        XCTAssertFalse(specs.hasOverride("policies"))
        XCTAssertEqual(specs.pluginTimeoutSec(), 15.0)
    }

    func testJavaScriptCorePluginExecutionAndDeclarativeSSRFGuard() async throws {
        let tmp = FileManager.default.temporaryDirectory.appendingPathComponent("omni_ios_plugins_\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: tmp) }

        let store = OmniPluginStore(builtinLoader: { [] }, rootDir: tmp)
        let saved = try store.upsertPlugin("""
        {
          "schema": "omni-plugin/v1",
          "id": "ios-jsc-sample",
          "name": "iOS JSC 跨端测试插件",
          "version": "1.0.0",
          "kind": "js",
          "enabled": true,
          "priority": 300,
          "platforms": ["*"],
          "capabilities": ["extractVideo"],
          "urlPatterns": ["^https://example\\\\.com/watch/"],
          "script": "var OmniPlugin = { extractVideo: function(ctx, omni) { var res = omni.http.get(ctx.url, {}); var t = omni.html.meta(res.body, 'og:title'); var v = omni.html.meta(res.body, 'og:video'); var h = omni.crypto.sha256(ctx.url).slice(0, 8); return { title: t + ' [' + h + ']', platform: ctx.platform, url: ctx.url, formats: [{ formatId: 'jsc-hd', qualityLabel: '1080p', ext: 'mp4', url: v, hasAudio: true, hasVideo: true }] }; } };"
        }
        """)
        XCTAssertTrue(saved.compatibleWithIOS)

        let bootstrapURL = Bundle(for: OmniCoreUnifiedTests.self).url(forResource: "omni_bridge_bootstrap", withExtension: "js", subdirectory: "OmniCore/scripts")
            ?? Bundle.main.url(forResource: "omni_bridge_bootstrap", withExtension: "js", subdirectory: "OmniCore/scripts")
        let bootstrapText = (bootstrapURL.flatMap { try? String(contentsOf: $0, encoding: .utf8) }) ?? """
        (function(root){
          function callHost(op,p){return JSON.parse(root.__omni_host_call(op,JSON.stringify(p||{}))).data;}
          root.omni={http:{get:function(u,h){return callHost('http.request',{method:'GET',url:u,headers:h||{}});}},html:{meta:function(b,k){var m=new RegExp('<meta[^>]+property=["\\']'+k+'["\\'][^>]+content=["\\']([^"\\']+)["\\']','i').exec(b);return m?m[1]:'';}},crypto:{sha256:function(t){return callHost('crypto.sha256',{text:t});}}};
          root.__omni_invoke_plugin=function(hook,ctxJson){var ctx=JSON.parse(ctxJson);return JSON.stringify({ok:true,skipped:false,result:root.OmniPlugin[hook](ctx,root.omni)});};
        })(globalThis);
        """

        let runtime = OmniPluginRuntime(bootstrapReader: { bootstrapText })
        let html = "<html><head><meta property=\"og:title\" content=\"JSC解析成功\"/><meta property=\"og:video\" content=\"https://cdn.example.com/ios.mp4\"/></head></html>"
        let out = try await runtime.executeJS(
            plugin: saved.manifest,
            hook: "extractVideo",
            url: "https://example.com/watch/9",
            platform: "网络视频",
            contentId: "9",
            allowPrivate: true,
            httpOverride: { _, _, _, _ in (200, html) }
        )
        XCTAssertNotNil(out)
        let meta = runtime.toVideoMetadata(out ?? [:], fallbackUrl: "https://example.com/watch/9", fallbackSite: "网络视频", pluginId: saved.id)
        XCTAssertNotNil(meta)
        XCTAssertTrue(meta?.title.contains("JSC解析成功") == true)
        XCTAssertEqual(meta?.availableVideoFormats.first?.sourceUrl, "https://cdn.example.com/ios.mp4")

        // SSRF 阻断本地回环地址
        XCTAssertThrowsError(try runtime.assertPublicHttpURL("http://127.0.0.1:58100/api/settings", allowPrivate: false))
    }
}
