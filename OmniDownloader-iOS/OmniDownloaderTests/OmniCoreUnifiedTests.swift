import XCTest
@testable import OmniDownloader

final class OmniCoreUnifiedTests: XCTestCase {

    @MainActor func testExtensionVersionPrecedence() {
        XCTAssertEqual(OmniPluginStore.compareVersions("v2.0", "2.0.0+win.12"), 0)
        let versions = ["2.0.0-1", "2.0.0-beta", "2.0.0-beta.0", "2.0.0-rc.2", "2.0.0-rc.10",
                        "2.0.0", "2.0.1-dev", "10", "100000000000000000000"]
        for (left, right) in zip(versions, versions.dropFirst()) {
            XCTAssertLessThan(OmniPluginStore.compareVersions(left, right), 0)
            XCTAssertGreaterThan(OmniPluginStore.compareVersions(right, left), 0)
        }
    }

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

        let runtimeDefault = OmniPluginRuntime(bootstrapReader: { bootstrapText })
        // iOS 安全门禁：默认拒绝运行未验证本地 JS 插件（防止 JavaScriptCore 无法中断的死循环）
        do {
            _ = try await runtimeDefault.executeJS(
                plugin: saved.manifest,
                hook: "extractVideo",
                url: "https://example.com/watch/9",
                platform: "网络视频",
                contentId: "9",
                allowPrivate: true,
                httpOverride: { _, _, _, _ in (200, "<html></html>") }
            )
            XCTFail("默认策略必须拦截未验证本地 JS 插件")
        } catch {
            XCTAssertTrue(error.localizedDescription.contains("ACCESS_DENIED"))
        }

        // 受信任内置 / 显式授权调试模式下可正常在 JSC 执行跨端脚本
        var trustedManifest = saved.manifest
        trustedManifest.trustLevel = OmniPluginManifest.trustBuiltin
        let html = "<html><head><meta property=\"og:title\" content=\"JSC解析成功\"/><meta property=\"og:video\" content=\"https://cdn.example.com/ios.mp4\"/></head></html>"
        let out = try await runtimeDefault.executeJS(
            plugin: trustedManifest,
            hook: "extractVideo",
            url: "https://example.com/watch/9",
            platform: "网络视频",
            contentId: "9",
            allowPrivate: true,
            httpOverride: { _, _, _, _ in (200, html) }
        )
        XCTAssertNotNil(out)
        let meta = runtimeDefault.toVideoMetadata(out ?? [:], fallbackUrl: "https://example.com/watch/9", fallbackSite: "网络视频", pluginId: saved.id)
        XCTAssertNotNil(meta)
        XCTAssertTrue(meta?.title.contains("JSC解析成功") == true)
        XCTAssertEqual(meta?.availableVideoFormats.first?.sourceUrl, "https://cdn.example.com/ios.mp4")

        // SSRF 阻断本地回环、IPv6 映射回环、非标准 IPv4 字面量、CGNAT 与内嵌凭据 URL
        for bad in [
            "http://127.0.0.1:58100/api/settings",
            "http://127.1/secret",
            "http://2130706433/secret",
            "http://0x7f000001/secret",
            "http://[::1]:58100/api/settings",
            "http://[::ffff:127.0.0.1]/secret",
            "http://100.64.0.1/cgnat",
            "https://user:pass@example.com/p"
        ] {
            XCTAssertThrowsError(try runtimeDefault.assertPublicHttpURL(bad, allowPrivate: false), "Expected SSRF block for \(bad)")
        }

        // 外部导入未验证代码插件默认禁用且降级为 unverified_local；ReDoS 嵌套量词正则被拦截
        let imported = try store.importPlugin("""
        {
          "schema": "omni-plugin/v1",
          "id": "ios-imported-untrusted",
          "name": "外部导入 JS",
          "version": "1.0.0",
          "kind": "js",
          "enabled": true,
          "priority": 100,
          "platforms": ["*"],
          "trustLevel": "verified_official",
          "script": "var OmniPlugin = {};"
        }
        """)
        XCTAssertFalse(imported.manifest.enabled)
        XCTAssertEqual(imported.manifest.authorized, false)
        XCTAssertEqual(imported.manifest.trustLevel, OmniPluginManifest.trustUnverifiedLocal)
        XCTAssertThrowsError(try OmniPluginManifest.assertSafeRegex("(a+)+$", fieldName: "test"))
    }

    func testV2ContractRoundtripAndSourceRefPrivacy() throws {
        let tmp = FileManager.default.temporaryDirectory.appendingPathComponent("omni_ios_v2_\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: tmp) }

        let store = OmniPluginStore(builtinLoader: { [] }, rootDir: tmp)
        // V1 兼容默认推导校验
        let v1 = try OmniPluginManifest.parseAndValidate("""
        {
          "schema": "omni-plugin/v1",
          "id": "ios-v1-compat",
          "name": "iOS V1 兼容测试",
          "version": "1.0.0",
          "kind": "declarative",
          "enabled": true,
          "priority": 200,
          "platforms": ["*"],
          "declarative": { "mode": "http_json", "requestUrl": "https://api.example.com/item", "mediaUrlPath": "url" }
        }
        """)
        XCTAssertEqual(v1.apiVersion, 1)
        XCTAssertEqual(v1.minCoreVersion, "1.0.0")
        XCTAssertEqual(v1.architectures, ["any"])
        XCTAssertEqual(v1.resourceProfile, "standard")
        XCTAssertEqual(v1.effectivePermissions(), Set(["network"]))

        let v2Json = """
        {
          "schema": "omni-plugin/v2",
          "apiVersion": 2,
          "minCoreVersion": "1.0.0",
          "id": "ios-v2-roundtrip",
          "name": "iOS V2 元数据往返测试",
          "version": "2.1.0",
          "kind": "declarative",
          "enabled": true,
          "priority": 260,
          "platforms": ["*"],
          "targets": ["windows", "android", "ios"],
          "architectures": ["any"],
          "capabilities": ["extractVideo", "transformFormats"],
          "permissions": ["network.domain"],
          "allowedDomains": ["api.example.com"],
          "dependencies": ["ffmpeg"],
          "resourceProfile": "low",
          "artifacts": { "bundle": { "url": "https://example.com/p.omniplugin.json" } },
          "signature": "sig-ios-test",
          "declarative": { "mode": "direct_url", "defaultExt": "mp4" }
        }
        """
        _ = try store.importPlugin(v2Json)
        let exported = try store.exportPluginJson("ios-v2-roundtrip")
        let reparsed = try OmniPluginManifest.parseAndValidate(exported)
        XCTAssertEqual(reparsed.schema, "omni-plugin/v2")
        XCTAssertEqual(reparsed.apiVersion, 2)
        XCTAssertEqual(reparsed.minCoreVersion, "1.0.0")
        XCTAssertEqual(reparsed.architectures, ["any"])
        XCTAssertEqual(reparsed.permissions, ["network.domain"])
        XCTAssertEqual(reparsed.allowedDomains, ["api.example.com"])
        XCTAssertEqual(reparsed.dependencies, ["ffmpeg"])
        XCTAssertEqual(reparsed.resourceProfile, "low")
        XCTAssertNotNil(reparsed.artifacts?["bundle"])
        XCTAssertEqual(reparsed.signature, "sig-ios-test")

        let runtime = OmniPluginRuntime(bootstrapReader: { "" })
        let rawMedia: [String: Any] = [
            "mediaId": "watch-42",
            "title": "隐私与字段测试",
            "duration": 125,
            "formats": [
                [
                    "formatId": "https://cdn.example.com/bad-url-as-id.mp4?token=secret",
                    "qualityLabel": "4K",
                    "width": 3840,
                    "height": 2160,
                    "ext": "mp4",
                    "hasVideo": true,
                    "hasAudio": false,
                    "sizeBytes": 104857600,
                    "url": "https://cdn.example.com/bad-url-as-id.mp4?token=secret",
                    "httpHeaders": ["Authorization": "Bearer secret"]
                ]
            ]
        ]
        let meta = runtime.toVideoMetadata(rawMedia, fallbackUrl: "https://video.example.com/watch/42", fallbackSite: "网络视频", pluginId: "ios-v2-roundtrip")
        XCTAssertNotNil(meta)
        XCTAssertEqual(meta?.expectedDurationMs, 125000)
        XCTAssertEqual(meta?.durationText, "02:05")
        let fmt = meta?.availableVideoFormats.first
        XCTAssertNotNil(fmt)
        XCTAssertFalse(fmt!.formatId.hasPrefix("http"))
        XCTAssertEqual(fmt?.sizeBytes, 104857600)
        XCTAssertEqual(fmt?.isVideoOnly, true)
        XCTAssertNil(fmt?.sourceUrl)
        XCTAssertNil(fmt?.sourceHeaders)
        XCTAssertTrue(fmt?.sourceRef?.hasPrefix("sr_") == true)
        let resolved = runtime.sourceRefs.resolve(fmt!.sourceRef!)
        XCTAssertEqual(resolved?.headers["Authorization"], "Bearer secret")
        // 验证确定性 TTL 过期后不可直接 resolve，但可取回 refreshRecipe
        XCTAssertNil(runtime.sourceRefs.resolve(fmt!.sourceRef!, now: Date().timeIntervalSince1970 + 3600))
        XCTAssertEqual(runtime.sourceRefs.peekRefreshRecipe(fmt!.sourceRef!)?["originalUrl"], "https://video.example.com/watch/42")
    }
}
