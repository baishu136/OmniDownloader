import Foundation
import Combine

enum BatchInput {
    struct Preview: Sendable {
        let source: String
        let links: [String]
        let isBlank: Bool

        fileprivate init(_ text: String) {
            source = text
            isBlank = text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
            links = isBlank ? [] : BatchInput.links(text)
        }
    }

    static func links(_ text: String) -> [String] {
        // 超出上限时保留第 101 条，避免把超限输入当成可提交的前 100 条。
        UrlSniffer.batchLinks(from: text, limit: 101)
    }
}

struct BatchEntry:Identifiable,Codable {
    var id=UUID().uuidString
    let url:String
    var state="等待"
    var message=""
    var count=0
}

@MainActor final class BatchDownloads:ObservableObject {
    static let shared=BatchDownloads()
    @Published var draft=""
    @Published private(set) var rows:[BatchEntry]=[]
    @Published private(set) var running=false
    @Published var notice=""
    @Published var mode=DownloadType.auto
    @Published var audioFormat=AudioFormat.mp3
    @Published var maxHeight=0
    @Published var allEpisodes=true
    @Published var saveCover=false
    private var operation:Task<Void,Never>?
    private var epoch=UUID()
    private let file: URL
    private let storage = Storage()
    private var pendingSave: Task<Void, Never>?
    @Published private var initialLoad: Task<Void, Never>? = nil
    var restoring: Bool { initialLoad != nil }

    private struct Snapshot:Codable {
        let draft:String;let rows:[BatchEntry]
        var mode:DownloadType?;var audio:AudioFormat?;var height:Int?;var episodes:Bool?;var cover:Bool?
    }
    private actor Storage {
        func read(_ file: URL) -> Snapshot? {
            guard !Task.isCancelled, let data = try? Data(contentsOf: file),
                  !Task.isCancelled, let saved = try? JSONDecoder().decode(Snapshot.self, from: data)
            else { return nil }
            let rows = saved.rows.map { original -> BatchEntry in
                var row = original
                if row.state == "解析中" { row.state = "等待" }
                return row
            }
            return Snapshot(draft: saved.draft, rows: rows, mode: saved.mode, audio: saved.audio,
                            height: saved.height, episodes: saved.episodes, cover: saved.cover)
        }

        func write(_ snapshot: Snapshot, to file: URL) throws {
            // 已经开始的原子写入先完成，排队期间被新快照取代的写入直接跳过。
            try Task.checkCancellation()
            try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
            let data = try JSONEncoder().encode(snapshot)
            try Task.checkCancellation()
            try data.write(to: file, options: [.atomic, .completeFileProtectionUntilFirstUserAuthentication])
        }

        func preview(_ text: String) -> BatchInput.Preview {
            BatchInput.Preview(Task.isCancelled ? "" : text)
        }

        func readText(from url: URL) throws -> String {
            try Task.checkCancellation()
            let access = url.startAccessingSecurityScopedResource()
            defer { if access { url.stopAccessingSecurityScopedResource() } }
            let limit = 1_048_576
            let handle = try FileHandle(forReadingFrom: url)
            defer { try? handle.close() }
            var data = Data()
            while data.count <= limit {
                try Task.checkCancellation()
                guard let chunk = try handle.read(upToCount: min(65_536, limit + 1 - data.count)),
                      !chunk.isEmpty else { break }
                data.append(chunk)
            }
            guard data.count <= limit else { throw OmniPlatform.error("BATCH_LIMIT", "TXT 最大 1 MiB") }
            guard let text = String(data: data, encoding: .utf8) ?? String(data: data, encoding: .utf16) else {
                throw OmniPlatform.error("INVALID_INPUT", "请使用 UTF-8 或 UTF-16 文本")
            }
            return text
        }
    }

    init(file: URL? = nil) {
        let location = file ?? FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("omni-batch.json")
        self.file = location
        initialLoad = Task { [weak self, storage] in
            let saved = await storage.read(location)
            guard let self = self, !Task.isCancelled else { return }
            defer { self.initialLoad = nil }
            guard let saved = saved else { return }
            if self.draft.isEmpty { self.draft = saved.draft }
            self.rows = saved.rows
            self.mode = saved.mode ?? .auto
            self.audioFormat = saved.audio ?? .mp3
            self.maxHeight = saved.height ?? 0
            self.allEpisodes = saved.episodes ?? true
            self.saveCover = saved.cover ?? false
        }
    }

    func waitUntilLoaded() async {
        await initialLoad?.value
    }

    @discardableResult
    func save(debounce: Bool = false) -> Task<Void, Never> {
        pendingSave?.cancel()
        let task = Task {
            do {
                // 启动时立即切后台也不能用尚未恢复的空队列覆盖草稿。
                await waitUntilLoaded()
                if debounce { try await Task.sleep(nanoseconds: 250_000_000) }
                try Task.checkCancellation()
                let snapshot = Snapshot(draft: draft, rows: rows, mode: mode, audio: audioFormat,
                                        height: maxHeight, episodes: allEpisodes, cover: saveCover)
                try await storage.write(snapshot, to: file)
            } catch {
                if !Task.isCancelled { notice = OmniLocalization.text("批量草稿保存失败") }
            }
        }
        pendingSave = task
        return task
    }

    func preview(_ input: String) async -> BatchInput.Preview {
        await storage.preview(input)
    }

    func readDraftText(from url: URL) async throws -> String {
        try await storage.readText(from: url)
    }

    @discardableResult
    func prepare(for operationScope: UUID? = nil, preview: BatchInput.Preview? = nil) async -> Bool {
        let scope = epoch
        await waitUntilLoaded()
        guard !Task.isCancelled, epoch == scope, !running || operationScope == epoch else { return false }
        let input = draft
        let urls: [String]
        if let preview = preview, preview.source == input {
            urls = preview.links
        } else {
            urls = await storage.preview(input).links
        }
        guard !Task.isCancelled, scope == epoch, draft == input else { return false }
        guard urls.count <= 100 else {
            notice = OmniLocalization.text("单次最多 100 条链接，请拆分后导入")
            return false
        }
        let old = Dictionary(rows.map { ($0.url, $0) }, uniquingKeysWith: { first, _ in first })
        rows = urls.map { old[$0] ?? BatchEntry(url: $0) }
        notice = urls.isEmpty ? OmniLocalization.text("没有找到可用链接") : OmniLocalization.fmt("已整理 %d 条链接", rows.count)
        save()
        return !urls.isEmpty
    }

    func importText(from url: URL, onSuccess: @escaping () -> Void) {
        guard !running else { return }
        let scope = UUID()
        epoch = scope
        running = true
        operation = Task {
            defer { if epoch == scope { running = false; operation = nil } }
            do {
                await waitUntilLoaded()
                let text = try await storage.readText(from: url)
                guard !Task.isCancelled, epoch == scope else { return }
                draft = text
                if await prepare(for: scope), !Task.isCancelled, epoch == scope { onSuccess() }
            } catch {
                if !Task.isCancelled && epoch == scope { notice = error.localizedDescription }
            }
        }
    }

    func clear() {
        guard !running else { return }
        epoch = UUID()
        initialLoad?.cancel()
        initialLoad = nil
        draft = ""
        rows = []
        notice = ""
        save()
    }

    func cancel() {
        guard !restoring || running || !draft.isEmpty else { return }
        epoch = UUID()
        operation?.cancel()
        operation = nil
        running = false
        for index in rows.indices where rows[index].state == "解析中" {
            rows[index].state = "等待"
        }
        save()
    }

    func start(manager: DownloadManager, capture: @escaping (String) async throws -> CapturedTarget,
               retry: Bool = false, preview: BatchInput.Preview? = nil) {
        guard !running else{return}
        let scope = UUID()
        epoch = scope
        running = true
        notice = ""
        operation = Task {
            defer {
                if epoch == scope {
                    running = false
                    operation = nil
                    save()
                }
            }
            await waitUntilLoaded()
            guard !Task.isCancelled, epoch == scope else { return }
            if !retry {
                guard await prepare(for: scope, preview: preview), !Task.isCancelled, epoch == scope else { return }
                notice = ""
            }
            let pending = rows.filter { retry ? $0.state == "失败" : $0.state != "已加入" }.map(\.id)
            for id in pending {
                guard !Task.isCancelled,epoch==scope,let index=rows.firstIndex(where:{$0.id==id}) else{return}
                if manager.tasks.contains(where:{$0.collectionId==id}){rows[index].state="已加入";continue}
                rows[index].state="解析中";rows[index].message="";save()
                do {
                    let result=try await capture(rows[index].url)
                    try Task.checkCancellation();guard epoch==scope else{return}
                    let tasks=try makeTasks(result,group:id)
                    manager.addTasks(tasks);rows[index].count=DownloadManager.includingCovers(tasks).count;rows[index].state="已加入"
                }catch is CancellationError{if epoch==scope{rows[index].state="等待"};return}
                catch{
                    guard epoch==scope,!Task.isCancelled,rows.indices.contains(index),rows[index].id==id else{return}
                    rows[index].state="失败";rows[index].message=error.localizedDescription
                }
                save()
            }
        }
    }
    func makeTasks(_ result:CapturedTarget,group:String)throws->[DownloadTask] {
        switch result {
        case .images(let post):
            guard mode == .auto || mode == .imageZip else{throw OmniPlatform.error("NO_MEDIA","目标为图文，请选择自动识别或图文 ZIP")}
            guard !post.resources.isEmpty || post.frameArchive != nil else{throw OmniPlatform.error("NO_MEDIA","没有可用图片")}
            MediaSources.shared.remember(post)
            return [DownloadTask(url:post.url,title:post.title,author:post.author,thumbnailUrl:post.resources.first?.url ?? "",downloadType:.imageZip,collectionId:group,collectionTitle:post.title,episodeIndex:1,episodeTotal:1,mediaId:post.contentId,imagePlatform:post.platform,selectedImageIds:post.resources.map(\.id))]
        case .video(let metadata):
            guard mode != .imageZip else{throw OmniPlatform.error("NO_MEDIA","目标不是图文")}
            let values=metadata.multiMediaList.isEmpty || !allEpisodes ? [metadata]:metadata.multiMediaList
            guard values.count<=100 else{throw OmniPlatform.error("BATCH_LIMIT","单条链接最多 100 个媒体，请在首页选择范围")}
            let output=try values.enumerated().map { index,value -> DownloadTask in
                let kind=mode == .auto ? DownloadType.videoWithAudio:mode
                let formats=MediaQuality.sorted(value.availableVideoFormats.filter{!$0.isAudioOnly && (maxHeight==0 || ($0.width>0 && $0.height>0 && min($0.width,$0.height)<=maxHeight))})
                let selected=kind == .audioOnly ? value.availableAudioFormats.first ?? formats.first:formats.first
                // Bilibili returns playable streams for the requested part only. The pipeline
                // resolves the remaining parts by their own media IDs just before transferring.
                let deferredPart = values.count > 1 && value.siteName == "哔哩哔哩"
                    && OmniPlatform.detect(value.url) == value.siteName && value.mediaId?.isEmpty == false
                    && value.availableVideoFormats.isEmpty && value.availableAudioFormats.isEmpty
                guard selected != nil || deferredPart || kind == .cover || (kind == .gif && value.isGif) else {
                    throw OmniPlatform.error("FORMAT_NOT_AVAILABLE","没有符合所选画质的媒体源")
                }
                let limit: Int? = maxHeight > 0 && kind != .audioOnly && kind != .cover ? maxHeight : nil
                let resolution = selected?.resolutionLabel ?? limit.map { "≤ \($0)p" } ?? OmniLocalization.text("原始")
                var task = DownloadTask(
                    url: value.url, title: value.title, author: value.author, thumbnailUrl: value.thumbnailUrl,
                    downloadType: kind, selectedResolution: resolution, audioFormat: audioFormat,
                    collectionId: group, collectionTitle: metadata.title, episodeIndex: index + 1, episodeTotal: values.count,
                    selectedVideoFormatId: selected?.formatId, mediaId: value.mediaId, expectedDurationMs: value.expectedDurationMs,
                    selectedWidth: selected?.width, selectedHeight: selected?.height, saveCover: saveCover,
                    selectedFPS: selected?.fps, selectedDynamicRange: selected?.dynamicRange, selectedCodec: selected?.vcodec
                )
                task.maximumShortEdge = limit
                return task
            }
            MediaSources.shared.remember(metadata);return output
        }
    }
}
