import SwiftUI
import UniformTypeIdentifiers

/// 下载规则管理页：仅支持粘贴或导入 JSON（兼容 Android 1.0 / PC `.omnirule.json`）。
@MainActor
struct DownloadRulesSettingsView: View {
    @ObservedObject private var store = DownloadRulesStore.shared
    @AppStorage("omni.language") private var language = "system"
    @State private var importingFile = false
    @State private var showingPasteSheet = false
    @State private var pasteDraft = ""
    @State private var notice = ""
    @State private var isError = false
    @State private var pendingDeleteRule: DownloadRule?

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        List {
            // 主开关与导入入口
            Section(
                footer: Text(L("规则兼容 .omnirule.json 格式，支持单条对象、数组或包含 rules 的 JSON，仅支持导入/粘贴管理。"))
            ) {
                Toggle(isOn: $store.rulesEnabled) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(L("启用下载规则"))
                        Text(L("解析完成后自动匹配并预选下载参数"))
                            .font(.caption)
                            .foregroundColor(OmniPalette.secondary)
                    }
                }
                .onChange(of: store.rulesEnabled) { _ in OmniHaptics.lightTap() }

                Button {
                    pasteDraft = ""
                    showingPasteSheet = true
                } label: {
                    Label(L("粘贴规则 JSON"), systemImage: "doc.on.clipboard")
                }

                Button {
                    importingFile = true
                } label: {
                    Label(L("导入 JSON 文件"), systemImage: "folder.badge.plus")
                }
            }

            if !notice.isEmpty {
                Section {
                    HStack(spacing: 8) {
                        Image(systemName: isError ? "exclamationmark.triangle.fill" : "checkmark.circle.fill")
                            .foregroundColor(isError ? OmniPalette.error : OmniPalette.success)
                        Text(notice)
                            .font(.subheadline)
                            .foregroundColor(isError ? OmniPalette.error : OmniPalette.onSurface)
                    }
                }
            }

            // 激活策略
            if !store.rules.isEmpty {
                Section(header: Text(L("生效规则"))) {
                    activeChoiceRow(
                        id: DownloadRuleEngine.activeAuto,
                        title: L("自动按优先级匹配"),
                        subtitle: L("从所有已启用规则中选取优先级最高且匹配的项")
                    )
                    ForEach(store.rules) { rule in
                        activeChoiceRow(
                            id: rule.id,
                            title: rule.name,
                            subtitle: rule.enabled ? OmniLocalization.fmt("优先级 %d", rule.priority) : L("已停用")
                        )
                    }
                }
            }

            // 规则列表
            Section(header: Text(L("已导入规则") + (store.rules.isEmpty ? "" : " (\(store.rules.count))"))) {
                if store.rules.isEmpty {
                    VStack(spacing: 10) {
                        Image(systemName: "slider.horizontal.3")
                            .font(.system(size: 32, weight: .light))
                            .foregroundColor(OmniPalette.secondary)
                        Text(L("暂无下载规则"))
                            .font(.subheadline.weight(.medium))
                        Text(L("点击上方导入或粘贴 JSON 规则后在此管理启停与优先级"))
                            .font(.caption)
                            .foregroundColor(OmniPalette.secondary)
                            .multilineTextAlignment(.center)
                    }
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 24)
                } else {
                    ForEach(store.rules) { rule in
                        ruleRow(rule)
                            .swipeActions(edge: .trailing, allowsFullSwipe: false) {
                                Button(role: .destructive) {
                                    pendingDeleteRule = rule
                                } label: {
                                    Label(L("删除"), systemImage: "trash")
                                }
                            }
                    }
                }
            }
        }
        .listStyle(.insetGrouped)
        .omniHideScrollBackground()
        .background(OmniPalette.background.ignoresSafeArea())
        .navigationTitle(L("下载规则"))
        .navigationBarTitleDisplayMode(.inline)
        .omniHideTabBarOnPush()
        .fileImporter(
            isPresented: $importingFile,
            allowedContentTypes: [.json, .plainText, .data],
            allowsMultipleSelection: false
        ) { result in
            do {
                guard let url = try result.get().first else { return }
                let count = try store.importJSONFile(url)
                OmniHaptics.success()
                isError = false
                notice = OmniLocalization.fmt("已导入 %d 条规则", count)
            } catch {
                OmniHaptics.warning()
                isError = true
                notice = error.localizedDescription
            }
        }
        .sheet(isPresented: $showingPasteSheet) {
            pasteJSONSheet
        }
        .confirmationDialog(
            L("删除此规则？"),
            isPresented: Binding(get: { pendingDeleteRule != nil }, set: { if !$0 { pendingDeleteRule = nil } }),
            titleVisibility: .visible
        ) {
            if let rule = pendingDeleteRule {
                Button(L("删除"), role: .destructive) {
                    OmniHaptics.lightTap()
                    store.deleteRule(rule.id)
                    pendingDeleteRule = nil
                }
            }
            Button(L("取消"), role: .cancel) { pendingDeleteRule = nil }
        }
    }

    private func activeChoiceRow(id: String, title: String, subtitle: String) -> some View {
        let selected = store.activeRuleId == id
        return Button {
            OmniHaptics.selection()
            store.activeRuleId = id
        } label: {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text(title)
                        .font(.subheadline.weight(selected ? .semibold : .regular))
                        .foregroundColor(OmniPalette.onSurface)
                    Text(subtitle)
                        .font(.caption)
                        .foregroundColor(OmniPalette.secondary)
                }
                Spacer()
                Image(systemName: selected ? "checkmark.circle.fill" : "circle")
                    .font(.body)
                    .foregroundColor(selected ? OmniPalette.primary : OmniPalette.outline)
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }

    private func ruleRow(_ rule: DownloadRule) -> some View {
        let tags = DownloadRuleEngine.summaryTags(rule)
        return VStack(alignment: .leading, spacing: 8) {
            HStack(alignment: .center, spacing: 10) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(rule.name)
                        .font(.subheadline.weight(.semibold))
                        .foregroundColor(rule.enabled ? OmniPalette.onSurface : OmniPalette.secondary)
                    if !rule.description.isEmpty {
                        Text(rule.description)
                            .font(.caption)
                            .foregroundColor(OmniPalette.secondary)
                            .lineLimit(2)
                    }
                }
                Spacer()
                Toggle("", isOn: Binding(
                    get: { rule.enabled },
                    set: { value in
                        OmniHaptics.lightTap()
                        store.toggleRuleEnabled(rule.id, enabled: value)
                    }
                ))
                .labelsHidden()
            }

            if !tags.isEmpty {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 6) {
                        Text("P\(rule.priority)")
                            .font(.caption2.monospaced().bold())
                            .foregroundColor(OmniPalette.onPrimaryContainer)
                            .padding(.horizontal, 6)
                            .padding(.vertical, 3)
                            .background(OmniPalette.primaryContainer, in: Capsule())

                        ForEach(tags, id: \.self) { tag in
                            Text(tag)
                                .font(.caption2.weight(.medium))
                                .foregroundColor(OmniPalette.secondary)
                                .padding(.horizontal, 7)
                                .padding(.vertical, 3)
                                .background(OmniPalette.surfaceVariant, in: Capsule())
                        }
                    }
                }
            }
        }
        .padding(.vertical, 4)
    }

    private var pasteJSONSheet: some View {
        OmniNavigationContainer {
            VStack(spacing: 12) {
                HStack {
                    Button {
                        if let text = UIPasteboard.general.string {
                            pasteDraft = text
                            OmniHaptics.lightTap()
                        }
                    } label: {
                        Label(L("粘贴剪贴板"), systemImage: "doc.on.clipboard")
                            .font(.subheadline.weight(.medium))
                    }
                    Spacer()
                    if !pasteDraft.isEmpty {
                        Button(L("清空"), role: .destructive) { pasteDraft = "" }
                            .font(.subheadline)
                    }
                }
                .padding(.horizontal, 16)
                .padding(.top, 8)

                TextEditor(text: $pasteDraft)
                    .font(.caption.monospaced())
                    .padding(10)
                    .background(OmniPalette.surfaceVariant.opacity(0.45), in: RoundedRectangle(cornerRadius: 14, style: .continuous))
                    .padding(.horizontal, 16)

                Text(L("提示：大小上限 512 KB，单次最多导入 50 条规则。"))
                    .font(.caption)
                    .foregroundColor(OmniPalette.secondary)
                    .padding(.bottom, 12)
            }
            .background(OmniPalette.background.ignoresSafeArea())
            .navigationTitle(L("粘贴规则 JSON"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(L("取消")) { showingPasteSheet = false }
                }
                ToolbarItem(placement: .confirmationAction) {
                    Button(L("导入")) {
                        do {
                            let count = try store.importJSONText(pasteDraft)
                            OmniHaptics.success()
                            isError = false
                            notice = OmniLocalization.fmt("已导入 %d 条规则", count)
                            showingPasteSheet = false
                        } catch {
                            OmniHaptics.warning()
                            isError = true
                            notice = error.localizedDescription
                            showingPasteSheet = false
                        }
                    }
                    .disabled(pasteDraft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                }
            }
        }
        .omniLargeSheet()
    }
}
