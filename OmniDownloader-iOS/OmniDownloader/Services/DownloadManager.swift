import Foundation
import Combine

extension Notification.Name { static let omniAnalyzeURL=Notification.Name("omniAnalyzeURL") }

extension ImagePost {
    func canResume(_ task: DownloadTask) -> Bool {
        guard task.status == .waitingForAuth,
              task.downloadType == .image || task.downloadType == .imageZip,
              task.imagePlatform == nil || task.imagePlatform == platform,
              task.mediaId.map({ $0 == contentId }) ?? (task.url == url) else { return false }
        if frameArchive != nil { return task.downloadType == .imageZip }
        let ids = Set(task.selectedImageIds ?? [])
        return !ids.isEmpty && ids.isSubset(of: Set(resources.map(\.id)))
    }
}

@MainActor public final class DownloadManager:ObservableObject{
    public struct RemovedTaskRecord: Equatable {
        public let task: DownloadTask
        public let originalIndex: Int
    }
    public static let shared=DownloadManager()
    public private(set) var tasksRevision: UInt64 = 0
    @Published public private(set) var tasks:[DownloadTask]=[]{
        didSet {
            tasksRevision &+= 1
            TaskProgressStore.shared.syncTasks(tasks)
        }
    }
    @Published var pendingRetry:String?
    @Published private(set) var importingGifVideos = false
    private var operations:[String:Task<Void,Never>]=[:]
    private var generations:[String:UUID]=[:]
    private var progressTimes:[String:TimeInterval]=[:]
    private var foregroundPaused=Set<String>()
    private let persistence=DispatchQueue(label:"com.omni.downloader.persistence",qos:.utility)
    private var saveWork:DispatchWorkItem?
    private let storage:URL
    public init(){
        let root=FileManager.default.urls(for:.applicationSupportDirectory,in:.userDomainMask)[0]
        try? FileManager.default.createDirectory(at:root,withIntermediateDirectories:true)
        storage=root.appendingPathComponent("omni_tasks.json")
        let legacy=FileManager.default.urls(for:.documentDirectory,in:.userDomainMask)[0].appendingPathComponent("omni_tasks.json")
        let source=FileManager.default.fileExists(atPath:storage.path) ? storage:legacy
        if let data=try? Data(contentsOf:source),let saved=try? JSONDecoder().decode([DownloadTask].self,from:data){
            tasks=saved.map{task in var item=task;if [.pending,.analyzing,.downloading,.processing].contains(item.status){item.status = .paused;item.errorMessage=OmniLocalization.text("应用退出中断了任务，可继续或重新解析")};return item}
            if source==legacy{saveTasks(force:true)}
        }
        TaskProgressStore.shared.syncTasks(tasks)
    }
    public func saveTasks(force:Bool=false){
        saveWork?.cancel()
        let snapshot=tasks,file=storage
        let item=DispatchWorkItem{guard let data=try? JSONEncoder().encode(snapshot) else{return};try? data.write(to:file,options:[.atomic,.completeFileProtectionUntilFirstUserAuthentication])}
        saveWork=item
        if force{persistence.async(execute:item)}else{persistence.asyncAfter(deadline:.now()+1,execute:item)}
    }
    public func addTask(_ source:DownloadTask){
        guard !tasks.contains(where:{$0.id==source.id}) else{return}
        var task=source;task.status = .pending;task.progress=0;task.errorMessage=nil
        addTasks([task])
    }
    static func includingCovers(_ rows:[DownloadTask])->[DownloadTask] {
        rows.flatMap{source->[DownloadTask] in
            guard source.saveCover == true,[.videoWithAudio,.videoOnly,.audioOnly,.gif].contains(source.downloadType) else{return [source]}
            var task=source;task.saveCover=false
            let cover=DownloadTask(id:source.id+"-cover",url:source.url,title:source.title+"_cover",author:source.author,thumbnailUrl:source.thumbnailUrl,downloadType:.cover,collectionId:source.collectionId,collectionTitle:source.collectionTitle,episodeIndex:source.episodeIndex,episodeTotal:source.episodeTotal,mediaId:source.mediaId)
            return [task,cover]
        }
    }
    static func pendingInsertions(_ rows: [DownloadTask], existing: [DownloadTask]) -> [DownloadTask] {
        guard !rows.isEmpty else { return [] }
        var ids = Set(existing.map(\.id))
        var additions: [DownloadTask] = []
        additions.reserveCapacity(rows.count)
        // 反向去重保留批次中最后一条，已有任务及其进度优先。
        for var task in includingCovers(rows).reversed() where ids.insert(task.id).inserted {
            task.status = .pending
            additions.append(task)
        }
        additions.reverse()
        return additions
    }

    public func addTasks(_ rows: [DownloadTask]) {
        let additions = Self.pendingInsertions(rows, existing: tasks)
        if !additions.isEmpty {
            tasks.insert(contentsOf: additions, at: 0)
            saveTasks(force: true)
        }
        pump()
    }
    public func addBatchTasks(_ rows:[DownloadTask]){addTasks(rows)}
    private func pump(){
        let limit=max(1,min(5,UserDefaults.standard.object(forKey:"omni.concurrent") as? Int ?? 3))
        for task in tasks.reversed() where task.status == .pending && operations[task.id]==nil{
            if operations.count>=limit{break};start(task)
        }
    }
    private func start(_ task:DownloadTask){
        let generation=UUID();generations[task.id]=generation
        TaskProgressStore.shared.model(for: task.id).reset(progress: task.progress, stage: "")
        update(task.id){$0.status = .downloading;$0.errorMessage=nil}
        operations[task.id]=Task{[weak self]in
            guard let self=self else{return}
            defer{if self.generations[task.id]==generation{self.operations.removeValue(forKey:task.id);self.generations.removeValue(forKey:task.id);self.progressTimes.removeValue(forKey:task.id);self.saveTasks(force:true);self.pump()}}
            do{
                try Task.checkCancellation()
                let output=try await NativeMediaPipeline.execute(task,progress:{[weak self]value,message in Task{@MainActor in
                    guard let self=self,self.generations[task.id]==generation else{return}
                    let now=ProcessInfo.processInfo.systemUptime
                    if value<98,now-(self.progressTimes[task.id] ?? 0)<0.25{return};self.progressTimes[task.id]=now
                    // 完成后相册写入可能尚未结束，忽略这段时间里迟到的进度。
                    let store = TaskProgressStore.shared
                    guard let status = store.runningStatus(for: task.id) else { return }
                    store.updateStage(taskId: task.id, progress: value, stage: message)
                    let targetStatus: TaskStatus = value >= 85 ? .processing : .downloading
                    if status != targetStatus {
                        self.update(task.id){ item in
                            item.progress = value
                            item.eta = message
                            item.status = targetStatus
                        }
                    }
                }})
                guard !Task.isCancelled,self.generations[task.id]==generation else{throw CancellationError()}
                TaskProgressStore.shared.finish(taskId: task.id, progress: 100)
                self.update(task.id){$0.localFilePath=output.path;$0.status = .completed;$0.progress=100;$0.eta=""}
                if CookieStore.shared.autoSaveToAlbum,![.audioOnly,.imageZip].contains(task.downloadType){
                    do{
                        if [.image,.gif,.cover].contains(task.downloadType){try await MediaSaver.shared.saveImageToAlbum(fileUrl:output)}
                        else{try await MediaSaver.shared.saveVideoToAlbum(fileUrl:output)}
                    }catch{self.update(task.id){$0.errorMessage=OmniLocalization.fmt("文件已保存，相册写入未完成：%@", error.localizedDescription)}}
                }
            }catch{
                guard self.generations[task.id]==generation else{return}
                if Task.isCancelled || error is CancellationError{return}
                let message=OmniPlatform.formatError(error)
                if message.contains("FOREGROUND_REQUIRED"){foregroundPaused.insert(task.id);self.update(task.id){$0.status = .paused;$0.errorMessage=message};return}
                let waiting=["AUTH_REQUIRED","CHALLENGE_REQUIRED","SOURCE_EXPIRED","BROWSER_ASSIST_REQUIRED","COOKIE_INVALID"].contains{message.contains($0)}
                self.update(task.id){$0.status=waiting ? .waitingForAuth:.failed;$0.errorMessage=message;$0.eta=""}
            }
        }
    }
    private func update(_ id:String,_ body:(inout DownloadTask)->Void){guard let index=tasks.firstIndex(where:{$0.id==id}) else{return};body(&tasks[index]);saveTasks()}
    static func queueChange(_ rows: [DownloadTask], to status: TaskStatus,
                            matching: (DownloadTask) -> Bool) -> (rows: [DownloadTask], ids: [String]) {
        var result = rows
        var ids = [String]()
        for index in rows.indices where matching(rows[index]) {
            ids.append(rows[index].id)
            result[index].status = status
            if status == .pending {
                result[index].errorMessage = nil
            } else {
                result[index].speed = ""
                result[index].eta = ""
            }
        }
        return (result, ids)
    }

    private func changeQueue(to status: TaskStatus, matching: (DownloadTask) -> Bool) {
        let change = Self.queueChange(tasks, to: status, matching: matching)
        guard !change.ids.isEmpty else { return }
        var rows = change.rows
        for id in change.ids {
            foregroundPaused.remove(id)
            progressTimes.removeValue(forKey: id)
            if status != .pending {
                generations.removeValue(forKey: id)
                operations.removeValue(forKey: id)?.cancel()
                if let idx = rows.firstIndex(where: { $0.id == id }) {
                    let live = TaskProgressStore.shared.model(for: id, initialProgress: rows[idx].progress).progress
                    if live > rows[idx].progress { rows[idx].progress = live }
                }
            }
        }
        // 必须先让整批任务退出待执行状态，避免暂停前一条后调度器又启动下一条。
        tasks = rows
        saveTasks(force: true)
        pump()
    }

    private func stop(_ id: String, status: TaskStatus) {
        changeQueue(to: status) { $0.id == id }
    }
    public func pauseTask(id:String){stop(id,status:.paused)}
    public func cancelTask(id:String){stop(id,status:.cancelled)}
    public func resumeTask(id:String){retryTask(id:id)}
    public func retryTask(id:String){
        guard let task=tasks.first(where:{$0.id==id}),![.downloading,.processing,.pending].contains(task.status) else{return}
        if task.status == .waitingForAuth{
            pendingRetry=id;NotificationCenter.default.post(name:[.image,.imageZip].contains(task.downloadType) ? .omniAnalyzeImages:.omniAnalyzeURL,object:task.url);return
        }
        update(id){$0.status = .pending;$0.errorMessage=nil};pump()
    }
    func acceptRefreshed(_ metadata:VideoMetadata)->Bool{
        guard let id=pendingRetry,let index=tasks.firstIndex(where:{$0.id==id}) else{return false}
        guard ![.image, .imageZip].contains(tasks[index].downloadType) else { return false }
        let old=tasks[index],rows=metadata.multiMediaList.isEmpty ? [metadata]:metadata.multiMediaList
        guard let row=rows.first(where:{old.mediaId==nil || $0.mediaId==old.mediaId}),!row.availableVideoFormats.isEmpty else{return false}
        guard let format=row.availableVideoFormats.first(where:{MediaQuality.meets($0,old)}) else{return false}
        var replacement=DownloadTask(id:old.id,url:row.url,title:old.title,author:row.author,thumbnailUrl:row.thumbnailUrl,downloadType:old.downloadType,selectedResolution:format.resolutionLabel,audioFormat:old.audioFormat,collectionId:old.collectionId,collectionTitle:old.collectionTitle,episodeIndex:old.episodeIndex,episodeTotal:old.episodeTotal,selectedVideoFormatId:format.formatId,mediaId:row.mediaId,expectedDurationMs:format.sourceDurationMs ?? row.expectedDurationMs,selectedWidth:format.width,selectedHeight:format.height,saveCover:old.saveCover ?? false,selectedFPS:old.selectedFPS,selectedDynamicRange:old.selectedDynamicRange,selectedCodec:old.selectedCodec,sourceReferer:old.sourceReferer,duplicatePolicy:old.duplicatePolicy,videoContainer:old.videoContainer)
        replacement.maximumShortEdge = old.maximumShortEdge
        replacement.createdAt=old.createdAt;tasks[index]=replacement;pendingRetry=nil;saveTasks(force:true);pump();return true
    }
    public func deleteTask(id:String,deleteFile:Bool=true){
        guard let task=tasks.first(where:{$0.id==id}) else{return}
        generations.removeValue(forKey:id);operations.removeValue(forKey:id)?.cancel()
        if deleteFile,let path=task.localFilePath{
            TaskFileSizeCache.shared.invalidate(path)
            try? FileManager.default.removeItem(at:URL(fileURLWithPath:path))
        }
        tasks.removeAll{$0.id==id};saveTasks(force:true);pump()
    }
    /// 直接移除队列记录（保留本地磁盘文件）并返回可撤销快照，供 4.5s Undo Toast 完整恢复。
    public func removeTaskRecords(ids: Set<String>) -> [RemovedTaskRecord] {
        guard !ids.isEmpty else { return [] }
        var removed: [RemovedTaskRecord] = []
        for (index, item) in tasks.enumerated() where ids.contains(item.id) {
            generations.removeValue(forKey: item.id)
            operations.removeValue(forKey: item.id)?.cancel()
            progressTimes.removeValue(forKey: item.id)
            foregroundPaused.remove(item.id)
            var snapshot = item
            let live = TaskProgressStore.shared.model(for: item.id, initialProgress: item.progress).progress
            if live > snapshot.progress {
                snapshot.progress = live
            }
            if [.pending, .analyzing, .downloading, .processing].contains(snapshot.status) {
                snapshot.status = .paused
            }
            removed.append(RemovedTaskRecord(task: snapshot, originalIndex: index))
        }
        guard !removed.isEmpty else { return [] }
        tasks.removeAll { ids.contains($0.id) }
        saveTasks(force: true)
        pump()
        return removed
    }

    public func removeCompletedRecords() -> [RemovedTaskRecord] {
        let completedIds = Set(tasks.filter { $0.status == .completed }.map(\.id))
        return removeTaskRecords(ids: completedIds)
    }

    public func restoreTaskRecords(_ records: [RemovedTaskRecord]) {
        guard !records.isEmpty else { return }
        var existingIds = Set(tasks.map(\.id))
        let sorted = records.sorted { $0.originalIndex < $1.originalIndex }
        var updated = tasks
        for record in sorted where existingIds.insert(record.task.id).inserted {
            let targetIndex = max(0, min(record.originalIndex, updated.count))
            updated.insert(record.task, at: targetIndex)
        }
        tasks = updated
        saveTasks(force: true)
        pump()
    }
    public func clearCompletedTasks(){tasks.removeAll{$0.status == .completed};saveTasks(force:true)}
    func resumeForegroundProcessing(){let ids=foregroundPaused;foregroundPaused.removeAll();for id in ids{if tasks.first(where:{$0.id==id})?.status == .paused{retryTask(id:id)}}}
    public func clearHistory(){guard !tasks.contains(where:{[.pending,.downloading,.processing].contains($0.status)}) else{return};operations.values.forEach{$0.cancel()};operations.removeAll();generations.removeAll();tasks.removeAll();saveTasks(force:true)}
    func acceptRefreshedImages(_ post: ImagePost) -> Bool {
        guard let id = pendingRetry, let index = tasks.firstIndex(where: { $0.id == id }) else { return false }
        let old = tasks[index]
        guard post.canResume(old) else { return false }
        MediaSources.shared.remember(post)
        var replacement=DownloadTask(id:old.id,url:post.url,title:old.title,author:post.author,thumbnailUrl:old.thumbnailUrl,downloadType:old.downloadType,collectionId:old.collectionId,collectionTitle:old.collectionTitle,episodeIndex:old.episodeIndex,episodeTotal:old.episodeTotal,mediaId:post.contentId,imagePlatform:post.platform,selectedImageIds:old.selectedImageIds)
        replacement.createdAt=old.createdAt;tasks[index]=replacement;pendingRetry=nil;saveTasks(force:true);pump();return true
    }
    public func pauseAll() {
        changeQueue(to: .paused) { [.pending, .downloading, .processing].contains($0.status) }
    }

    public func resumeAll() {
        changeQueue(to: .pending) { [.paused, .failed, .cancelled].contains($0.status) }
    }

    public func cancelCollection(collectionId: String) {
        changeQueue(to: .cancelled) { $0.collectionId == collectionId && $0.status != .completed }
    }

    public func addLocalGifVideos(_ urls: [URL]) async -> (added: Int, skipped: Int) {
        guard !importingGifVideos else { return (0, urls.count) }
        importingGifVideos = true
        defer { importingGifVideos = false }
        let active = Set(tasks.lazy.filter {
            $0.downloadType == .gif && $0.url.hasPrefix("file://") &&
            [.pending, .downloading, .processing].contains($0.status)
        }.map(\.title))
        let fallback = OmniLocalization.text("本地视频转 GIF")
        let root = NativeMediaPipeline.workRoot.appendingPathComponent("local-gif-sources", isDirectory: true)
        let additions = await Task.detached(priority: .userInitiated) {
            Self.copyGifSources(urls, to: root, excluding: active, fallback: fallback)
        }.value
        if !additions.isEmpty { addTasks(additions) }
        return (additions.count, urls.count - additions.count)
    }

    nonisolated static func copyGifSources(_ urls: [URL], to root: URL,
                                           excluding active: Set<String>, fallback: String) -> [DownloadTask] {
        let files = FileManager.default
        do { try files.createDirectory(at: root, withIntermediateDirectories: true) }
        catch { return [] }
        var seen = Set<URL>()
        var result = [DownloadTask]()
        for url in urls {
            guard seen.insert(url.standardizedFileURL).inserted else { continue }
            let base = url.deletingPathExtension().lastPathComponent
            let title = base.isEmpty ? fallback : base
            guard !active.contains(title) else { continue }
            let access = url.startAccessingSecurityScopedResource()
            defer { if access { url.stopAccessingSecurityScopedResource() } }
            let ext = url.pathExtension.isEmpty ? "mp4" : url.pathExtension
            let id = String(UUID().uuidString.replacingOccurrences(of: "-", with: "").prefix(12)).lowercased()
            let dest = root.appendingPathComponent("\(id).\(ext)")
            do {
                try files.copyItem(at: url, to: dest)
                result.append(DownloadTask(id: id, url: dest.absoluteString, title: title,
                                           downloadType: .gif, selectedResolution: "GIF"))
            } catch { continue }
        }
        return result
    }

    public func cancelActiveGifs() {
        changeQueue(to: .cancelled) { $0.downloadType == .gif && [.pending, .downloading, .processing].contains($0.status) }
    }

    public func retryFailedGifs() {
        changeQueue(to: .pending) { $0.downloadType == .gif && [.failed, .cancelled, .paused].contains($0.status) }
    }

    public func deleteCollection(collectionId:String,deleteFiles:Bool=true){for id in tasks.filter({$0.collectionId==collectionId}).map(\.id){deleteTask(id:id,deleteFile:deleteFiles)}}

    public func pauseCollection(collectionId: String) {
        changeQueue(to: .paused) { $0.collectionId == collectionId && [.pending, .downloading, .processing].contains($0.status) }
    }

    public func resumeCollection(collectionId: String) {
        changeQueue(to: .pending) { $0.collectionId == collectionId && [.paused, .failed, .cancelled].contains($0.status) }
        if let waiting = tasks.first(where: { $0.collectionId == collectionId && $0.status == .waitingForAuth }) {
            // pendingRetry 只能指向一项，连续跳转会覆盖正在验证的目标。
            retryTask(id: waiting.id)
        }
    }

    public func retryCollection(collectionId: String) { resumeCollection(collectionId: collectionId) }

    static func taskList(_ rows: [DownloadTask], completed: Bool) -> (items: [TaskDisplayItem], otherCount: Int) {
        var hiddenCollections = Set<String>()
        var hiddenSingles = 0
        var groups: [String: [DownloadTask]] = [:]
        var items: [TaskDisplayItem] = []
        for task in rows {
            let id = task.collectionId ?? ""
            guard (task.status == .completed) == completed else {
                // 另一页仅显示分组后的计数，无需复制或排序其分集。
                if id.isEmpty { hiddenSingles += 1 } else { hiddenCollections.insert(id) }
                continue
            }
            if id.isEmpty {
                items.append(.single(task: task))
            } else {
                if groups[id] == nil {
                    items.append(.collection(collectionId: id, collectionTitle: task.collectionTitle ?? task.title, tasks: []))
                }
                groups[id, default: []].append(task)
            }
        }
        for index in items.indices {
            guard case let .collection(id, title, _) = items[index],
                  var episodes = groups.removeValue(forKey: id) else { continue }
            episodes.sort { $0.episodeIndex < $1.episodeIndex }
            items[index] = .collection(collectionId: id, collectionTitle: title, tasks: episodes)
        }
        return (items, hiddenSingles + hiddenCollections.count)
    }

    public func getDisplayItems(completed: Bool) -> [TaskDisplayItem] {
        Self.taskList(tasks, completed: completed).items
    }
    public var displayItems:[TaskDisplayItem]{getDisplayItems(completed:false)+getDisplayItems(completed:true)}
}
