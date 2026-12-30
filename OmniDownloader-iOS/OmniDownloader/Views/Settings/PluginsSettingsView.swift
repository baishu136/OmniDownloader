import SwiftUI

private let iosNewPluginTemplate = """
{
  "schema": "omni-plugin/v1",
  "id": "my-custom-site",
  "name": "自定义站点插件",
  "version": "1.0.0",
  "author": "User",
  "description": "跨 Windows / Android / iOS 互通插件（支持 JSON 声明式与 JavaScriptCore JS 脚本）",
  "kind": "declarative",
  "enabled": true,
  "priority": 220,
  "platforms": ["*"],
  "capabilities": ["extractVideo"],
  "urlPatterns": ["^https?://example\\\\.com/video/.+"],
  "config": {},
  "declarative": {
    "mode": "direct_url",
    "defaultExt": "mp4"
  }
}
"""

/// iOS 统一核心服务与三层插件管理界面（与 Windows / Android .omniplugin.json 互通）。
struct PluginsSettingsView: View {
    @ObservedObject private var store = OmniCoreService.shared.store
    @AppStorage("omni.language") private var language = "system"
    @State private var specs: [CoreSpecSummary] = []
    @State private var platformCount: Int = 22

    @State private var showEditor = false
    @State private var editorTitle = ""
    @State private var editorText = ""
    @State private var editorError = ""
    @State private var editingSpecId: String?
    @State private var editorIsImport = false

    @State private var testingPlugin: StoredOmniPlugin?
    @State private var testURL = ""
    @State private var testCapability = "extractVideo"
    @State private var testBusy = false
    @State private var testResult: OmniPluginTestResult?
    @State private var showDiagnostics = false
    @State private var diagnostics: ExtensionDiagnosticsSnapshot?
    @State private var toast = ""

    private var core: OmniCoreService { OmniCoreService.shared }
    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        List {
            // 核心概览
            Section(header: Text(L("统一核心状态"))) {
                VStack(alignment: .leading, spacing: 6) {
                    HStack {
                        Text("OmniUnifiedCore v2")
                            .font(.headline)
                        Spacer()
                        Text(L("JavaScriptCore 就绪"))
                            .font(.caption.weight(.medium))
                            .padding(.horizontal, 8)
                            .padding(.vertical, 3)
                            .background(OmniPalette.primary.opacity(0.14), in: Capsule())
                            .foregroundColor(OmniPalette.primary)
                    }
                    Text(OmniLocalization.fmt(
                        "共享平台表 %d 站 · 已启用 %d/%d 插件 · 兼容 JSON 声明式 / JS / 网页抓包",
                        platformCount,
                        store.plugins.filter { $0.manifest.enabled }.count,
                        store.plugins.count,
                        language: language
                    ))
                        .font(.caption)
                        .foregroundColor(.secondary)
                }
                .padding(.vertical, 4)

                HStack(spacing: 12) {
                    Button {
                        editingSpecId = nil
                        editorIsImport = true
                        editorTitle = L("新建 / 粘贴插件 (.omniplugin.json)")
                        editorText = iosNewPluginTemplate
                        editorError = ""
                        showEditor = true
                    } label: {
                        Label(L("新建/粘贴插件"), systemImage: "plus.circle.fill")
                    }
                    Spacer()
                    Button {
                        diagnostics = store.diagnosticsSnapshot()
                        showDiagnostics = true
                    } label: {
                        Label(L("运行诊断"), systemImage: "stethoscope")
                    }
                    Spacer()
                    Button {
                        core.reload()
                        refreshMeta()
                        toast = L("已热重载共享核心规范与全部插件")
                    } label: {
                        Label(L("热重载"), systemImage: "arrow.clockwise")
                    }
                }
            }

            // 插件列表
            Section(header: Text(L("已安装插件"))) {
                ForEach(store.plugins) { stored in
                    VStack(alignment: .leading, spacing: 8) {
                        HStack {
                            VStack(alignment: .leading, spacing: 2) {
                                Text(stored.manifest.name)
                                    .font(.subheadline.weight(.semibold))
                                let trustLabel: String = {
                                    switch stored.manifest.trustLevel ?? OmniPluginManifest.trustUnverifiedLocal {
                                    case OmniPluginManifest.trustBuiltin: return L("内置可信")
                                    case OmniPluginManifest.trustVerifiedOfficial: return L("官方验证")
                                    case OmniPluginManifest.trustVerifiedThirdParty: return L("三方验证")
                                    case OmniPluginManifest.trustBlocked: return L("已封禁")
                                    default: return L("本地未验证")
                                    }
                                }()
                                Text(OmniLocalization.fmt(
                                    "%s · %s · v%s · 优先级 %d",
                                    stored.kindLabel, trustLabel, stored.manifest.version, stored.manifest.priority,
                                    language: language
                                ))
                                    .font(.caption)
                                    .foregroundColor(stored.compatibleWithIOS ? OmniPalette.primary : .orange)
                            }
                            Spacer()
                            Toggle("", isOn: Binding(
                                get: { stored.manifest.enabled },
                                set: { store.setEnabled(stored.id, enabled: $0) }
                            ))
                            .labelsHidden()
                        }

                        if let desc = stored.manifest.description, !desc.isEmpty {
                            Text(desc)
                                .font(.caption)
                                .foregroundColor(.secondary)
                                .lineLimit(2)
                        }

                        let perms = (stored.manifest.permissions ?? []).isEmpty ? L("无特权") : (stored.manifest.permissions ?? []).joined(separator: ", ")
                        Text(OmniLocalization.fmt("权限：%s", perms, language: language))
                            .font(.caption2)
                            .foregroundColor(.secondary)
                            .lineLimit(1)

                        HStack(spacing: 14) {
                            Button(L("编辑")) {
                                editingSpecId = nil
                                editorIsImport = false
                                editorTitle = OmniLocalization.fmt("编辑插件 · %s", stored.id, language: language)
                                editorText = (try? store.exportPluginJson(stored.id)) ?? "{}"
                                editorError = ""
                                showEditor = true
                            }
                            .font(.caption.weight(.medium))

                            Button(L("测试")) {
                                testingPlugin = stored
                                testResult = nil
                            }
                            .font(.caption.weight(.medium))

                            if store.canRollback(stored.id) {
                                Button(L("回滚")) {
                                    do {
                                        let restored = try store.rollbackPlugin(stored.id)
                                        toast = OmniLocalization.fmt("已回滚 %s 至 v%s", stored.id, restored.manifest.version, language: language)
                                    } catch {
                                        toast = OmniLocalization.fmt("回滚失败：%s", error.localizedDescription, language: language)
                                    }
                                }
                                .font(.caption.weight(.medium))
                            }

                            Button(L("复制 JSON")) {
                                if let exported = try? store.exportPluginJson(stored.id) {
                                    UIPasteboard.general.string = exported
                                    toast = L("已复制可移植 JSON（可导入 Windows / Android）")
                                }
                            }
                            .font(.caption.weight(.medium))

                            if !stored.builtin {
                                let isBlocked = stored.manifest.trustLevel == OmniPluginManifest.trustBlocked
                                Button(L(isBlocked ? "解封" : "封禁")) {
                                    do {
                                        let targetTrust = isBlocked
                                            ? OmniPluginManifest.trustUnverifiedLocal
                                            : OmniPluginManifest.trustBlocked
                                        try store.setTrustLevel(stored.id, trustLevel: targetTrust)
                                        toast = OmniLocalization.fmt(isBlocked ? "已解封 %s" : "已封禁并停用 %s", stored.id, language: language)
                                    } catch {
                                        toast = error.localizedDescription
                                    }
                                }
                                .font(.caption.weight(.medium))
                                .foregroundColor(isBlocked ? OmniPalette.primary : .orange)
                            }

                            Spacer()

                            Button(L(stored.builtin ? "重置" : "删除"), role: .destructive) {
                                store.deleteOrReset(stored.id)
                                toast = L(stored.builtin ? "已重置内置插件" : "已删除插件")
                            }
                            .font(.caption)
                        }
                        .buttonStyle(.borderless)
                    }
                    .padding(.vertical, 4)
                }
            }

            // 可编辑核心规范
            Section(header: Text(L("可编辑共享核心规范 (JSON)"))) {
                ForEach(specs) { spec in
                    Button {
                        editingSpecId = spec.id
                        editorTitle = OmniLocalization.fmt("编辑规范 · %s", spec.file, language: language)
                        editorText = core.specs.getSpecText(spec.id)
                        editorError = ""
                        showEditor = true
                    } label: {
                        HStack {
                            VStack(alignment: .leading, spacing: 2) {
                                Text("\(spec.title) (\(spec.file))")
                                    .font(.subheadline.weight(.medium))
                                    .foregroundColor(.primary)
                                Text(spec.description)
                                    .font(.caption)
                                    .foregroundColor(.secondary)
                                    .lineLimit(2)
                            }
                            Spacer()
                            Text(L(spec.overridden ? "已自定义" : "默认"))
                                .font(.caption)
                                .foregroundColor(spec.overridden ? OmniPalette.primary : .secondary)
                        }
                    }
                }
            }

            // 内置解析器开关
            Section(header: Text(L("内置解析器路由开关"))) {
                ForEach(store.builtinResolvers) { res in
                    Toggle(isOn: Binding(
                        get: { res.enabled },
                        set: { store.setEnabled(res.id, enabled: $0) }
                    )) {
                        VStack(alignment: .leading, spacing: 2) {
                            Text(res.name).font(.subheadline.weight(.medium))
                            Text(res.description).font(.caption).foregroundColor(.secondary)
                        }
                    }
                }
            }

            if !toast.isEmpty {
                Section {
                    Text(toast).font(.caption).foregroundColor(OmniPalette.primary)
                }
            }
        }
        .navigationTitle(L("核心服务与插件"))
        .navigationBarTitleDisplayMode(.inline)
        .omniHideTabBarOnPush()
        .onAppear { refreshMeta() }
        .sheet(isPresented: $showEditor) {
            OmniNavigationContainer {
                VStack(spacing: 10) {
                    TextEditor(text: $editorText)
                        .font(.system(.caption, design: .monospaced))
                        .disableAutocorrection(true)
                        .textInputAutocapitalization(.never)
                        .padding(8)
                        .background(OmniPalette.surfaceVariant.opacity(0.6), in: RoundedRectangle(cornerRadius: 12))

                    if !editorError.isEmpty {
                        Text(editorError)
                            .font(.caption)
                            .foregroundColor(.red)
                            .frame(maxWidth: .infinity, alignment: .leading)
                    }
                }
                .padding()
                .navigationTitle(editorTitle)
                .navigationBarTitleDisplayMode(.inline)
                .toolbar {
                    ToolbarItem(placement: .cancellationAction) {
                        Button(L("关闭")) { showEditor = false }
                    }
                    ToolbarItem(placement: .primaryAction) {
                        Button(L("校验并保存")) {
                            do {
                                if let specId = editingSpecId {
                                    try core.specs.saveOverride(specId, jsonText: editorText)
                                    toast = L("规范校验通过并已热生效")
                                } else if editorIsImport {
                                    let saved = try store.importPlugin(editorText)
                                    toast = L(saved.manifest.enabled
                                        ? "插件已导入并热生效"
                                        : "代码插件已安全导入（默认禁用，请审核后手动开启）")
                                } else {
                                    try store.upsertPlugin(editorText)
                                    toast = L("校验通过并已热生效")
                                }
                                refreshMeta()
                                showEditor = false
                            } catch {
                                editorError = error.localizedDescription
                            }
                        }
                    }
                    ToolbarItem(placement: .bottomBar) {
                        if let specId = editingSpecId {
                            Button(L("恢复默认规范"), role: .destructive) {
                                core.specs.resetOverride(specId)
                                editorText = core.specs.getSpecText(specId)
                                refreshMeta()
                            }
                        }
                    }
                }
            }
        }
        .sheet(item: $testingPlugin) { plugin in
            OmniNavigationContainer {
                Form {
                    Section(header: Text(L("测试输入"))) {
                        TextField(L("输入测试链接…"), text: $testURL)
                            .disableAutocorrection(true)
                            .textInputAutocapitalization(.never)
                            .keyboardType(.URL)
                        Picker(L("能力钩子"), selection: $testCapability) {
                            Text(L("视频解析 (extractVideo)")).tag("extractVideo")
                            Text(L("图文解析 (extractImages)")).tag("extractImages")
                        }
                        Button(L(testBusy ? "测试中…" : "执行沙盒测试")) {
                            testBusy = true
                            Task {
                                testResult = await core.testPlugin(id: plugin.id, url: testURL.trimmingCharacters(in: .whitespacesAndNewlines), capability: testCapability)
                                testBusy = false
                            }
                        }
                        .disabled(testBusy || testURL.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    }

                    if let res = testResult {
                        Section(header: Text(OmniLocalization.fmt("测试结果 (%dms)", res.elapsedMs, language: language))) {
                            Text(res.summary)
                                .font(.caption)
                                .foregroundColor(res.ok ? OmniPalette.primary : .red)
                            if !res.rawOutput.isEmpty {
                                ScrollView {
                                    Text(res.rawOutput)
                                        .font(.system(.caption2, design: .monospaced))
                                        .frame(maxWidth: .infinity, alignment: .leading)
                                }
                                .frame(maxHeight: 240)
                            }
                        }
                    }
                }
                .navigationTitle(OmniLocalization.fmt("测试 · %s", plugin.manifest.name, language: language))
                .navigationBarTitleDisplayMode(.inline)
                .toolbar {
                    ToolbarItem(placement: .cancellationAction) {
                        Button(L("关闭")) { testingPlugin = nil }
                    }
                }
            }
        }
        .sheet(isPresented: $showDiagnostics) {
            OmniNavigationContainer {
                List {
                    if let d = diagnostics {
                        Section(header: Text(L("扩展运行时快照（按需刷新）"))) {
                            LabeledContent(L("核心版本"), value: d.hostCoreVersion)
                            LabeledContent(L("已安装扩展"), value: "\(d.totalPlugins)")
                            LabeledContent(L("已启用 / 已封禁"), value: "\(d.enabledPlugins) / \(d.blockedPlugins)")
                            LabeledContent(L("运行中快照锁定"), value: "\(d.pinnedSnapshotCount)")
                            LabeledContent(L("启动恢复事务数"), value: "\(d.recoveredOnBootCount)")
                            LabeledContent(L("可回滚扩展"), value: d.rollbackCapableIds.isEmpty ? L("无") : d.rollbackCapableIds.joined(separator: ", "))
                        }
                    }
                    Section {
                        Button(L("刷新诊断快照")) {
                            diagnostics = store.diagnosticsSnapshot()
                        }
                    }
                }
                .navigationTitle(L("扩展运行诊断"))
                .navigationBarTitleDisplayMode(.inline)
                .toolbar {
                    ToolbarItem(placement: .cancellationAction) {
                        Button(L("关闭")) { showDiagnostics = false }
                    }
                }
            }
        }
    }

    private func refreshMeta() {
        specs = core.specs.listEditableSpecs()
        platformCount = max(22, core.specs.platformOrder().count)
    }
}
