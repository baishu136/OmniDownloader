import Foundation
import Combine

enum BatchInput {
    static func links(_ text:String)->[String] {
        var seen = Set<String>()
        return UrlSniffer.batchLinks(from: text).filter { NativeMediaParser.safeURL($0) && seen.insert($0).inserted }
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
    private let file:URL
    private struct Snapshot:Codable {
        let draft:String;let rows:[BatchEntry]
        var mode:DownloadType?;var audio:AudioFormat?;var height:Int?;var episodes:Bool?;var cover:Bool?
    }
    init(file:URL?=nil) {
        self.file=file ?? FileManager.default.urls(for:.applicationSupportDirectory,in:.userDomainMask)[0].appendingPathComponent("omni-batch.json")
        if let data=try? Data(contentsOf:self.file),let saved=try? JSONDecoder().decode(Snapshot.self,from:data){
            draft=saved.draft;rows=saved.rows.map{var row=$0;if row.state=="解析中"{row.state="等待"};return row}
            mode=saved.mode ?? .auto;audioFormat=saved.audio ?? .mp3;maxHeight=saved.height ?? 0
            allEpisodes=saved.episodes ?? true;saveCover=saved.cover ?? false
        }
    }
    func save() {
        do {
            try FileManager.default.createDirectory(at:file.deletingLastPathComponent(),withIntermediateDirectories:true)
            let data=try JSONEncoder().encode(Snapshot(draft:draft,rows:rows,mode:mode,audio:audioFormat,height:maxHeight,episodes:allEpisodes,cover:saveCover))
            try data.write(to:file,options:[.atomic,.completeFileProtectionUntilFirstUserAuthentication])
        }catch{notice=OmniLocalization.text("批量草稿保存失败")}
    }
    func prepare() {
        guard !running else{return}
        let urls=BatchInput.links(draft)
        guard urls.count<=100 else{notice=OmniLocalization.text("单次最多 100 条链接，请拆分后导入");return}
        let old=Dictionary(rows.map{($0.url,$0)},uniquingKeysWith:{first,_ in first})
        rows=urls.map{old[$0] ?? BatchEntry(url:$0)};notice=urls.isEmpty ? OmniLocalization.text("没有找到可用链接"):OmniLocalization.fmt("已整理 %d 条链接", rows.count);save()
    }
    func clear(){guard !running else{return};draft="";rows=[];notice="";save()}
    func cancel(){epoch=UUID();operation?.cancel();operation=nil;running=false;for i in rows.indices where rows[i].state=="解析中"{rows[i].state="等待"};save()}
    func start(manager:DownloadManager,capture:@escaping(String)async throws->CapturedTarget,retry:Bool=false) {
        guard !running else{return}
        if !retry{prepare()}
        guard !rows.isEmpty else{return}
        let pending=rows.filter{retry ? $0.state=="失败":$0.state != "已加入"}.map(\.id)
        let scope=UUID();epoch=scope;running=true;notice=""
        operation=Task {
            defer{if epoch==scope{running=false;save()}}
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
