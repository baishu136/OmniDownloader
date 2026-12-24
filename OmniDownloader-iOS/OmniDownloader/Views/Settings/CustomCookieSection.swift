import SwiftUI
import UniformTypeIdentifiers

/// 自定义 Cookie 多档案管理区块（明文永不回显，密钥仅存 Keychain）。
@MainActor
struct CustomCookieSection: View {
    @ObservedObject private var store = CustomCookieStore.shared
    @AppStorage("omni.language") private var language = "system"
    @State private var showingAdd = false
    @State private var verifyingIds = Set<String>()
    @State private var pendingDelete: CustomCookieProfile?

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        Section(
            header: HStack {
                Text(L("自定义 Cookie 档案"))
                    .textCase(nil)
                Spacer()
                Button {
                    showingAdd = true
                } label: {
                    Label(L("添加"), systemImage: "plus")
                        .font(.caption.weight(.semibold))
                }
                .textCase(nil)
            },
            footer: Text(L("内置平台登录优先于自定义档案。Cookie 加密存储于本机钥匙串，界面永不回显明文。"))
        ) {
            if store.profiles.isEmpty {
                HStack(spacing: 10) {
                    Image(systemName: "key.horizontal")
                        .foregroundColor(OmniPalette.secondary)
                    Text(L("暂无自定义 Cookie 档案"))
                        .font(.subheadline)
                        .foregroundColor(OmniPalette.secondary)
                }
            } else {
                ForEach(store.profiles) { profile in
                    profileRow(profile)
                        .swipeActions(edge: .trailing, allowsFullSwipe: false) {
                            Button(role: .destructive) {
                                pendingDelete = profile
                            } label: {
                                Label(L("删除"), systemImage: "trash")
                            }
                        }
                }
            }
        }
        .sheet(isPresented: $showingAdd) {
            AddCustomCookieSheet()
        }
        .confirmationDialog(
            L("删除此 Cookie 档案？"),
            isPresented: Binding(get: { pendingDelete != nil }, set: { if !$0 { pendingDelete = nil } }),
            titleVisibility: .visible
        ) {
            if let profile = pendingDelete {
                Button(L("删除"), role: .destructive) {
                    OmniHaptics.lightTap()
                    store.delete(profile.id)
                    pendingDelete = nil
                }
            }
            Button(L("取消"), role: .cancel) { pendingDelete = nil }
        }
    }

    private func profileRow(_ profile: CustomCookieProfile) -> some View {
        let isVerifying = verifyingIds.contains(profile.id)
        return VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(profile.name)
                        .font(.subheadline.weight(.semibold))
                        .foregroundColor(profile.enabled ? OmniPalette.onSurface : OmniPalette.secondary)
                    Text(profile.domains.prefix(2).joined(separator: ", "))
                        .font(.caption.monospaced())
                        .foregroundColor(OmniPalette.secondary)
                        .lineLimit(1)
                }
                Spacer()
                Toggle("", isOn: Binding(
                    get: { profile.enabled },
                    set: { value in
                        OmniHaptics.lightTap()
                        store.setEnabled(profile.id, enabled: value)
                    }
                ))
                .labelsHidden()
            }

            HStack(spacing: 6) {
                statusBadge(validityLabel(profile.validityStatus), tint: validityColor(profile.validityStatus))
                if profile.onlineStatus != "UNCHECKED" {
                    statusBadge(onlineLabel(profile), tint: onlineColor(profile.onlineStatus))
                }
                Text("\(profile.validCookieCount) " + L("项"))
                    .font(.caption2)
                    .foregroundColor(OmniPalette.secondary)
                Spacer()
                Button {
                    Task {
                        verifyingIds.insert(profile.id)
                        await store.verifyOnline(profile.id)
                        verifyingIds.remove(profile.id)
                    }
                } label: {
                    if isVerifying {
                        ProgressView()
                            .scaleEffect(0.75)
                    } else {
                        Label(L("在线校验"), systemImage: "checkmark.shield")
                            .font(.caption.weight(.medium))
                    }
                }
                .buttonStyle(.borderless)
                .disabled(isVerifying)
            }

            if !profile.detectedPlatforms.isEmpty {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 5) {
                        ForEach(profile.detectedPlatforms.prefix(4), id: \.self) { site in
                            HStack(spacing: 4) {
                                Circle()
                                    .fill(OmniPlatform.dotColor(site))
                                    .frame(width: 6, height: 6)
                                Text(L(site))
                                    .font(.caption2)
                            }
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

    private func statusBadge(_ text: String, tint: Color) -> some View {
        Text(text)
            .font(.caption2.weight(.semibold))
            .foregroundColor(tint)
            .padding(.horizontal, 6)
            .padding(.vertical, 2)
            .background(tint.opacity(0.14), in: Capsule())
    }

    private func validityLabel(_ status: String) -> String {
        switch status {
        case "EXPIRING_SOON": return L("即将过期")
        case "VALID": return L("有效")
        default: return L("待检查")
        }
    }

    private func validityColor(_ status: String) -> Color {
        status == "EXPIRING_SOON" ? OmniPalette.warning : OmniPalette.success
    }

    private func onlineLabel(_ profile: CustomCookieProfile) -> String {
        switch profile.onlineStatus {
        case "OK": return profile.onlineDetail.isEmpty ? L("在线有效") : profile.onlineDetail
        case "INVALID": return L("已失效")
        default: return L("校验异常")
        }
    }

    private func onlineColor(_ status: String) -> Color {
        switch status {
        case "OK": return OmniPalette.success
        case "INVALID": return OmniPalette.error
        default: return OmniPalette.warning
        }
    }
}

/// 添加自定义 Cookie 档案弹窗。
@MainActor
private struct AddCustomCookieSheet: View {
    @ObservedObject private var store = CustomCookieStore.shared
    @Environment(\.dismiss) private var dismiss
    @AppStorage("omni.language") private var language = "system"
    @State private var name = ""
    @State private var targetURL = ""
    @State private var rawContent = ""
    @State private var errorMessage = ""
    @State private var importingFile = false

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        OmniNavigationContainer {
            Form {
                Section(header: Text(L("档案信息"))) {
                    TextField(L("备注名称（可选，留空自动识别）"), text: $name)
                    TextField("https://example.com", text: $targetURL)
                        .textInputAutocapitalization(.never)
                        .disableAutocorrection(true)
                        .keyboardType(.URL)
                }

                Section(
                    header: HStack {
                        Text(L("Cookie 内容"))
                        Spacer()
                        Button(L("导入文件")) { importingFile = true }
                            .font(.caption.weight(.semibold))
                            .textCase(nil)
                    },
                    footer: Text(L("自动识别 Netscape 七列格式或 Header 字符串。保存后界面不会再次展示明文。"))
                ) {
                    TextEditor(text: $rawContent)
                        .font(.caption.monospaced())
                        .frame(minHeight: 140)
                        .textInputAutocapitalization(.never)
                        .disableAutocorrection(true)

                    Button {
                        if let text = UIPasteboard.general.string {
                            rawContent = text
                            OmniHaptics.lightTap()
                        }
                    } label: {
                        Label(L("从剪贴板粘贴"), systemImage: "doc.on.clipboard")
                    }
                }

                if !errorMessage.isEmpty {
                    Section {
                        Text(errorMessage)
                            .font(.caption)
                            .foregroundColor(OmniPalette.error)
                    }
                }
            }
            .navigationTitle(L("添加 Cookie 档案"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(L("取消")) { dismiss() }
                }
                ToolbarItem(placement: .confirmationAction) {
                    Button(L("保存")) {
                        do {
                            try store.saveProfile(name: name, url: targetURL, rawText: rawContent)
                            OmniHaptics.success()
                            dismiss()
                        } catch {
                            OmniHaptics.warning()
                            errorMessage = error.localizedDescription
                        }
                    }
                    .disabled(rawContent.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                }
            }
            .fileImporter(
                isPresented: $importingFile,
                allowedContentTypes: [.plainText, .text, .data],
                allowsMultipleSelection: false
            ) { result in
                do {
                    guard let url = try result.get().first else { return }
                    let access = url.startAccessingSecurityScopedResource()
                    defer { if access { url.stopAccessingSecurityScopedResource() } }
                    let data = try Data(contentsOf: url)
                    guard let text = String(data: data, encoding: .utf8) else {
                        throw OmniPlatform.error("COOKIE_INVALID", "请使用 UTF-8 文本文件")
                    }
                    rawContent = text
                    OmniHaptics.lightTap()
                } catch {
                    errorMessage = error.localizedDescription
                }
            }
        }
        .omniLargeSheet()
    }
}
