import XCTest
import UIKit
import ImageIO
@testable import OmniDownloader

final class NativeMediaTests:XCTestCase {
    func testBilibiliPartsPreferTheOfficialArchiveCover(){
        let official="https://i2.hdslb.com/bfs/archive/cover.jpg"
        for part in ["part1","part2"]{
            XCTAssertEqual(BilibiliExtractor.coverURL(archive:official,firstFrame:"https://i2.hdslb.com/bfs/storyff/\(part).jpg"),official)
        }
        XCTAssertEqual(BilibiliExtractor.coverURL(archive:"//i2.hdslb.com/bfs/archive/cover.jpg"),official)
        XCTAssertEqual(BilibiliExtractor.coverURL(archive:"",firstFrame:"//i2.hdslb.com/bfs/storyff/frame.jpg"),"https://i2.hdslb.com/bfs/storyff/frame.jpg")
        XCTAssertEqual(BilibiliExtractor.coverURL(archive:"   ",firstFrame:official),official)
    }
    func testExplicitCoverDoesNotRequireVideoMetadata()async throws{
        let source="https://example.com/cover.png"
        let task=DownloadTask(url:"https://example.invalid/watch",title:"cover",thumbnailUrl:source,downloadType:.cover)
        var calls=0
        let selected=try await NativeMediaPipeline.coverSource(task,metadata:{calls+=1;throw URLError(.unsupportedURL)})
        XCTAssertEqual(selected,source);XCTAssertEqual(calls,0)
    }
    func testMissingCoverCanResolveVideoMetadata()async throws{
        let source="https://example.com/cover.png"
        let task=DownloadTask(url:"https://example.com/watch",title:"cover",downloadType:.cover)
        var calls=0
        let selected=try await NativeMediaPipeline.coverSource(task,metadata:{calls+=1;return VideoMetadata(url:task.url,title:task.title,thumbnailUrl:source)})
        XCTAssertEqual(selected,source);XCTAssertEqual(calls,1)
    }
    func testCoverCacheChangesWithTheSelectedImageOnlyForCoverTasks(){
        var first=DownloadTask(url:"https://example.com/watch",title:"cover",thumbnailUrl:"https://example.com/first.png",downloadType:.cover)
        var second=first;second.thumbnailUrl="https://example.com/second.png"
        XCTAssertNotEqual(NativeMediaPipeline.cacheSignature(first),NativeMediaPipeline.cacheSignature(second))
        first.downloadType = .videoWithAudio;second.downloadType = .videoWithAudio
        XCTAssertEqual(NativeMediaPipeline.cacheSignature(first),NativeMediaPipeline.cacheSignature(second))
    }
    @MainActor func testStandaloneCoverTransfersTheSelectedImageWithoutParsingVideo()async throws{
        let bytes=try XCTUnwrap(Data(base64Encoded:"iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAIAAAASFvFNAAAAFElEQVR4nGOUKLjAAAZMEIqBgQEAF7QBXEkkNT8AAAAASUVORK5CYII="))
        let server=try LocalMediaServer(bytes);try await server.start();defer{server.stop()}
        let task=DownloadTask(url:"https://example.invalid/watch/cover",title:"Standalone cover fixture",thumbnailUrl:server.url,downloadType:.cover)
        let work=NativeMediaPipeline.workRoot.appendingPathComponent(task.id,isDirectory:true)
        defer{try? FileManager.default.removeItem(at:work)}
        let output=try await NativeMediaPipeline.execute(task,progress:{_,_ in})
        defer{try? FileManager.default.removeItem(at:output)}
        XCTAssertEqual(output.pathExtension,"png");XCTAssertEqual(try Data(contentsOf:output),bytes)
        let image=try XCTUnwrap(CGImageSourceCreateWithURL(output as CFURL,nil))
        XCTAssertEqual(CGImageSourceGetCount(image),1)
    }
    func testSharedLinkKeepsPortExtensionAndSignedQuery(){
        let link="http://127.0.0.1:12345/fixture.mp4?token=a.b%2Fc&part=1"
        XCTAssertEqual(UrlSniffer.extractFirstUrl(from:"分享视频 "+link+" 复制后打开"),link)
    }
    func testStrictTargetAndUnknownDimensions()throws{
        let url="https://www.douyin.com/video/1234567890123456789"
        let media:[String:Any]=["mediaId":"1234567890123456789","formats":[["url":"https://example.com/source.mp4"]]]
        XCTAssertThrowsError(try NativeMediaParser.parse(["contentId":"999","media":[media]],url:url))
        let value=try XCTUnwrap(NativeMediaParser.parse(["contentId":"1234567890123456789","media":[media]],url:url).0)
        XCTAssertEqual(value.availableVideoFormats[0].width,0)
        XCTAssertEqual(value.availableVideoFormats[0].height,0)
        XCTAssertTrue(value.availableVideoFormats[0].resolutionLabel.contains("未知"))
    }
    func testMultiVideoKeepsActualMediaIdentity()throws{
        let url="https://x.com/example/status/1234567890123456789"
        let rows:[[String:Any]]=["111","222"].map{["mediaId":$0,"formats":[["url":"https://video.twimg.com/ext_tw_video/\($0)/source.mp4","width":1920,"height":1080]] ]}
        let value=try XCTUnwrap(NativeMediaParser.parse(["contentId":"1234567890123456789","media":rows],url:url).0)
        XCTAssertEqual(value.multiMediaList.map{$0.mediaId},["111","222"])
    }
    func testQualityKeepsHDRAndFrameRate(){
        let low=FormatOption(formatId:"720",resolutionLabel:"720p",width:1280,height:720,fps:60)
        let high=FormatOption(formatId:"4k",resolutionLabel:"4K",width:3840,height:2160,fps:30,vcodec:"hvc1",dynamicRange:"HDR10")
        XCTAssertEqual(MediaQuality.sorted([low,high]).map{$0.formatId},["4k","720"])
        XCTAssertEqual(MediaQuality.sorted([high])[0].dynamicRange,"HDR10")
    }
    func testRefreshPreservesFPSHDRAndCodec(){
        let task=DownloadTask(url:"https://example.com/video",title:"HDR",selectedWidth:1920,selectedHeight:1080,selectedFPS:60,selectedDynamicRange:"HDR10",selectedCodec:"hvc1")
        let right=FormatOption(formatId:"right",resolutionLabel:"1080p",width:1920,height:1080,fps:60,vcodec:"hev1",dynamicRange:"HDR10")
        let lower=FormatOption(formatId:"lower",resolutionLabel:"4K",width:3840,height:2160,fps:30,vcodec:"hvc1",dynamicRange:"SDR")
        XCTAssertTrue(MediaQuality.meets(right,task));XCTAssertFalse(MediaQuality.meets(lower,task))
    }
    func testZIPOriginalBytesAndCRC()throws{
        let root=FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at:root,withIntermediateDirectories:true)
        defer{try? FileManager.default.removeItem(at:root)}
        let bytes=Data("original-image-bytes".utf8),file=root.appendingPathComponent("original.png")
        try bytes.write(to:file)
        let archive=root.appendingPathComponent("images.zip")
        try MediaArchive.pack([file],to:archive)
        let output=try MediaArchive.unpackFrames(archive,names:["0001.png"],to:root.appendingPathComponent("unpacked"))
        XCTAssertEqual(try Data(contentsOf:output[0]),bytes)
        XCTAssertEqual(MediaArchive.crc(Data("123456789".utf8)),0xcbf43926)
        XCTAssertThrowsError(try MediaArchive.unpackFrames(archive,names:["../escape.png"],to:root.appendingPathComponent("bad")))
    }
    func testCompressedUgoiraFrames()throws{
        let archive=try XCTUnwrap(Bundle(for:Self.self).url(forResource:"ugoira-deflated",withExtension:"bin"))
        let root=FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer{try? FileManager.default.removeItem(at:root)}
        let frames=try MediaArchive.unpackFrames(archive,names:["0.png","1.png","2.png"],to:root)
        XCTAssertEqual(frames.count,3)
        for frame in frames{XCTAssertNotNil(CGImageSourceCreateWithURL(frame as CFURL,nil))}
    }
    @MainActor func testRealVideoGIFAndAudioCodecs()async throws{
        let root=FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at:root,withIntermediateDirectories:true)
        defer{try? FileManager.default.removeItem(at:root)}
        let source=root.appendingPathComponent("source.mp4")
        try await NativeFFmpeg.run(["-f","lavfi","-i","testsrc2=size=320x180:rate=12","-f","lavfi","-i","sine=frequency=440:sample_rate=44100","-t","1","-c:v","libx264","-pix_fmt","yuv420p","-c:a","aac",source.path])
        let original=try await NativeFFmpeg.probe(source)
        XCTAssertEqual(original.width,320);XCTAssertEqual(original.height,180);XCTAssertTrue(original.audio)
        let gif=root.appendingPathComponent("animation.gif")
        try await NativeFFmpeg.gif(source,output:gif)
        let image=try XCTUnwrap(CGImageSourceCreateWithURL(gif as CFURL,nil))
        XCTAssertGreaterThan(CGImageSourceGetCount(image),1)
        try await NativeFFmpeg.verify(gif,task:DownloadTask(url:"https://example.com/video",title:"GIF",downloadType:.gif))
        for format in [AudioFormat.mp3,.m4a,.flac,.opus]{
            let audio=root.appendingPathComponent("audio."+format.rawValue)
            try await NativeFFmpeg.audio(source,output:audio,format:format)
            let probe=try await NativeFFmpeg.probe(audio);XCTAssertTrue(probe.audio)
        }
        let mute=root.appendingPathComponent("mute.mp4")
        try await NativeFFmpeg.run(["-i",source.path,"-map","0:v:0","-c:v","copy","-an",mute.path])
        let silent=try await NativeFFmpeg.probe(mute);XCTAssertFalse(silent.audio);XCTAssertEqual(silent.width,320)
        let originalBytes=try Data(contentsOf:source)
        let segment=root.appendingPathComponent("segment.ts")
        try await NativeFFmpeg.run(["-i",source.path,"-c","copy","-f","mpegts",segment.path])
        let server=try LocalMediaServer(originalBytes,segment:Data(contentsOf:segment));try await server.start();defer{server.stop()}
        let analyzed=try await MediaResolver.analyze(server.url)
        let confirmed=try await NativeMP4Probe.confirm(analyzed)
        XCTAssertEqual(confirmed.availableVideoFormats[0].width,320)
        XCTAssertEqual(confirmed.availableVideoFormats[0].height,180)
        MediaSources.shared.remember(confirmed)
        let capturedURL=server.url+"?referer=required"
        let capturedFormat=FormatOption(formatId:capturedURL,resolutionLabel:"尺寸未知",sourceUrl:capturedURL)
        let captured=VideoMetadata(url:capturedURL,title:"Confirmed capture",siteName:confirmed.siteName,availableVideoFormats:[capturedFormat])
        MediaSources.shared.remember(captured)
        let captureTask=DownloadTask(url:capturedURL,title:"Confirmed relay capture",downloadType:.gif,selectedVideoFormatId:capturedURL,sourceReferer:"https://relay.example/")
        let capturedGIF=try await NativeMediaPipeline.execute(captureTask,progress:{_,_ in})
        defer{try? FileManager.default.removeItem(at:capturedGIF)}
        XCTAssertGreaterThan(CGImageSourceGetCount(try XCTUnwrap(CGImageSourceCreateWithURL(capturedGIF as CFURL,nil))),1)
        let hlsURL=server.url.replacingOccurrences(of:"fixture.mp4",with:"fixture.m3u8")+"?referer=required"
        let hlsFormat=FormatOption(formatId:hlsURL,resolutionLabel:"HLS",ext:"m3u8",sourceUrl:hlsURL)
        MediaSources.shared.remember(VideoMetadata(url:hlsURL,title:"Relay HLS",siteName:confirmed.siteName,availableVideoFormats:[hlsFormat]))
        let hlsTask=DownloadTask(url:hlsURL,title:"Relay HLS",selectedVideoFormatId:hlsURL,sourceReferer:"https://relay.example/")
        let hlsOutput=try await NativeMediaPipeline.execute(hlsTask,progress:{_,_ in})
        defer{try? FileManager.default.removeItem(at:hlsOutput)}
        let hlsProbe=try await NativeFFmpeg.probe(hlsOutput)
        XCTAssertEqual(hlsProbe.width,320);XCTAssertTrue(hlsProbe.audio)
        let task=DownloadTask(url:server.url,title:"Native pipeline fixture",downloadType:.videoWithAudio,selectedVideoFormatId:confirmed.availableVideoFormats[0].formatId,mediaId:confirmed.mediaId,expectedDurationMs:confirmed.expectedDurationMs,selectedWidth:320,selectedHeight:180)
        UserDefaults.standard.set(Data([255]),forKey:"omni.folderBookmark")
        do{_ = try await NativeMediaPipeline.execute(task,progress:{_,_ in});XCTFail("Invalid export permission must fail")}
        catch{XCTAssertTrue(error.localizedDescription.contains("EXPORT_FAILED"))}
        UserDefaults.standard.removeObject(forKey:"omni.folderBookmark")
        MediaSources.shared.invalidate(confirmed.siteName);server.stop()
        let exported=try await NativeMediaPipeline.execute(task,progress:{_,_ in})
        defer{try? FileManager.default.removeItem(at:exported)}
        XCTAssertEqual(try Data(contentsOf:exported),originalBytes,"Original muxed MP4 must remain byte-identical")
    }

    func testTaskDisplaySnapshotSinglePassBucketingAndSorting() {
        var ep2 = DownloadTask(id: "c-2", url: "https://example.com/2", title: "Ep 2", downloadType: .videoWithAudio, collectionId: "col-1", collectionTitle: "Series", episodeIndex: 2, episodeTotal: 2)
        ep2.status = .completed
        var ep1 = DownloadTask(id: "c-1", url: "https://example.com/1", title: "Ep 1", downloadType: .videoWithAudio, collectionId: "col-1", collectionTitle: "Series", episodeIndex: 1, episodeTotal: 2)
        ep1.status = .downloading
        var doneSingle = DownloadTask(id: "s-done", url: "https://example.com/done", title: "Done", downloadType: .videoWithAudio)
        doneSingle.status = .completed
        var failedSingle = DownloadTask(id: "s-fail", url: "https://example.com/fail", title: "Fail", downloadType: .videoWithAudio)
        failedSingle.status = .failed

        let snapshot = TaskDisplaySnapshot.build(from: [ep2, doneSingle, ep1, failedSingle], revision: 7)
        XCTAssertEqual(snapshot.revision, 7)
        XCTAssertEqual(snapshot.allItems.count, 3)
        XCTAssertEqual(snapshot.activeItems.count, 1)
        XCTAssertEqual(snapshot.completedItems.count, 1)
        XCTAssertEqual(snapshot.failedItems.count, 1)
        XCTAssertTrue(snapshot.hasAnyActive)
        XCTAssertTrue(snapshot.hasAnyResumable)
        XCTAssertEqual(snapshot.completedRecordCount, 2)

        if case .collection(_, _, let eps) = snapshot.allItems.first {
            XCTAssertEqual(eps.map(\.episodeIndex), [1, 2])
        } else {
            XCTFail("Expected sorted collection item first")
        }
    }

    func testOffscreenImageCancelsDownloadAndSeparatesSites() async {
        let started = expectation(description: "fetch started")
        let cancelled = expectation(description: "offscreen request cancelled")
        let url = "https://example.com/cover.png"
        let cache = OmniImageCache { _, _ in
            started.fulfill()
            do { try await Task.sleep(nanoseconds: 10_000_000_000) }
            catch { cancelled.fulfill(); throw error }
            return Data()
        }
        let request = Task { await cache.load(candidates: [url], site: "first", maxPixelSize: 200) }
        await fulfillment(of: [started], timeout: 3)
        request.cancel()
        await fulfillment(of: [cancelled], timeout: 3)
        let image = await request.value
        XCTAssertNil(image)
        cache.store(UIImage(), for: url, maxPixelSize: 200, site: "first")
        XCTAssertNotNil(cache.cachedImage(for: url, maxPixelSize: 200, site: "first"))
        XCTAssertNil(cache.cachedImage(for: url, maxPixelSize: 200, site: "second"))
    }

    func testReappearingThumbnailsReuseCacheUntilCleared() async {
        let url = "https://example.org/thumbnail"
        let renderer = UIGraphicsImageRenderer(size: CGSize(width: 16, height: 16))
        let png = renderer.pngData { context in
            context.fill(CGRect(x: 0, y: 0, width: 16, height: 16))
        }
        let loads = expectation(description: "first appearance and after memory warning")
        loads.expectedFulfillmentCount = 2
        loads.assertForOverFulfill = true
        let cache = OmniImageCache { _, _ in
            loads.fulfill()
            return png
        }
        let first = await cache.load(candidates: [url], site: "first")
        let reused = await cache.load(candidates: [url], site: "first")
        XCTAssertNotNil(first)
        XCTAssertTrue(first === reused)
        cache.clear()
        let fresh = await cache.load(candidates: [url], site: "first")
        XCTAssertNotNil(fresh)
        XCTAssertFalse(first === fresh)
        await fulfillment(of: [loads], timeout: 2)
    }

    func testImageCacheDownsampleAndAsyncFileSizeCache() async throws {
        let renderer = UIGraphicsImageRenderer(size: CGSize(width: 800, height: 600))
        let png = renderer.pngData { ctx in
            UIColor.systemBlue.setFill()
            ctx.fill(CGRect(x: 0, y: 0, width: 800, height: 600))
        }
        let thumb = OmniImageCache.downsample(data: png, maxPixelSize: 200)
        XCTAssertNotNil(thumb)
        if let cg = thumb?.cgImage {
            XCTAssertLessThanOrEqual(max(cg.width, cg.height), 200)
        }

        let cache = OmniImageCache()
        if let thumb = thumb {
            cache.store(thumb, for: "https://example.com/cover.png", maxPixelSize: 200)
            XCTAssertNotNil(cache.cachedImage(for: "https://example.com/cover.png", maxPixelSize: 200))
            cache.clear()
            XCTAssertNil(cache.cachedImage(for: "https://example.com/cover.png", maxPixelSize: 200))
        }

        let tempFile = FileManager.default.temporaryDirectory.appendingPathComponent("omni-size-test-\(UUID().uuidString).bin")
        let payload = Data(repeating: 0xAB, count: 4096)
        try payload.write(to: tempFile)
        defer {
            TaskFileSizeCache.shared.invalidate(tempFile.path)
            try? FileManager.default.removeItem(at: tempFile)
        }
        try FileManager.default.removeItem(at: tempFile)
        let missing = await TaskFileSizeCache.shared.resolve(path: tempFile.path)
        XCTAssertNil(missing)
        try payload.write(to: tempFile)
        let resolved = await TaskFileSizeCache.shared.resolve(path: tempFile.path)
        XCTAssertEqual(resolved, 4096)
        XCTAssertEqual(TaskFileSizeCache.shared.cachedSize(for: tempFile.path), 4096)
        TaskFileSizeCache.shared.invalidate(tempFile.path)
        XCTAssertNil(TaskFileSizeCache.shared.cachedSize(for: tempFile.path))
    }

    func testPrecompiledIdentifierRegexAndLocalization() {
        XCTAssertEqual(OmniPlatform.identifier("https://www.bilibili.com/video/BV1xx411c7mD"), "BV1xx411c7mD")
        XCTAssertEqual(OmniPlatform.identifier("https://x.com/user/status/1899999999999999999"), "1899999999999999999")
        XCTAssertEqual(OmniPlatform.identifier("https://www.pixiv.net/artworks/123456789"), "123456789")
        XCTAssertFalse(OmniLocalization.text("任务", language: "en").isEmpty)
        XCTAssertEqual(OmniLocalization.fmt("展开分集 (%d)", 5, language: "zh-CN"), "展开分集 (5)")
    }
}
