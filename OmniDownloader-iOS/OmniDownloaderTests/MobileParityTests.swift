import XCTest
import Combine
@testable import OmniDownloader

final class MobileParityTests:XCTestCase {
    func testImageRetryRequiresMatchingPostEvenWhenImageIdsRepeat() {
        let url = "https://example.org/post/one"
        var post = ImagePost(url: url, platform: "Pixiv", contentId: "one", title: "",
                             resources: [PostImageResource(id: "0", url: url)])
        var task = DownloadTask(url: url, title: "", downloadType: .imageZip, status: .waitingForAuth,
                                mediaId: "one", imagePlatform: "Pixiv", selectedImageIds: ["0"])
        XCTAssertTrue(post.canResume(task))
        task.mediaId = "two"
        XCTAssertFalse(post.canResume(task))
        task.mediaId = "one"
        task.imagePlatform = "other"
        XCTAssertFalse(post.canResume(task))
        task.imagePlatform = "Pixiv"
        task.selectedImageIds = ["0", "1"]
        XCTAssertFalse(post.canResume(task))
        task.selectedImageIds = []
        XCTAssertFalse(post.canResume(task))
        post.frameArchive = url
        XCTAssertTrue(post.canResume(task))
        task.status = .cancelled
        XCTAssertFalse(post.canResume(task))
    }

    @MainActor func testDeepLinkBackToHomeKeepsTabBarVisibleWithoutPoppingSettings() {
        let bar = FloatingTabBarState()
        bar.pushHidden(in: 2)
        bar.pushHidden(in: 2)
        XCTAssertTrue(bar.isHidden(in: 2))
        XCTAssertFalse(bar.isHidden(in: 0))
        bar.popHidden(in: 0)
        bar.popHidden(in: 2)
        XCTAssertTrue(bar.isHidden(in: 2))
        XCTAssertFalse(bar.isHidden(in: 1))
        bar.popHidden(in: 2)
        XCTAssertFalse(bar.isHidden(in: 2))
    }

    @MainActor func testQueueCountAndTransferStatusFollowDifferentLifetimes() {
        let store = TaskProgressStore()
        let queued = (0..<1000).map {
            DownloadTask(id: "queue-\($0)", url: "https://example.org", title: "", status: .pending)
        }
        var live = DownloadTask(id: "live", url: "https://example.org", title: "", status: .downloading)
        store.syncTasks(queued + [live])
        XCTAssertEqual(store.aggregate.activeCount, 1001)
        XCTAssertNil(store.runningStatus(for: "queue-500"))
        XCTAssertEqual(store.runningStatus(for: live.id), .downloading)
        live.status = .processing
        store.syncTasks(queued + [live])
        XCTAssertEqual(store.runningStatus(for: live.id), .processing)
        live.status = .completed
        store.syncTasks(queued + [live])
        XCTAssertNil(store.runningStatus(for: live.id))
        XCTAssertEqual(store.aggregate.activeCount, 1000)
        store.syncTasks([])
        XCTAssertEqual(store.aggregate.activeCount, 0)
    }

    @MainActor func testProgressPublishesOneSnapshotAndKeepsFinalBytes() {
        let store = TaskProgressStore()
        let model = store.model(for: "sample")
        var updates = 0
        let observer = model.objectWillChange.sink { updates += 1 }
        defer { observer.cancel() }
        store.recordTransfer(taskId: "sample", totalBytesWritten: 3, totalBytesExpected: 10)
        XCTAssertEqual(updates, 1)
        store.recordTransfer(taskId: "sample", totalBytesWritten: 10, totalBytesExpected: 10)
        XCTAssertEqual(model.downloadedBytes, 10)
        XCTAssertEqual(updates, 2)
        store.finish(taskId: "sample", progress: 100, stage: "done")
        store.finish(taskId: "sample", progress: 100, stage: "done")
        XCTAssertEqual(updates, 3)
    }

    func testCollectionProgressOnlyAddsLiveEpisodeOnce() {
        var current = DownloadTask(id: "one", url: "https://example.org/a", title: "A", status: .downloading)
        current.progress = 20
        let done = DownloadTask(id: "two", url: "https://example.org/b", title: "B", status: .completed)
        let summary = CollectionProgressSummary([current, done])
        XCTAssertEqual(summary.progress(live: 10), 60)
        XCTAssertEqual(summary.progress(live: 70), 85)
        XCTAssertEqual(CollectionProgressSummary([]).progress(live: 70), 0)
    }

    func testFilteredSelectionCountsVisibleCardsAndOnlySavesCompletedMedia() {
        var done = DownloadTask(id: "1", url: "https://example.org/a", title: "A", status: .completed)
        done.localFilePath = "/a.mp4"
        let pending = DownloadTask(id: "2", url: "https://example.org/b", title: "B")
        let group = TaskDisplayItem.collection(collectionId: "g", collectionTitle: "G", tasks: [done, pending])
        let hidden = TaskDisplayItem.single(task: pending)
        let selection = TaskBatchSelection(items: [group], ids: [group.id, hidden.id])
        XCTAssertEqual(selection.count, 1)
        XCTAssertEqual(selection.tasks.map(\.id), ["1", "2"])
        XCTAssertTrue(selection.canSave)
        XCTAssertEqual(selection.savableTasks.map(\.id), ["1"])
        XCTAssertFalse(TaskBatchSelection(items: [hidden], ids: [hidden.id]).canSave)
    }

    @MainActor func testTaskSnapshotGroupsOnlyOncePerRevision() {
        let cache = TaskDisplaySnapshotCache()
        var reads = 0
        func rows() -> [DownloadTask] {
            reads += 1
            return [DownloadTask(id: "one", url: "https://example.org/one", title: "One", status: .downloading)]
        }
        for _ in 0..<20 {
            XCTAssertEqual(cache.value(revision: 0, tasks: rows()).activeItems.count, 1)
        }
        XCTAssertEqual(reads, 1)
        XCTAssertTrue(cache.value(revision: 1, tasks: []).allItems.isEmpty)
        XCTAssertEqual(cache.value(revision: 2, tasks: rows()).activeItems.count, 1)
        XCTAssertEqual(reads, 2)
    }

    @MainActor func testBatchPausePreservesOrderProgressAndUnrelatedRows() {
        let rows = (0..<1_000).map { index in
            DownloadTask(id: "\(index)", url: "https://example.org/\(index)", title: "Test",
                         status: index == 0 ? .completed : .downloading, progress: 42,
                         speed: "1 MB/s", eta: "5s", collectionId: index < 900 ? "one" : "two")
        }
        let paused = DownloadManager.queueChange(rows, to: .paused) {
            $0.collectionId == "one" && $0.status == .downloading
        }
        XCTAssertEqual(paused.ids.count, 899)
        XCTAssertEqual(paused.rows.map(\.id), rows.map(\.id))
        XCTAssertEqual(paused.rows[0].status, .completed)
        XCTAssertEqual(paused.rows[1].status, .paused)
        XCTAssertEqual(paused.rows[1].progress, 42)
        XCTAssertTrue(paused.rows[1].eta.isEmpty)
        XCTAssertTrue(paused.rows[1].speed.isEmpty)
        XCTAssertEqual(paused.rows[900].status, .downloading)
        XCTAssertEqual(paused.rows[900].speed, "1 MB/s")
        let resumed = DownloadManager.queueChange(paused.rows, to: .pending) { $0.status == .paused }
        XCTAssertEqual(resumed.ids, paused.ids)
        XCTAssertEqual(resumed.rows[1].status, .pending)
    }

    func testLocalGifImportSkipsDuplicateAndActiveFilesWithoutChangingSource() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let source = folder.appendingPathComponent("input.mov")
        let active = folder.appendingPathComponent("active.mov")
        let data = Data([0, 1, 2, 3])
        try data.write(to: source)
        try data.write(to: active)
        let copies = folder.appendingPathComponent("copies")
        let rows = DownloadManager.copyGifSources([source, source, active], to: copies,
                                                   excluding: ["active"], fallback: "GIF")
        XCTAssertEqual(rows.count, 1)
        let first = try XCTUnwrap(rows.first)
        let output = try XCTUnwrap(URL(string: first.url))
        XCTAssertNotEqual(output, source)
        XCTAssertEqual(first.downloadType, .gif)
        XCTAssertEqual(try Data(contentsOf: output), data)
        XCTAssertEqual(try Data(contentsOf: source), data)
    }

    @MainActor func testBatchStartupSaveAndClearCannotRaceRestoration() async throws {
        let file = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: file) }
        let draft = "https://example.com/old"
        let saved = BatchDownloads(file: file)
        saved.draft = draft
        await saved.prepare()
        await saved.save().value

        let backgrounded = BatchDownloads(file: file)
        backgrounded.cancel()
        await backgrounded.save().value
        XCTAssertFalse(backgrounded.restoring)
        XCTAssertEqual(backgrounded.rows.first?.url, draft)
        let edited = BatchDownloads(file: file)
        edited.draft = "https://example.com/new"
        await edited.waitUntilLoaded()
        XCTAssertEqual(edited.draft, "https://example.com/new")
        XCTAssertEqual(edited.rows.first?.url, draft)

        let cleared = BatchDownloads(file: file)
        cleared.clear()
        await cleared.save().value
        let reopened = BatchDownloads(file: file)
        await reopened.waitUntilLoaded()
        XCTAssertTrue(reopened.rows.isEmpty)
        XCTAssertEqual(reopened.draft, "")
    }

    @MainActor func testCancelledBatchCannotWriteIntoClearedRows()async throws {
        let file=FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString+".json")
        defer{try? FileManager.default.removeItem(at:file)}
        let batch=BatchDownloads(file:file);batch.draft="https://example.com/a.mp4"
        var pending:CheckedContinuation<CapturedTarget,Error>?
        batch.start(manager:DownloadManager(),capture:{_ in try await withCheckedThrowingContinuation{pending=$0}})
        for _ in 0..<200 {
            if pending != nil { break }
            try await Task.sleep(nanoseconds: 5_000_000)
        }
        guard let pending=pending else{batch.cancel();XCTFail("batch did not start");return}
        batch.cancel();batch.clear();pending.resume(throwing:URLError(.cancelled))
        for _ in 0..<5{await Task.yield()}
        XCTAssertTrue(batch.rows.isEmpty);XCTAssertFalse(batch.running)
        await batch.save().value
        let reopened = BatchDownloads(file: file)
        await reopened.waitUntilLoaded()
        XCTAssertTrue(reopened.rows.isEmpty)
    }

    @MainActor func testOversizedDraftCannotStartPreviousRows() async throws {
        let file = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: file) }
        let batch = BatchDownloads(file: file)
        batch.draft = "https://example.org/old"
        await batch.prepare()
        XCTAssertEqual(batch.rows.count, 1)
        batch.draft = (0..<150).map { "https://example.org/\($0)" }.joined(separator: " ")
        XCTAssertEqual(BatchInput.links(batch.draft).count, 101)
        batch.start(manager: DownloadManager(), capture: { _ in
            XCTFail("The previous draft was submitted")
            throw CancellationError()
        })
        for _ in 0..<200 {
            if !batch.running { break }
            try await Task.sleep(nanoseconds: 5_000_000)
        }
        XCTAssertFalse(batch.running)
        XCTAssertTrue(batch.notice.contains("100"))
        XCTAssertEqual(batch.rows.first?.state, "等待")
        await batch.save().value
    }

    @MainActor func testImageRetentionIncludesArchiveAfterLargeGallery() async {
        let now = ParsedResultRetention.nowMs()
        let url = "https://example.com/gallery"
        let rows = (0..<2000).map { PostImageResource(id: String($0), url: "\(url)/\($0).jpg") }
        var post = ImagePost(url: url, platform: "test", contentId: "gallery", title: "", resources: rows)
        post.frameArchive = "\(url).zip?expires=\(now + 120_000)"
        let entry = await ParsedResultRetention.builder.images(post, input: url, scope: "account")
        XCTAssertEqual(entry.expiresAtMs, now + 90_000)
        XCTAssertTrue(entry.isValid(for: url, scope: "account", nowMs: now))
        XCTAssertFalse(entry.isValid(for: url, scope: "changed", nowMs: now))
    }

    @MainActor func testHomePreviewTracksDraftAndEnforcesImportLimits() async throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let batch = BatchDownloads(file: folder.appendingPathComponent("batch.json"))
        let text = folder.appendingPathComponent("links.txt")
        try "av123\nav456\nav123".write(to: text, atomically: true, encoding: .utf16)
        batch.draft = try await batch.readDraftText(from: text)
        let preview = await batch.preview(batch.draft)
        XCTAssertEqual(preview.links.count, 2)
        let accepted = await batch.prepare(preview: preview)
        XCTAssertTrue(accepted)
        XCTAssertEqual(batch.rows.map(\.url), preview.links)

        batch.draft = "https://example.com/edited"
        let changed = await batch.prepare(preview: preview)
        XCTAssertTrue(changed)
        XCTAssertEqual(batch.rows.map(\.url), [batch.draft])

        batch.draft = (1...102).map { "https://example.com/\($0)" }.joined(separator: "\n")
        let overflow = await batch.preview(batch.draft)
        XCTAssertEqual(overflow.links.count, 101)
        let rejected = await batch.prepare(preview: overflow)
        XCTAssertFalse(rejected)
        XCTAssertEqual(batch.rows.map(\.url), ["https://example.com/edited"])
        try Data(repeating: 65, count: 1_048_577).write(to: text)
        do {
            _ = try await batch.readDraftText(from: text)
            XCTFail("Oversized TXT accepted")
        } catch {
            XCTAssertTrue(error.localizedDescription.contains("BATCH_LIMIT"))
        }
        await batch.save().value
    }

    @MainActor func testBatchImportAndDeferredSaveCannotUndoClear() async throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let file = folder.appendingPathComponent("batch.json")
        let txt = folder.appendingPathComponent("input.txt")
        let batch = BatchDownloads(file: file)
        try "https://example.org/first".write(to: txt, atomically: true, encoding: .utf16)
        batch.importText(from: txt) { XCTFail("Cancelled import modified the draft") }
        batch.cancel()
        batch.clear()
        batch.draft = "unsaved"
        let stale = batch.save(debounce: true)
        batch.clear()
        await batch.save().value
        await stale.value
        let reopened = BatchDownloads(file: file)
        await reopened.waitUntilLoaded()
        XCTAssertEqual(reopened.draft, "")
        batch.importText(from: txt) {}
        for _ in 0..<200 {
            if !batch.running { break }
            try await Task.sleep(nanoseconds: 5_000_000)
        }
        XCTAssertEqual(batch.rows.map(\.url), ["https://example.org/first"])
        await batch.save().value
    }
    func testSkipsBrokenAuthoritiesAndUnescapesJSONSlashes() {
        let link = "https://cdn.example/a/b?url=https://video.example/a%2Fb&sig=a+b%3D"
        let text = "https:///bad https://[ https://a.example:99999/foo " + link.replacingOccurrences(of: "/", with: "\\/")
        XCTAssertEqual(UrlSniffer.extractFirstUrl(from: text), link)
        XCTAssertEqual(BatchInput.links(text + "\u{00a0}" + link), [link])
        XCTAssertNil(UrlSniffer.extractFirstUrl(from: "https://] https://?q=1"))
        XCTAssertNil(UrlSniffer.extractFirstUrl(from: "https:///bad"))
    }

    func testMixedShareDelimitersKeepBalancedQuery() {
        let link = "https://cdn.example/a(b)?ids=[1,2]"
        XCTAssertEqual(UrlSniffer.extractFirstUrl(from: link), link)
        XCTAssertEqual(BatchInput.links("[(" + link + ")],"), [link])
        XCTAssertEqual(UrlSniffer.extractFirstUrl(from: "([https://cdn.example/x])"), "https://cdn.example/x")
    }

    func testAdjacentSharesPreserveSignedQueryAndMixedCaseIds() {
        let first = "https://example.org/share?url=https://cdn.example/a(b)?token=a%3Db+c"
        let second = "https://b23.tv/demo"
        let text = "复制「" + first + second + "」，打开 AV123 av123"
        XCTAssertEqual(UrlSniffer.extractFirstUrl(from: text), first)
        XCTAssertEqual(BatchInput.links(text), [first, second, "https://www.bilibili.com/video/av123"])
        XCTAssertEqual(UrlSniffer.extractFirstUrl(from: "(https://cdn.example/a(b))"), "https://cdn.example/a(b)")
    }

    func testXhsRelativeTargetKeepsSignatureAndRejectsForeignDomains() {
        let login = "https://www.xiaohongshu.com/login?redirectPath="
        let wrapped = login + "%2Fexplore%2Fabc%3Fxsec_token%3Da%253Db+c"
        let foreign = login + "https%3A%2F%2Fexample.org%2Fexplore%2Fabc"
        XCTAssertEqual(UrlSniffer.extractFirstUrl(from: wrapped), "https://www.xiaohongshu.com/explore/abc?xsec_token=a%3Db+c")
        XCTAssertEqual(UrlSniffer.extractFirstUrl(from: foreign), foreign)
    }

    func testOnlyMediaPathsAndActualCdnHostsAreDirect() {
        for value in ["https://example.org/watch?file=movie.mp4", "https://video.twimg.com.example.org/page",
                      "file:///clip.webm", "https://example.org/view#foo.m3u8"] {
            XCTAssertFalse(UrlSniffer.isDirectMediaUrl(urlString: value))
            XCTAssertFalse(UrlSniffer.isM3u8Url(urlString: value))
        }
        XCTAssertTrue(UrlSniffer.isDirectMediaUrl(urlString: "https://cdn.example/clip.WEBM#t=3"))
        XCTAssertTrue(UrlSniffer.isM3u8Url(urlString: "https://cdn.example/clip.m3u8#t=3"))
        XCTAssertEqual(OmniPlatform.identifier("https://www.tiktok.com/@user/photo/12345"), "12345")
        XCTAssertTrue(OmniPlatform.identifier("https://www.tiktok.com/?next=/video/12345").isEmpty)
    }

    func testArchiveIdsAndPartBounds() throws {
        let url = "https://www.bilibili.com/video/BV1xx411c7mD"
        XCTAssertEqual(try BilibiliExtractor.requestedPage(url + "?page=2", count: 2), 2)
        for number in ["", "0", "-1", "3", "2a"] {
            XCTAssertThrowsError(try BilibiliExtractor.requestedPage(url + "?p=" + number, count: 2))
        }
        XCTAssertNil(BilibiliExtractor.shared.extractBvid(from: "https://www.bilibili.com/foo?codec=av01"))
        XCTAssertEqual(BilibiliExtractor.shared.extractBvid(from: "https://www.bilibili.com/foo?aid=123"), "av123")
        XCTAssertEqual(BilibiliExtractor.shared.extractAuid(from: "https://m.bilibili.com/audio/au4516013"), "4516013")
        XCTAssertEqual(BilibiliExtractor.shared.extractAuid(from: "https://www.bilibili.com/audio/detail?sid=4516013"), "4516013")
        XCTAssertNil(BilibiliExtractor.shared.extractAuid(from: "https://example.com/audio/au4516013"))
    }

    func testSharingTextDeduplicatesAndKeepsSignedURL() {
        XCTAssertEqual(BatchInput.links("分享 https://example.com/a.mp4?a=b%2Fc， https://example.com/a.mp4?a=b%2Fc BV1xx411c7mD"),["https://example.com/a.mp4?a=b%2Fc","https://www.bilibili.com/video/BV1xx411c7mD"])
        XCTAssertTrue(BatchInput.links("javascript:alert(1)").isEmpty)
    }
    func testReleaseVersionRejectsDraftNamesAndComparesNumerically() {
        XCTAssertTrue(ReleaseVersion.newer("v1.7.100",than:"1.7.61"))
        XCTAssertFalse(ReleaseVersion.newer("v1.7.61-beta",than:"1.7.60"))
        XCTAssertFalse(ReleaseVersion.newer("1.7.61",than:"1.7.61"))
        XCTAssertFalse(ReleaseVersion.newer("1.7.9",than:"1.7.61"))
    }
    func testWeiboVerifiesIdentityAndPreservesActualDimensions()throws {
        let url="https://weibo.com/7827771738/N4xlMvjhI"
        let item:[String:Any]=["idstr":"4910815147462302","mblogid":"N4xlMvjhI","text_raw":"fixture","page_info":["media_info":["playback_list":[["play_info":["url":"https://example.com/a.mp4","width":1920,"height":1080]]]]]]
        let json=try WeiboExtractor.parse(item,url:url)
        let value=try XCTUnwrap(NativeMediaParser.parse(json,url:url).0)
        XCTAssertEqual(value.availableVideoFormats.first?.height,1080)
        XCTAssertThrowsError(try WeiboExtractor.parse(item,url:"https://m.weibo.cn/status/9999999999"))
        XCTAssertEqual(OmniPlatform.detect("https://weibo.com.evil.invalid/1/2"),"通用媒体")
        var mixed=item
        mixed["mix_media_info"]=["items":[["type":"video","data":["media_info":["stream_url":"https://example.com/a.mp4"]]]]]
        XCTAssertEqual((try WeiboExtractor.parse(mixed,url:url)["media"] as? [[String:Any]])?.count,1)
        XCTAssertThrowsError(try WeiboExtractor.parse([:],url:url)){XCTAssertTrue($0.localizedDescription.contains("MEDIA_UNCONFIRMED"))}
    }
    func testXRetryIsBoundedAndMismatchNeverRetries()async throws {
        let id="2124444023373074488";var count=0
        let item=try await XPublicResponse.confirmed(id:id){_ in count+=1;if count==1{throw URLError(.networkConnectionLost)};return ["id_str":id]}
        XCTAssertEqual(item["id_str"] as? String,id);XCTAssertEqual(count,2)
        count=0
        do{_ = try await XPublicResponse.confirmed(id:id){_ in count+=1;return ["id_str":"9999999999999"]};XCTFail("mismatch accepted")}catch{XCTAssertTrue(error.localizedDescription.contains("MEDIA_ID_MISMATCH"))}
        XCTAssertEqual(count,1)
        count=0
        do{_ = try await XPublicResponse.confirmed(id:id){_ in count+=1;throw URLError(.serverCertificateUntrusted)};XCTFail("certificate accepted")}catch{}
        XCTAssertEqual(count,1)
    }
    func testXIdentityNeverRoundsSnowflakeOrAcceptsQuotedTweet()throws {
        let json=try JSONSerialization.jsonObject(with:Data(#"{"id_str":null,"id":2124444023373074488}"#.utf8)) as! [String:Any]
        XCTAssertEqual(XPublicResponse.identity(json),"2124444023373074488")
        XCTAssertEqual(XPublicResponse.identity(["id":2.1244440233730744e18]),"")
        XCTAssertEqual(XPublicResponse.identity(["quoted_tweet":["id_str":"2124444023373074488"]]),"")
        XCTAssertFalse(XPublicResponse.retryable(URLError(.cancelled)))
        let eof=NSError(domain:NSURLErrorDomain,code:NSURLErrorSecureConnectionFailed,userInfo:["_kCFStreamErrorCodeKey":-9806])
        XCTAssertTrue(XPublicResponse.retryable(eof))
        XCTAssertFalse(XPublicResponse.retryable(URLError(.serverCertificateUntrusted)))
    }
    @MainActor func testBilibiliBatchResolvesEachPartWithinSavedQualityLimit() throws {
        let file = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString + ".json")
        let batch = BatchDownloads(file: file)
        let url = "https://www.bilibili.com/video/BV1xx411c7mD?p="
        let first = VideoMetadata(url: url + "1", title: "P1", siteName: "哔哩哔哩",
                                  mediaId: "BV1xx411c7mD.11", expectedDurationMs: 10000)
        let hd = FormatOption(formatId: "bili:hd", resolutionLabel: "720p", width: 1280, height: 720)
        var current = VideoMetadata(url: url + "2", title: "P2", siteName: "哔哩哔哩",
                                    availableVideoFormats: [hd], mediaId: "BV1xx411c7mD.22", expectedDurationMs: 20000)
        current.multiMediaList = [first, current]
        batch.maxHeight = 720
        let tasks = try batch.makeTasks(.video(current), group: "group")
        XCTAssertEqual(tasks.map(\.url), [first.url, current.url])
        XCTAssertEqual(tasks.first?.mediaId, first.mediaId)
        XCTAssertEqual(tasks.first?.expectedDurationMs, 10000)
        XCTAssertNil(tasks.first?.selectedVideoFormatId)
        XCTAssertEqual(tasks.last?.selectedVideoFormatId, hd.formatId)
        let saved = try JSONEncoder().encode(XCTUnwrap(tasks.first))
        let restored = try JSONDecoder().decode(DownloadTask.self, from: saved)
        XCTAssertEqual(restored.maximumShortEdge, 720)
        XCTAssertTrue(MediaQuality.meets(hd, restored))
        XCTAssertTrue(MediaQuality.meets(FormatOption(formatId: "sd", resolutionLabel: "480p", width: 480, height: 854), restored))
        XCTAssertFalse(MediaQuality.meets(FormatOption(formatId: "full", resolutionLabel: "1080p", width: 1920, height: 1080), restored))
        XCTAssertFalse(MediaQuality.meets(FormatOption(formatId: "unknown", resolutionLabel: "?"), restored))
        batch.allEpisodes = false
        XCTAssertEqual(try batch.makeTasks(.video(current), group: "single").map(\.url), [current.url])
    }

    @MainActor func testBatchImagesAndQualityUseExistingTaskModel() async throws {
        let file=FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString+".json")
        defer{try? FileManager.default.removeItem(at:file)}
        let batch=BatchDownloads(file:file)
        batch.draft = "https://example.com/a.mp4"
        await batch.prepare()
        await batch.save().value
        let reopened = BatchDownloads(file: file)
        await reopened.waitUntilLoaded()
        XCTAssertEqual(reopened.rows.count, 1)
        let post=ImagePost(url:"https://m.weibo.cn/status/123456789",platform:"微博",contentId:"123456789",title:"photos",resources:[PostImageResource(id:"1",url:"https://example.com/a.jpg")])
        let tasks=try batch.makeTasks(.images(post),group:"group")
        XCTAssertEqual(tasks[0].downloadType,.imageZip);XCTAssertEqual(tasks[0].selectedImageIds,["1"])
        batch.mode = .audioOnly
        XCTAssertThrowsError(try batch.makeTasks(.images(post),group:"group"))
        batch.mode = .videoWithAudio;batch.maxHeight=720
        let value=VideoMetadata(url:"https://example.com/a.mp4",title:"fixture",availableVideoFormats:[FormatOption(formatId:"1080",resolutionLabel:"1080p",width:1920,height:1080),FormatOption(formatId:"720",resolutionLabel:"720p",width:1280,height:720)])
        XCTAssertEqual(try batch.makeTasks(.video(value),group:"group")[0].selectedVideoFormatId,"720")
        let unknown=VideoMetadata(url:value.url,title:"unknown",availableVideoFormats:[FormatOption(formatId:"unknown",resolutionLabel:"unknown",height:1080)])
        XCTAssertThrowsError(try batch.makeTasks(.video(unknown),group:"group"))
        let covered=DownloadManager.includingCovers([DownloadTask(url:"https://example.com/a.mp4",title:"fixture",saveCover:true)])
        XCTAssertEqual(covered.count,2);XCTAssertEqual(covered[1].downloadType,.cover)
        XCTAssertEqual(covered[0].saveCover,false)
        XCTAssertEqual(DownloadManager.includingCovers(covered).count,2)
    }
    func testGalleryPositionsKeepResourceIdentityAndClampTheOpeningPage() {
        let resources = (0..<1000).map { PostImageResource(id: "img\($0)", url: "https://example.com/\($0)") }
        let items = IndexedPostImages(resources: resources)
        XCTAssertEqual(items[728].offset, 728)
        XCTAssertEqual(items[728].element.id, "img728")
        XCTAssertEqual(items.clampedIndex(728), 728)
        XCTAssertEqual(items.clampedIndex(-1), 0)
        XCTAssertEqual(items.clampedIndex(1000), 999)
        XCTAssertEqual(IndexedPostImages(resources: []).clampedIndex(5), 0)
    }

    @MainActor func testTaskListCountsCollectionsIndependentlyAcrossTabs() {
        let url = "https://example.com/file"
        let second = DownloadTask(id: "2", url: url, title: "second", collectionId: "c", episodeIndex: 2)
        let first = DownloadTask(id: "1", url: url, title: "first", collectionId: "c", episodeIndex: 1)
        var done = DownloadTask(id: "3", url: url, title: "done", collectionId: "c", episodeIndex: 3)
        done.status = .completed
        let single = DownloadTask(id: "s", url: url, title: "single", collectionId: "")
        let rows = [second, single, done, first]
        let active = DownloadManager.taskList(rows, completed: false)
        let finished = DownloadManager.taskList(rows, completed: true)
        XCTAssertEqual(active.items.map(\.id), ["col_c", "single_s"])
        XCTAssertEqual(finished.items.map(\.id), ["col_c"])
        XCTAssertEqual(finished.otherCount, active.items.count)
        XCTAssertEqual(active.otherCount, finished.items.count)
        guard let head = active.items.first, case let .collection(_, title, episodes) = head else { return XCTFail("Missing group") }
        XCTAssertEqual(title, "second")
        XCTAssertEqual(episodes.map(\.id), ["1", "2"])
    }

    @MainActor func testPendingInsertionsKeepLastDuplicateAndExistingProgress() {
        let url = "https://example.com/video"
        var existing = DownloadTask(id: "existing", url: url, title: "active")
        existing.status = .downloading
        existing.progress = 42
        let first = DownloadTask(id: "a", url: url, title: "old")
        let second = DownloadTask(id: "b", url: url, title: "with cover", saveCover: true)
        var last = DownloadTask(id: "a", url: url, title: "new")
        last.status = .failed
        let result = DownloadManager.pendingInsertions([first, existing, second, last], existing: [existing])
        XCTAssertEqual(result.map(\.id), ["b", "b-cover", "a"])
        XCTAssertEqual(result.last?.title, "new")
        XCTAssertTrue(result.allSatisfy { $0.status == .pending })
        XCTAssertTrue(DownloadManager.pendingInsertions(result, existing: result).isEmpty)
    }

    func testIOSOneZeroAccentAndDuplicatePolicy()throws {
        XCTAssertEqual(AccentPalette.normalize(nil),"system")
        XCTAssertEqual(AccentPalette.normalize("ff00aabb"),"#00AABB")
        XCTAssertEqual(AccentPalette.normalize("bad-hex"),"system")
        XCTAssertTrue(AccentPalette.isValidHexInput("#3B5BDB"))
        XCTAssertFalse(AccentPalette.isValidHexInput("#12345"))
        XCTAssertEqual(DuplicateFilePolicy.fromKey("skip"),.skip)
        XCTAssertEqual(DuplicateFilePolicy.fromKey("OVERWRITE"),.overwrite)
        XCTAssertEqual(DuplicateFilePolicy.fromKey(nil),.rename)

        let dir=FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString,isDirectory:true)
        try FileManager.default.createDirectory(at:dir,withIntermediateDirectories:true)
        defer{try? FileManager.default.removeItem(at:dir)}
        let first=DuplicateFilePolicy.uniqueURL(in:dir,baseName:"clip",ext:"mp4")
        XCTAssertEqual(first.lastPathComponent,"clip.mp4")
        try Data("x".utf8).write(to:first)
        let second=DuplicateFilePolicy.uniqueURL(in:dir,baseName:"clip",ext:"mp4")
        XCTAssertEqual(second.lastPathComponent,"clip_1.mp4")
    }
    func testIOSOneZeroDownloadRuleEngineAndRetention()throws {
        let json=#"{"id":"bili_hevc","name":"B站HEVC","enabled":true,"priority":200,"match":{"platforms":["哔哩哔哩"],"domains":["bilibili.com"]},"download":{"mode":"VIDEO_WITH_AUDIO","saveCover":true},"quality":{"strategy":"max_height","resolution":1080,"codec":"HEVC","container":"mkv"},"files":{"duplicatePolicy":"skip"},"execution":{"action":"confirm"}}"#
        let parsed=try DownloadRuleEngine.parseImportedJSON(json)
        XCTAssertEqual(parsed.count,1)
        XCTAssertEqual(parsed[0].quality.codec,"hev1")
        XCTAssertEqual(parsed[0].quality.container,"mkv")

        var disabled=parsed[0];disabled.enabled=false
        let f1080avc=FormatOption(formatId:"avc",resolutionLabel:"1080p",width:1920,height:1080,vcodec:"avc1.640028")
        let f1080hevc=FormatOption(formatId:"hevc",resolutionLabel:"1080p",width:1920,height:1080,vcodec:"hev1.1.6.L120")
        let f4k=FormatOption(formatId:"4k",resolutionLabel:"4K",width:3840,height:2160,vcodec:"hev1",dynamicRange:"HDR")
        let meta=VideoMetadata(url:"https://www.bilibili.com/video/BV1xx411c7mD",title:"demo",siteName:"哔哩哔哩",availableVideoFormats:[f4k,f1080avc,f1080hevc])

        XCTAssertNil(DownloadRuleEngine.plan(for:meta,rules:[disabled],rulesEnabled:true,activeRuleId:"auto"))
        let plan=try XCTUnwrap(DownloadRuleEngine.plan(for:meta,rules:parsed,rulesEnabled:true,activeRuleId:"auto"))
        XCTAssertEqual(plan.selectedFormat?.formatId,"hevc")
        XCTAssertEqual(plan.container,.mkv)
        XCTAssertEqual(plan.duplicatePolicy,.skip)
        XCTAssertTrue(plan.saveCover)
        XCTAssertTrue(DownloadRuleEngine.summaryTags(parsed[0]).contains("HEVC"))

        // 保留策略与提前过期计算
        let nowMs:Int64=1_750_000_000_000
        let expiringMeta=VideoMetadata(url:meta.url,title:"exp",siteName:"哔哩哔哩",availableVideoFormats:[FormatOption(formatId:"1",resolutionLabel:"1080p",sourceUrl:"https://example.com/v.mp4?expires=1750000100")])
        let entry=ParsedResultRetention.makeVideoEntry(expiringMeta,inputURL:"分享 \(meta.url)",scope:"s1",nowMs:nowMs)
        XCTAssertTrue(entry.isValid(for:meta.url,scope:"s1",nowMs:nowMs+50_000))
        XCTAssertFalse(entry.isValid(for:meta.url,scope:"s1",nowMs:nowMs+75_000))
        XCTAssertFalse(entry.isValid(for:"https://example.com/other",scope:"s1",nowMs:nowMs))
    }
    func testIOSOneZeroPreviewPolicyBadgesAndPlatformOrder() {
        XCTAssertEqual(ImagePreviewPolicy.thumbnailURL(for:"https://pbs.twimg.com/media/ABC.jpg?format=jpg&name=orig"),"https://pbs.twimg.com/media/ABC.jpg?format=jpg&name=small")
        XCTAssertEqual(ImagePreviewPolicy.thumbnailURL(for:"https://wx1.sinaimg.cn/large/abc.jpg"),"https://wx1.sinaimg.cn/mw690/abc.jpg")
        XCTAssertEqual(ImagePreviewPolicy.thumbnailURL(for:"https://i.pinimg.com/originals/aa/bb.jpg"),"https://i.pinimg.com/564x/aa/bb.jpg")
        XCTAssertEqual(ImagePreviewPolicy.thumbnailURL(for:"https://i0.hdslb.com/bfs/abc.png"),"https://i0.hdslb.com/bfs/abc.png@640w_640h_0e.webp")

        let hdr4k=FormatOption(formatId:"120-hdr",resolutionLabel:"4K HDR",width:3840,height:2160,fps:120,vcodec:"av01.0.12M.10",dynamicRange:"HDR10+")
        let badges=FormatSpecBadges.premiumBadges(for:hdr4k)
        XCTAssertTrue(badges.contains("4K"))
        XCTAssertTrue(badges.contains("HDR10+"))
        XCTAssertTrue(badges.contains("120FPS"))
        XCTAssertEqual(FormatSpecBadges.audioPremiumBadges(for:.flac),["Hi-Res"])
        XCTAssertEqual(OmniPlatform.all.count,22)
        XCTAssertEqual(Array(OmniPlatform.all.prefix(5)),["YouTube","TikTok","Instagram","X (Twitter)","Facebook"])
        XCTAssertEqual(OmniPlatform.all.last,"小黑盒")
    }
}
