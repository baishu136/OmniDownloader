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

    var body: some View {
        List {
            // 核心概览
            Section(header: Text("统一核心状态")) {
                VStack(alignment: .leading, spacing: 6) {
                    HStack {
                        Text("OmniUnifiedCore v2")
                            .font(.headline)
                        Spacer()
                        Text("JavaScriptCore 就绪")
                            .font(.caption.weight(.medium))
                            .padding(.horizontal, 8)
                            .padding(.vertical, 3)
                            .background(OmniPalette.primary.opacity(0.14), in: Capsule())
                            .foregroundColor(OmniPalette.primary)
                    }
                    Text("共享平台表 \(platformCount) 站 · 已启用 \(store.plugins.filter { $0.manifest.enabled }.count)/\(store.plugins.count) 插件 · 兼容 JSON 声明式 / JS / 网页抓包")
                        .font(.caption)
                        .foregroundColor(.secondary)
                }
                .padding(.vertical, 4)

                HStack(spacing: 12) {
                    Button {
                        editingSpecId = nil
                        editorIsImport = true
                        editorTitle = "新建 / 粘贴插件 (.omniplugin.json)"
                        editorText = iosNewPluginTemplate
                        editorError = ""
                        showEditor = true
                    } label: {
                        Label("新建/粘贴插件", systemImage: "plus.circle.fill")
                    }
                    Spacer()
                    Button {
                        diagnostics = store.diagnosticsSnapshot()
                        showDiagnostics = true
                    } label: {
                        Label("运行诊断", systemImage: "stethoscope")
                    }
                    Spacer()
                    Button {
                        core.reload()
                        refreshMeta()
                        toast = "已热重载共享核心规范与全部插件"
                    } label: {
                        Label("热重载", systemImage: "arrow.clockwise")
                    }
                }
            }

            // 插件列表
            Section(header: Text("已安装插件")) {
                ForEach(store.plugins) { stored in
                    VStack(alignment: .leading, spacing: 8) {
                        HStack {
                            VStack(alignment: .leading, spacing: 2) {
                                Text(stored.manifest.name)
                                    .font(.subheadline.weight(.semibold))
                                let trustLabel: String = {
                                    switch stored.manifest.trustLevel ?? OmniPluginManifest.trustUnverifiedLocal {
                                    case OmniPluginManifest.trustBuiltin: return "内置可信"
                                    case OmniPluginManifest.trustVerifiedOfficial: return "官方验证"
                                    case OmniPluginManifest.trustVerifiedThirdParty: return "三方验证"
                                    case OmniPluginManifest.trustBlocked: return "已封禁"
                                    default: return "本地未验证"
                                    }
                                }()
                                Text("\(stored.kindLabel) · \(trustLabel) · v\(stored.manifest.version) · 优先级 \(stored.manifest.priority)")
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

                        let perms = (stored.manifest.permissions ?? []).isEmpty ? "无特权" : (stored.manifest.permissions ?? []).joined(separator: ", ")
                        Text("权限：\(perms)")
                            .font(.caption2)
                            .foregroundColor(.secondary)
                            .lineLimit(1)

                        HStack(spacing: 14) {
                            Button("编辑") {
                                editingSpecId = nil
                                editorIsImport = false
                                editorTitle = "编辑插件 · \(stored.id)"
                                editorText = (try? store.exportPluginJson(stored.id)) ?? "{}"
                                editorError = ""
                                showEditor = true
                            }
                            .font(.caption.weight(.medium))

                            Button("测试") {
                                testingPlugin = stored
                                testResult = nil
                            }
                            .font(.caption.weight(.medium))

                            if store.canRollback(stored.id) {
                                Button("回滚") {
                                    do {
                                        let restored = try store.rollbackPlugin(stored.id)
                                        toast = "已回滚 \(stored.id) 至 v\(restored.manifest.version)"
                                    } catch {
                                        toast = "回滚失败：\(error.localizedDescription)"
                                    }
                                }
                                .font(.caption.weight(.medium))
                            }

                            Button("复制 JSON") {
                                if let exported = try? store.exportPluginJson(stored.id) {
                                    UIPasteboard.general.string = exported
                                    toast = "已复制可移植 JSON（可导入 Windows / Android）"
                                }
                            }
                            .font(.caption.weight(.medium))

                            if !stored.builtin {
                                let isBlocked = stored.manifest.trustLevel == OmniPluginManifest.trustBlocked
                                Button(isBlocked ? "解封" : "封禁") {
                                    do {
                                        let targetTrust = isBlocked
                                            ? OmniPluginManifest.trustUnverifiedLocal
                                            : OmniPluginManifest.trustBlocked
                                        try store.setTrustLevel(stored.id, trustLevel: targetTrust)
                                        toast = isBlocked ? "已解封 \(stored.id)" : "已封禁并停用 \(stored.id)"
                                    } catch {
                                        toast = error.localizedDescription
                                    }
                                }
                                .font(.caption.weight(.medium))
                                .foregroundColor(isBlocked ? OmniPalette.primary : .orange)
                            }

                            Spacer()

                            Button(stored.builtin ? "重置" : "删除", role: .destructive) {
                                store.deleteOrReset(stored.id)
                                toast = stored.builtin ? "已重置内置插件" : "已删除插件"
                            }
                            .font(.caption)
                        }
                        .buttonStyle(.borderless)
                    }
                    .padding(.vertical, 4)
                }
            }

            // 可编辑核心规范
            Section(header: Text("可编辑共享核心规范 (JSON)")) {
                ForEach(specs) { spec in
                    Button {
                        editingSpecId = spec.id
                        editorTitle = "编辑规范 · \(spec.file)"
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
                            Text(spec.overridden ? "已自定义" : "默认")
                                .font(.caption)
                                .foregroundColor(spec.overridden ? OmniPalette.primary : .secondary)
                        }
                    }
                }
            }

            // 内置解析器开关
            Section(header: Text("内置解析器路由开关")) {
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
        .navigationTitle("核心服务与插件")
        .navigationBarTitleDisplayMode(.inline)
        .onAppear { refreshMeta() }
        .sheet(isPresented: $showEditor) {
            NavigationStack {
                VStack(spacing: 10) {
                    TextEditor(text: $editorText)
                        .font(.system(.caption, design: .monospaced))
                        .autocorrectionDisabled(true)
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
                        Button("关闭") { showEditor = false }
                    }
                    ToolbarItem(placement: .primaryAction) {
                        Button("校验并保存") {
                            do {
                                if let specId = editingSpecId {
                                    try core.specs.saveOverride(specId, jsonText: editorText)
                                    toast = "规范校验通过并已热生效"
                                } else if editorIsImport {
                                    let saved = try store.importPlugin(editorText)
                                    toast = saved.manifest.enabled
                                        ? "插件已导入并热生效"
                                        : "代码插件已安全导入（默认禁用，请审核后手动开启）"
                                } else {
                                    try store.upsertPlugin(editorText)
                                    toast = "校验通过并已热生效"
                                }
                                refreshMeta()
                                showEditor = false
                            } catch {
                                editorError = error.localizedDescription
                            }
                        }
                    }
                    if let specId = editingSpecId {
                        ToolbarItem(placement: .bottomBar) {
                            Button("恢复默认规范", role: .destructive) {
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
            NavigationStack {
                Form {
                    Section(header: Text("测试输入")) {
                        TextField("输入测试链接…", text: $testURL)
                            .autocorrectionDisabled(true)
                            .textInputAutocapitalization(.never)
                            .keyboardType(.URL)
                        Picker("能力钩子", selection: $testCapability) {
                            Text("视频解析 (extractVideo)").tag("extractVideo")
                            Text("图文解析 (extractImages)").tag("extractImages")
                        }
                        Button(testBusy ? "测试中…" : "执行沙盒测试") {
                            testBusy = true
                            Task {
                                testResult = await core.testPlugin(id: plugin.id, url: testURL.trimmingCharacters(in: .whitespacesAndNewlines), capability: testCapability)
                                testBusy = false
                            }
                        }
                        .disabled(testBusy || testURL.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    }

                    if let res = testResult {
                        Section(header: Text("测试结果 (\(res.elapsedMs)ms)")) {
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
                .navigationTitle("测试 · \(plugin.manifest.name)")
                .navigationBarTitleDisplayMode(.inline)
                .toolbar {
                    ToolbarItem(placement: .cancellationAction) {
                        Button("关闭") { testingPlugin = nil }
                    }
                }
            }
        }
        .sheet(isPresented: $showDiagnostics) {
            NavigationStack {
                List {
                    if let d = diagnostics {
                        Section(header: Text("扩展运行时快照（按需刷新）")) {
                            LabeledContent("核心版本", value: d.hostCoreVersion)
                            LabeledContent("已安装扩展", value: "\(d.totalPlugins)")
                            LabeledContent("已启用 / 已封禁", value: "\(d.enabledPlugins) / \(d.blockedPlugins)")
                            LabeledContent("运行中快照锁定", value: "\(d.pinnedSnapshotCount)")
                            LabeledContent("启动恢复事务数", value: "\(d.recoveredOnBootCount)")
                            LabeledContent("可回滚扩展", value: d.rollbackCapableIds.isEmpty ? "无" : d.rollbackCapableIds.joined(separator: ", "))
                        }
                    }
                    Section {
                        Button("刷新诊断快照") {
                            diagnostics = store.diagnosticsSnapshot()
                        }
                    }
                }
                .navigationTitle("扩展运行诊断")
                .navigationBarTitleDisplayMode(.inline)
                .toolbar {
                    ToolbarItem(placement: .cancellationAction) {
                        Button("关闭") { showDiagnostics = false }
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
