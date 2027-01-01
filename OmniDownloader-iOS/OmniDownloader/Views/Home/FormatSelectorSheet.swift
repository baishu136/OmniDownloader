import SwiftUI

/// 原生多档位参数选择面板（对齐 Android 1.0 / Windows 1.0 卡片网格、金色规格徽标与封装容器切换）。
@MainActor
struct FormatSelectorSheet: View {
    let metadata: VideoMetadata
    var initialRulePlan: RuleExecutionPlan? = nil
    var onMoreQuality: (() -> Void)? = nil

    @EnvironmentObject private var manager: DownloadManager
    @ObservedObject private var settings = AppSettings.shared
    @Environment(\.presentationMode) private var presentation
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @AppStorage("omni.language") private var language = "system"

    @State private var type: DownloadType = .videoWithAudio
    @State private var audio: AudioFormat = .mp3
    @State private var container: VideoContainer = .mp4
    @State private var selectedFormat = ""
    @State private var selectedEpisodes = Set<String>()
    @State private var saveCover = false
    @State private var collection = false
    @State private var didSeed = false

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }
    private var episodes: [VideoMetadata] { metadata.multiMediaList.isEmpty ? [metadata] : metadata.multiMediaList }
    private var isAudioOnlyMedia: Bool { !metadata.isGif && metadata.availableVideoFormats.isEmpty && !metadata.availableAudioFormats.isEmpty }
    private func identity(_ item: VideoMetadata) -> String { item.mediaId ?? item.url }

    private var selectedOption: FormatOption? {
        metadata.availableVideoFormats.first { $0.formatId == selectedFormat }
    }

    private var downloadButtonLabel: String {
        if type == .gif { return L("开始下载") + " (GIF)" }
        if type == .audioOnly { return L("开始下载") + " (\(audio.rawValue.uppercased()))" }
        if let opt = selectedOption {
            return L("开始下载") + " · \(FormatSpecBadges.neutralTierText(for: opt))"
        }
        return L("开始下载")
    }

    var body: some View {
        VStack(spacing: 0) {
            // 顶部紧凑媒体摘要 + 固定控制栏
            VStack(alignment: .leading, spacing: 12) {
                HStack(alignment: .top, spacing: 12) {
                    OmniRemoteImage(url: metadata.thumbnailUrl, site: metadata.siteName)
                        .frame(width: 96, height: 62)
                        .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
                    VStack(alignment: .leading, spacing: 4) {
                        Text(metadata.title)
                            .font(.subheadline.weight(.semibold))
                            .lineLimit(2)
                        HStack(spacing: 6) {
                            Text(L(metadata.siteName))
                                .font(.caption2.bold())
                                .padding(.horizontal, 6)
                                .padding(.vertical, 2)
                                .foregroundColor(OmniPalette.onPrimaryContainer)
                                .background(OmniPalette.primaryContainer, in: RoundedRectangle(cornerRadius: 5))
                            if !metadata.durationText.isEmpty {
                                Text(metadata.durationText)
                                    .font(.caption2.monospaced())
                                    .foregroundColor(OmniPalette.secondary)
                            }
                            if metadata.isGif {
                                Text("GIF")
                                    .font(.caption2.bold())
                                    .padding(.horizontal, 6)
                                    .padding(.vertical, 2)
                                    .background(Color.purple.opacity(0.22), in: RoundedRectangle(cornerRadius: 5))
                            }
                        }
                        if !metadata.author.isEmpty {
                            Text(metadata.author)
                                .font(.caption)
                                .foregroundColor(OmniPalette.secondary)
                                .lineLimit(1)
                        }
                    }
                    Spacer(minLength: 0)
                }

                // 规则命中提示
                if let plan = initialRulePlan {
                    HStack(spacing: 6) {
                        Image(systemName: "slider.horizontal.3")
                            .font(.caption2.weight(.semibold))
                            .foregroundColor(OmniPalette.primary)
                        Text(OmniLocalization.fmt("已预选规则：%s", plan.rule.name))
                            .font(.caption2.weight(.medium))
                            .foregroundColor(OmniPalette.onPrimaryContainer)
                        Spacer()
                    }
                    .padding(.horizontal, 10)
                    .padding(.vertical, 6)
                    .background(OmniPalette.primaryContainer.opacity(0.65), in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                }

                // 下载模式下拉 + 保存封面开关
                HStack(spacing: 10) {
                    Menu {
                        if !isAudioOnlyMedia {
                            modeMenuItem(.videoWithAudio, L("视频"), "film")
                            modeMenuItem(.videoOnly, L("纯画面"), "speaker.slash")
                        }
                        if !metadata.isGif {
                            modeMenuItem(.audioOnly, L("音频"), "music.note")
                        }
                        if !isAudioOnlyMedia {
                            modeMenuItem(.gif, "GIF", "photo.stack")
                        }
                    } label: {
                        HStack(spacing: 6) {
                            Image(systemName: modeIcon(type))
                                .font(.caption.weight(.semibold))
                            Text(L(modeTitle(type)))
                                .font(.subheadline.weight(.semibold))
                            Image(systemName: "chevron.down")
                                .font(.caption2.weight(.bold))
                        }
                        .foregroundColor(OmniPalette.onSurface)
                        .padding(.horizontal, 12)
                        .padding(.vertical, 8)
                        .background(OmniPalette.surfaceVariant, in: Capsule())
                    }

                    Spacer()

                    Toggle(L("保存封面"), isOn: $saveCover)
                        .font(.caption.weight(.medium))
                        .fixedSize()
                }

                // 视频封装容器选择器
                if type == .videoWithAudio || type == .videoOnly {
                    Picker(L("视频封装格式"), selection: $container) {
                        ForEach(VideoContainer.allCases) { item in
                            Text(item.label).tag(item)
                        }
                    }
                    .pickerStyle(.segmented)
                    .onChange(of: container) { _ in OmniHaptics.selection() }
                }
            }
            .padding(.horizontal, 18)
            .padding(.top, 18)
            .padding(.bottom, 12)
            .background(OmniPalette.surface)

            Divider()

            // 可滚动参数卡区域
            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    if episodes.count > 1 {
                        VStack(alignment: .leading, spacing: 8) {
                            Toggle(L("批量下载合集") + " (\(episodes.count))", isOn: $collection)
                                .font(.subheadline.weight(.semibold))
                            if collection {
                                HStack {
                                    Button(L("全选")) { selectedEpisodes = Set(episodes.map(identity)) }
                                    Spacer()
                                    Button(L("反选")) { selectedEpisodes = Set(episodes.map(identity)).subtracting(selectedEpisodes) }
                                }
                                .font(.caption.weight(.medium))
                                LazyVStack(spacing: 4) {
                                    ForEach(Array(episodes.enumerated()), id: \.offset) { index, item in
                                        Button {
                                            OmniHaptics.selection()
                                            let id = identity(item)
                                            if !selectedEpisodes.insert(id).inserted {
                                                selectedEpisodes.remove(id)
                                            }
                                        } label: {
                                            HStack(spacing: 8) {
                                                Image(systemName: selectedEpisodes.contains(identity(item)) ? "checkmark.circle.fill" : "circle")
                                                    .foregroundColor(selectedEpisodes.contains(identity(item)) ? OmniPalette.primary : OmniPalette.outline)
                                                Text("\(index + 1). \(item.title)")
                                                    .font(.caption)
                                                    .foregroundColor(OmniPalette.onSurface)
                                                    .lineLimit(2)
                                                Spacer()
                                            }
                                            .padding(.vertical, 8)
                                            .contentShape(Rectangle())
                                        }
                                        .buttonStyle(.plain)
                                    }
                                }
                            }
                        }
                        .padding(12)
                        .omniCard(radius: 14)
                    }

                    if type == .audioOnly {
                        Text(L("音频格式"))
                            .font(.caption.weight(.semibold))
                            .foregroundColor(OmniPalette.secondary)
                        LazyVGrid(columns: [GridItem(.flexible(), spacing: 10), GridItem(.flexible(), spacing: 10)], spacing: 10) {
                            ForEach(AudioFormat.allCases, id: \.rawValue) { format in
                                audioCard(format)
                            }
                        }
                    } else if type != .gif {
                        Text(L("选择视频分辨率（自动合成最佳声音）"))
                            .font(.caption.weight(.semibold))
                            .foregroundColor(OmniPalette.secondary)

                        autoQualityCard

                        LazyVGrid(columns: [GridItem(.flexible(), spacing: 10), GridItem(.flexible(), spacing: 10)], spacing: 10) {
                            ForEach(metadata.availableVideoFormats) { format in
                                formatCard(format)
                            }
                        }
                    } else {
                        HStack(spacing: 8) {
                            Image(systemName: "info.circle")
                                .foregroundColor(OmniPalette.primary)
                            Text(OmniLocalization.fmt("将按当前 GIF 参数转换：%d FPS · ≤%d px", settings.gifFps, settings.gifMaxWidth))
                                .font(.caption)
                                .foregroundColor(OmniPalette.secondary)
                        }
                        .padding(12)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .omniCard(radius: 12)
                    }

                    if let evidence = metadata.qualityEvidence, !evidence.isEmpty {
                        Text(evidence)
                            .font(.caption2)
                            .foregroundColor(OmniPalette.secondary)
                    }
                    if let warning = metadata.qualityWarning, !warning.isEmpty {
                        Text(warning)
                            .font(.caption2)
                            .foregroundColor(OmniPalette.error)
                    }
                    if metadata.siteName == "抖音", let more = onMoreQuality {
                        Button(action: more) {
                            Label(L("更多画质 / 浏览器验证"), systemImage: "safari")
                                .font(.subheadline.weight(.medium))
                        }
                        .buttonStyle(.bordered)
                    }
                }
                .padding(.horizontal, 18)
                .padding(.vertical, 14)
            }
            .background(OmniPalette.background)
        }
        .safeAreaInset(edge: .bottom, spacing: 0) {
            VStack(spacing: 0) {
                Divider()
                OmniAction(
                    title: downloadButtonLabel,
                    icon: "arrow.down.to.line",
                    prominent: true,
                    disabled: collection && selectedEpisodes.isEmpty,
                    action: submit
                )
                .padding(.horizontal, 18)
                .padding(.vertical, 12)
            }
            .background(OmniPalette.surface)
        }
        .background(OmniPalette.surface)
        .foregroundColor(OmniPalette.onSurface)
        .tint(OmniPalette.primary)
        .omniMediumLargeSheet()
        .onAppear {
            guard !didSeed else { return }
            didSeed = true
            selectedEpisodes = Set(episodes.map(identity))
            if let plan = initialRulePlan {
                type = metadata.isGif ? .gif : (isAudioOnlyMedia ? .audioOnly : plan.downloadType)
                audio = plan.audioFormat
                container = plan.container
                saveCover = plan.saveCover
                selectedFormat = plan.selectedFormat?.formatId ?? ""
            } else {
                type = metadata.isGif ? .gif : (isAudioOnlyMedia ? .audioOnly : .videoWithAudio)
                container = settings.defaultVideoContainer
            }
        }
    }

    private func modeMenuItem(_ value: DownloadType, _ title: String, _ icon: String) -> some View {
        Button {
            OmniHaptics.selection()
            withAnimation(OmniMotion.resolve(OmniMotion.smooth, reduceMotion: reduceMotion)) {
                type = value
            }
        } label: {
            Label(title, systemImage: type == value ? "checkmark" : icon)
        }
    }

    private func modeTitle(_ value: DownloadType) -> String {
        switch value {
        case .videoWithAudio, .auto: return "视频"
        case .videoOnly: return "纯画面"
        case .audioOnly: return "音频"
        case .gif: return "GIF"
        default: return "视频"
        }
    }

    private func modeIcon(_ value: DownloadType) -> String {
        switch value {
        case .videoWithAudio, .auto: return "film"
        case .videoOnly: return "speaker.slash"
        case .audioOnly: return "music.note"
        case .gif: return "photo.stack"
        default: return "film"
        }
    }

    private var autoQualityCard: some View {
        let isSelected = selectedFormat.isEmpty
        return Button {
            OmniHaptics.selection()
            withAnimation(OmniMotion.resolve(OmniMotion.quick, reduceMotion: reduceMotion)) {
                selectedFormat = ""
            }
        } label: {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text(L("自适应最高画质 (推荐)"))
                        .font(.subheadline.weight(.semibold))
                        .foregroundColor(OmniPalette.onSurface)
                    Text(L("根据可用源自动匹配最佳视频与音频轨"))
                        .font(.caption2)
                        .foregroundColor(OmniPalette.secondary)
                }
                Spacer()
                Image(systemName: isSelected ? "checkmark.circle.fill" : "circle")
                    .font(.body)
                    .foregroundColor(isSelected ? OmniPalette.primary : OmniPalette.outline)
            }
            .padding(12)
            .background(
                isSelected ? OmniPalette.primaryContainer.opacity(0.42) : OmniPalette.surface,
                in: RoundedRectangle(cornerRadius: 14, style: .continuous)
            )
            .overlay(
                RoundedRectangle(cornerRadius: 14, style: .continuous)
                    .stroke(isSelected ? OmniPalette.primary : OmniPalette.outline.opacity(0.45), lineWidth: isSelected ? 1.5 : 0.6)
            )
        }
        .buttonStyle(OmniFluidPressStyle(scale: 0.985))
    }

    private func formatCard(_ format: FormatOption) -> some View {
        let isSelected = selectedFormat == format.formatId
        let premium = FormatSpecBadges.premiumBadges(for: format)
        let tier = FormatSpecBadges.neutralTierText(for: format)
        let codec = FormatSpecBadges.codecBadgeTag(format.vcodec)
        let dims = (format.width > 0 && format.height > 0) ? "\(format.width)×\(format.height)" : format.resolutionLabel

        return Button {
            OmniHaptics.selection()
            withAnimation(OmniMotion.resolve(OmniMotion.quick, reduceMotion: reduceMotion)) {
                selectedFormat = format.formatId
            }
        } label: {
            VStack(alignment: .leading, spacing: 6) {
                HStack(alignment: .top, spacing: 4) {
                    Text(dims)
                        .font(.subheadline.weight(.bold).monospacedDigit())
                        .foregroundColor(OmniPalette.onSurface)
                        .lineLimit(1)
                        .minimumScaleFactor(0.75)
                    Spacer(minLength: 2)
                    Image(systemName: isSelected ? "checkmark.circle.fill" : "circle")
                        .font(.caption.weight(.semibold))
                        .foregroundColor(isSelected ? OmniPalette.primary : OmniPalette.outline.opacity(0.7))
                }

                // 金色规格徽标或普通档位徽标
                HStack(spacing: 4) {
                    if !premium.isEmpty {
                        ForEach(premium.prefix(2), id: \.self) { badge in
                            GoldSpecBadge(text: badge)
                        }
                    } else {
                        neutralPill(tier)
                    }
                    Spacer(minLength: 0)
                }

                // 容器、编码与帧率标签
                HStack(spacing: 4) {
                    neutralPill(format.ext.uppercased())
                    if !codec.isEmpty {
                        neutralPill(codec)
                    }
                    if format.fps >= 48 {
                        neutralPill("\(format.fps)fps")
                    }
                    Spacer(minLength: 0)
                }

                Text(format.approximateSize.isEmpty ? " " : format.approximateSize)
                    .font(.caption2.monospacedDigit())
                    .foregroundColor(OmniPalette.secondary)
                    .lineLimit(1)
            }
            .padding(11)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(
                isSelected ? OmniPalette.primaryContainer.opacity(0.45) : OmniPalette.surface,
                in: RoundedRectangle(cornerRadius: 14, style: .continuous)
            )
            .overlay(
                RoundedRectangle(cornerRadius: 14, style: .continuous)
                    .stroke(isSelected ? OmniPalette.primary : OmniPalette.outline.opacity(0.45), lineWidth: isSelected ? 1.5 : 0.6)
            )
        }
        .buttonStyle(OmniFluidPressStyle(scale: 0.97))
        .accessibilityAddTraits(isSelected ? .isSelected : [])
    }

    private func audioCard(_ format: AudioFormat) -> some View {
        let isSelected = audio == format
        let badges = FormatSpecBadges.audioPremiumBadges(for: format)

        return Button {
            OmniHaptics.selection()
            withAnimation(OmniMotion.resolve(OmniMotion.quick, reduceMotion: reduceMotion)) {
                audio = format
            }
        } label: {
            HStack(spacing: 6) {
                VStack(alignment: .leading, spacing: 4) {
                    HStack(spacing: 5) {
                        Text(format.rawValue.uppercased())
                            .font(.subheadline.weight(.bold))
                            .foregroundColor(OmniPalette.onSurface)
                        ForEach(badges, id: \.self) { badge in
                            GoldSpecBadge(text: badge)
                        }
                    }
                    Text(format == .flac || format == .wav ? L("无损音质") : L("通用编码"))
                        .font(.caption2)
                        .foregroundColor(OmniPalette.secondary)
                }
                Spacer(minLength: 0)
                Image(systemName: isSelected ? "checkmark.circle.fill" : "circle")
                    .font(.subheadline)
                    .foregroundColor(isSelected ? OmniPalette.primary : OmniPalette.outline)
            }
            .padding(12)
            .background(
                isSelected ? OmniPalette.primaryContainer.opacity(0.45) : OmniPalette.surface,
                in: RoundedRectangle(cornerRadius: 14, style: .continuous)
            )
            .overlay(
                RoundedRectangle(cornerRadius: 14, style: .continuous)
                    .stroke(isSelected ? OmniPalette.primary : OmniPalette.outline.opacity(0.45), lineWidth: isSelected ? 1.5 : 0.6)
            )
        }
        .buttonStyle(OmniFluidPressStyle(scale: 0.97))
        .accessibilityAddTraits(isSelected ? .isSelected : [])
    }

    private func neutralPill(_ text: String) -> some View {
        Text(text)
            .font(.system(size: 10, weight: .medium))
            .foregroundColor(OmniPalette.secondary)
            .padding(.horizontal, 5)
            .padding(.vertical, 2)
            .background(OmniPalette.surfaceVariant, in: RoundedRectangle(cornerRadius: 4, style: .continuous))
            .lineLimit(1)
    }

    private func submit() {
        let rows = collection ? episodes.filter { selectedEpisodes.contains(identity($0)) } : [metadata]
        let collectionId = rows.count > 1 ? UUID().uuidString : nil
        let targetContainer = (type == .videoWithAudio || type == .videoOnly) ? container.rawValue : nil
        let ruleDup = initialRulePlan?.duplicatePolicy?.rawValue

        let tasks = rows.enumerated().map { index, row -> DownloadTask in
            let intended = metadata.availableVideoFormats.first { $0.formatId == selectedFormat }
            let format = row.availableVideoFormats.first { $0.formatId == selectedFormat } ?? (intended == nil ? row.availableVideoFormats.first : nil)
            let quality = format ?? intended
            return DownloadTask(
                url: row.url,
                title: row.title,
                author: row.author,
                thumbnailUrl: row.thumbnailUrl,
                downloadType: type,
                selectedResolution: quality?.resolutionLabel ?? (type == .gif ? "GIF" : "best"),
                audioFormat: audio,
                collectionId: collectionId,
                collectionTitle: collectionId == nil ? nil : metadata.title,
                episodeIndex: index + 1,
                episodeTotal: rows.count,
                selectedVideoFormatId: format?.formatId,
                sourceRef: format?.sourceRef,
                mediaId: row.mediaId,
                providerId: row.providerId,
                expectedDurationMs: format?.sourceDurationMs ?? row.expectedDurationMs,
                selectedWidth: quality?.width,
                selectedHeight: quality?.height,
                saveCover: saveCover,
                selectedFPS: quality?.fps,
                selectedDynamicRange: quality?.dynamicRange,
                selectedCodec: quality?.vcodec,
                duplicatePolicy: ruleDup,
                videoContainer: targetContainer
            )
        }
        OmniHaptics.success()
        manager.addTasks(tasks)
        presentation.wrappedValue.dismiss()
    }
}
