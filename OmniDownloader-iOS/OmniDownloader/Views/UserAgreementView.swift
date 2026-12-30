import SwiftUI

@MainActor
struct UserAgreementView: View {
    let document: UserAgreementDocument
    let requireConsent: Bool
    let isUpdate: Bool
    var onAccept: (() -> Void)? = nil

    @Environment(\.dismiss) private var dismiss
    @State private var agreed = false
    @State private var showFullDocument = false
    @State private var showDeclineNotice = false

    private var blocks: [UserAgreementBlock] {
        UserAgreementService.parseMarkdownBlocks(document.markdown)
    }

    var body: some View {
        Group {
            if requireConsent {
                ZStack {
                    Color.black.opacity(0.45).ignoresSafeArea()
                    if showFullDocument {
                        fullDocumentCard(showBack: true)
                    } else {
                        consentCard
                    }
                }
            } else {
                NavigationView {
                    ScrollView {
                        documentBlocksView
                            .padding(16)
                    }
                    .background(OmniPalette.background.ignoresSafeArea())
                    .navigationTitle(document.title)
                    .navigationBarTitleDisplayMode(.inline)
                    .toolbar {
                        ToolbarItem(placement: .confirmationAction) {
                            Button("关闭") { dismiss() }
                        }
                    }
                }
                .navigationViewStyle(.stack)
            }
        }
        .interactiveDismissDisabled(requireConsent)
    }

    private var consentCard: some View {
        VStack(alignment: .leading, spacing: 16) {
            VStack(alignment: .leading, spacing: 6) {
                Text(isUpdate ? "用户协议已更新" : "用户协议")
                    .font(.title3.weight(.semibold))
                    .foregroundColor(OmniPalette.onSurface)
                Text(isUpdate ? "协议条款已更新，请重新确认后继续使用。" : "使用前请阅读并同意以下协议。")
                    .font(.subheadline)
                    .foregroundColor(OmniPalette.onSurface.opacity(0.85))
            }

            HStack {
                Button {
                    showFullDocument = true
                } label: {
                    Text("用户协议与免责声明")
                        .font(.subheadline.weight(.medium))
                        .underline()
                        .foregroundColor(OmniPalette.primary)
                }
                .buttonStyle(.plain)

                Spacer()

                Button {
                    agreed.toggle()
                    if agreed { showDeclineNotice = false }
                } label: {
                    Image(systemName: agreed ? "checkmark.circle.fill" : "circle")
                        .font(.system(size: 22))
                        .foregroundColor(agreed ? OmniPalette.primary : OmniPalette.onSurface.opacity(0.75))
                        .frame(width: 32, height: 32)
                }
                .buttonStyle(.plain)
                .accessibilityLabel("同意用户协议与免责声明")
            }

            if showDeclineNotice {
                Text("需同意用户协议后方可继续使用本软件；如需拒绝，请关闭并卸载应用。")
                    .font(.footnote)
                    .foregroundColor(OmniPalette.error)
            }

            HStack(spacing: 12) {
                Spacer()
                Button {
                    guard agreed else { return }
                    onAccept?()
                    dismiss()
                } label: {
                    Text("开始使用")
                        .font(.subheadline.weight(.semibold))
                        .foregroundColor(agreed ? OmniPalette.onPrimary : OmniPalette.onSurface.opacity(0.4))
                        .padding(.horizontal, 18)
                        .padding(.vertical, 8)
                        .background(agreed ? OmniPalette.primary : OmniPalette.surfaceVariant, in: Capsule())
                }
                .buttonStyle(.plain)
                .disabled(!agreed)

                Button {
                    showDeclineNotice = true
                } label: {
                    Text("退出")
                        .font(.subheadline)
                        .padding(.horizontal, 14)
                        .padding(.vertical, 8)
                }
                .buttonStyle(.bordered)
            }
        }
        .padding(20)
        .frame(maxWidth: 360)
        .background(OmniPalette.surface, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
        .padding(.horizontal, 24)
    }

    private func fullDocumentCard(showBack: Bool) -> some View {
        VStack(spacing: 12) {
            HStack {
                Text(document.title)
                    .font(.headline)
                    .foregroundColor(OmniPalette.onSurface)
                Spacer()
            }

            ScrollView {
                documentBlocksView
                    .padding(14)
                    .background(OmniPalette.surfaceVariant.opacity(0.55), in: RoundedRectangle(cornerRadius: 10))
            }
            .frame(maxHeight: 420)

            HStack {
                Spacer()
                Button {
                    if showBack {
                        showFullDocument = false
                    } else {
                        dismiss()
                    }
                } label: {
                    Text(showBack ? "返回" : "关闭")
                        .font(.subheadline.weight(.medium))
                        .padding(.horizontal, 16)
                        .padding(.vertical, 8)
                }
                .buttonStyle(.bordered)
            }
        }
        .padding(20)
        .frame(maxWidth: 420)
        .background(OmniPalette.surface, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
        .padding(.horizontal, 20)
    }

    private var documentBlocksView: some View {
        VStack(alignment: .leading, spacing: 10) {
            ForEach(blocks) { block in
                blockView(block)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    @ViewBuilder
    private func blockView(_ block: UserAgreementBlock) -> some View {
        switch block.kind {
        case .title:
            combinedText(block.runs, color: OmniPalette.onSurface)
                .font(.title3.weight(.semibold))
        case .heading:
            combinedText(block.runs, color: OmniPalette.onSurface)
                .font(.subheadline.weight(.semibold))
                .padding(.top, 6)
        case .bullet:
            HStack(alignment: .top, spacing: 6) {
                Text("•")
                    .font(.footnote)
                    .foregroundColor(OmniPalette.onSurface)
                combinedText(block.runs, color: OmniPalette.onSurface)
                    .font(.footnote)
            }
            .padding(.leading, 8)
        case .paragraph:
            combinedText(block.runs, color: OmniPalette.onSurface)
                .font(.footnote)
        }
    }

    private func combinedText(_ runs: [UserAgreementInlineRun], color: Color) -> Text {
        runs.reduce(Text("")) { acc, run in
            let piece = run.isBold
                ? Text(run.text).fontWeight(.semibold).foregroundColor(color)
                : Text(run.text).foregroundColor(color)
            return acc + piece
        }
    }
}
