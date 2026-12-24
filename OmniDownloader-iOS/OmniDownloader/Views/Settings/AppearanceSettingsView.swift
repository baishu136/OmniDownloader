import SwiftUI

/// 外观、强调色、AMOLED 纯黑与语言设置页（对齐 Android 1.0）。
@MainActor
struct AppearanceSettingsView: View {
    @ObservedObject private var settings = AppSettings.shared
    @AppStorage("omni.language") private var language = "system"
    @State private var hexInput = ""
    @State private var hexNotice = ""
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        List {
            // 实时预览卡片
            Section {
                previewCard
                    .listRowInsets(EdgeInsets(top: 12, leading: 12, bottom: 12, trailing: 12))
                    .listRowBackground(Color.clear)
            }

            // 主题模式与 AMOLED
            Section(header: Text(L("主题模式"))) {
                Picker(L("主题模式"), selection: $settings.appearance) {
                    Text(L("跟随系统")).tag("system")
                    Text(L("浅色")).tag("light")
                    Text(L("深色")).tag("dark")
                }
                .pickerStyle(.segmented)
                .listRowInsets(EdgeInsets(top: 10, leading: 16, bottom: 10, trailing: 16))
                .onChange(of: settings.appearance) { _ in OmniHaptics.selection() }

                Toggle(isOn: $settings.amoledEnabled) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(L("深色模式纯黑背景"))
                        Text(L("启用后深色背景切换为 AMOLED 纯黑"))
                            .font(.caption)
                            .foregroundColor(OmniPalette.secondary)
                    }
                }
                .onChange(of: settings.amoledEnabled) { _ in OmniHaptics.lightTap() }
            }

            // 主题强调色
            Section(
                header: Text(L("主题强调色")),
                footer: !hexNotice.isEmpty ? Text(hexNotice) : Text(L("支持输入 #RRGGBB 或 #AARRGGBB 自定义主色调，自动适配深浅对比度。"))
            ) {
                LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 12), count: 5), spacing: 14) {
                    ForEach(AccentPalette.presets) { preset in
                        let selected = settings.accentColor == preset.key
                        let swatchColor = preset.isSystem ? Color(red: 0x3B / 255.0, green: 0x5B / 255.0, blue: 0xDB / 255.0) : AccentPalette.color(fromHex: preset.previewHex)
                        Button {
                            OmniHaptics.selection()
                            withAnimation(OmniMotion.resolve(OmniMotion.quick, reduceMotion: reduceMotion)) {
                                settings.accentColor = preset.key
                                hexInput = preset.isSystem ? "" : preset.key
                                hexNotice = ""
                            }
                        } label: {
                            ZStack {
                                Circle()
                                    .fill(swatchColor)
                                    .frame(width: 36, height: 36)
                                    .overlay {
                                        if preset.isSystem {
                                            Image(systemName: "sparkles")
                                                .font(.system(size: 13, weight: .semibold))
                                                .foregroundColor(.white)
                                        } else if selected {
                                            Image(systemName: "checkmark")
                                                .font(.system(size: 13, weight: .bold))
                                                .foregroundColor(AccentPalette.luminance(r: AccentPalette.rgb(fromHex: preset.previewHex)?.r ?? 0, g: AccentPalette.rgb(fromHex: preset.previewHex)?.g ?? 0, b: AccentPalette.rgb(fromHex: preset.previewHex)?.b ?? 0) > 0.55 ? .black : .white)
                                        }
                                    }
                                if selected {
                                    Circle()
                                        .stroke(swatchColor.opacity(0.45), lineWidth: 2.5)
                                        .frame(width: 44, height: 44)
                                }
                            }
                            .frame(maxWidth: .infinity, minHeight: 46)
                        }
                        .buttonStyle(.plain)
                        .accessibilityLabel(preset.isSystem ? L("默认强调色") : preset.key)
                        .accessibilityAddTraits(selected ? .isSelected : [])
                    }
                }
                .padding(.vertical, 6)

                HStack(spacing: 10) {
                    RoundedRectangle(cornerRadius: 8, style: .continuous)
                        .fill(AccentPalette.isValidHexInput(hexInput) ? AccentPalette.color(fromHex: hexInput) : OmniPalette.primary)
                        .frame(width: 26, height: 26)
                        .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).stroke(OmniPalette.outline.opacity(0.5), lineWidth: 0.5))

                    TextField("#3B5BDB", text: $hexInput)
                        .textInputAutocapitalization(.characters)
                        .disableAutocorrection(true)
                        .font(.subheadline.monospaced())
                        .submitLabel(.done)
                        .onSubmit(applyCustomHex)

                    Button(L("应用")) {
                        applyCustomHex()
                    }
                    .font(.subheadline.weight(.semibold))
                    .foregroundColor(OmniPalette.primary)
                    .disabled(hexInput.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                }
            }

            // 界面语言
            Section(header: Text(L("界面语言"))) {
                Picker(L("界面语言"), selection: $language) {
                    Text(L("跟随系统")).tag("system")
                    Text("简体中文").tag("zh-CN")
                    Text("繁體中文").tag("zh-TW")
                    Text("English").tag("en")
                    Text("日本語").tag("ja")
                }
                .pickerStyle(.inline)
                .labelsHidden()
            }
        }
        .listStyle(.insetGrouped)
        .omniHideScrollBackground()
        .background(OmniPalette.background.ignoresSafeArea())
        .navigationTitle(L("外观与语言"))
        .navigationBarTitleDisplayMode(.inline)
        .omniHideTabBarOnPush()
        .onAppear {
            if settings.accentColor != "system" {
                hexInput = settings.accentColor
            }
        }
    }

    private var previewCard: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Label(L("外观预览"), systemImage: "paintpalette.fill")
                    .font(.subheadline.weight(.semibold))
                    .foregroundColor(OmniPalette.primary)
                Spacer()
                Text(settings.accentColor == "system" ? L("默认") : settings.accentColor)
                    .font(.caption.monospaced().weight(.medium))
                    .foregroundColor(OmniPalette.onPrimaryContainer)
                    .padding(.horizontal, 8)
                    .padding(.vertical, 3)
                    .background(OmniPalette.primaryContainer, in: Capsule())
            }
            ProgressView(value: 0.68)
                .tint(OmniPalette.primary)
            HStack(spacing: 10) {
                Text(L("开始下载"))
                    .font(.caption.weight(.semibold))
                    .foregroundColor(OmniPalette.onPrimary)
                    .padding(.horizontal, 12)
                    .padding(.vertical, 6)
                    .background(OmniPalette.primary, in: Capsule())
                Text(L("已选 1080p"))
                    .font(.caption.weight(.medium))
                    .foregroundColor(OmniPalette.onPrimaryContainer)
                    .padding(.horizontal, 10)
                    .padding(.vertical, 6)
                    .background(OmniPalette.primaryContainer, in: Capsule())
                Spacer()
            }
        }
        .padding(16)
        .omniCard(radius: 18)
    }

    private func applyCustomHex() {
        let trimmed = hexInput.trimmingCharacters(in: .whitespacesAndNewlines)
        guard AccentPalette.isValidHexInput(trimmed) else {
            OmniHaptics.warning()
            hexNotice = L("请输入有效的十六进制颜色，例如 #3B5BDB")
            return
        }
        let normalized = AccentPalette.normalize(trimmed)
        OmniHaptics.success()
        withAnimation(OmniMotion.resolve(OmniMotion.quick, reduceMotion: reduceMotion)) {
            settings.accentColor = normalized
            hexInput = normalized
            hexNotice = L("强调色已应用")
        }
    }
}
