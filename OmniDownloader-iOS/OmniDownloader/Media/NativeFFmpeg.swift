import Foundation
import ImageIO
import ffmpegkit
import UIKit

/// Linked iOS libraries, never a downloaded executable or a remote conversion service.
enum NativeFFmpeg {
    private final class CancellationSlot: @unchecked Sendable {
        let lock=NSLock();var session:FFmpegSession?;var cancelled=false
        func install(_ value:FFmpegSession){lock.lock();session=value;let stop=cancelled;lock.unlock();if stop{value.cancel()}}
        func cancel(){lock.lock();cancelled=true;let value=session;lock.unlock();value?.cancel()}
    }
    static func run(_ arguments:[String])async throws{
        guard await MainActor.run(body: { UIApplication.shared.applicationState != .background }) else { throw OmniPlatform.error("FOREGROUND_REQUIRED","媒体处理已暂停，回到应用后继续") }
        let slot=CancellationSlot()
        try Task.checkCancellation()
        try await withTaskCancellationHandler(operation:{
            try await withCheckedThrowingContinuation{(continuation:CheckedContinuation<Void,Error>)in
                FFmpegKitConfig.enableLogCallback{_ in}
                var localArguments:[String]=[]
                for argument in arguments{if argument=="-i"{localArguments += ["-protocol_whitelist","file,crypto,data"]};localArguments.append(argument)}
                let session=FFmpegKit.executeWithArgumentsAsync(["-hide_banner","-nostdin","-y"]+localArguments,withCompleteCallback:{ completed in
                    if ReturnCode.isSuccess(completed.getReturnCode()){continuation.resume()}
                    else if completed.getReturnCode()?.getValue()==255{continuation.resume(throwing:CancellationError())}
                    else{continuation.resume(throwing:OmniPlatform.error("POSTPROCESS_FAILED","媒体处理未完成，请重新选择可用源或重试"))}
                })
                slot.install(session)
            }
        },onCancel:{slot.cancel()})
        try Task.checkCancellation()
    }
    struct Probe { var width:Int;var height:Int;var durationMs:Int64;var audio:Bool }
    static func probe(_ file:URL)async throws->Probe{
        try await withCheckedThrowingContinuation{continuation in DispatchQueue.global(qos:.utility).async{
            let actual=file.path.withCString{omni_probe_local($0)}
            guard actual.status==0 else{continuation.resume(throwing:OmniPlatform.error("POSTPROCESS_FAILED","无法读取成品媒体信息"));return}
            continuation.resume(returning:Probe(width:Int(actual.width),height:Int(actual.height),durationMs:actual.duration_ms,audio:actual.audio != 0))
        }}
    }
    static func verify(_ file:URL,task:DownloadTask)async throws{
        let size=try file.resourceValues(forKeys:[.fileSizeKey]).fileSize ?? 0
        guard size>0 else{throw OmniPlatform.error("POSTPROCESS_FAILED","成品为空")}
        if task.downloadType == .gif{
            let header=try FileHandle(forReadingFrom:file);defer{try? header.close()}
            guard let bytes=try header.read(upToCount:6),["GIF87a","GIF89a"].contains(String(decoding:bytes,as:UTF8.self)),
                  let image=CGImageSourceCreateWithURL(file as CFURL,nil),CGImageSourceGetCount(image)>0,
                  CGImageSourceCreateImageAtIndex(image,0,nil) != nil else{throw OmniPlatform.error("POSTPROCESS_FAILED","GIF 文件无法解码")};return
        }
        if [.image,.imageZip,.cover].contains(task.downloadType){return}
        let actual=try await probe(file)
        if task.downloadType == .audioOnly{guard actual.audio else{throw OmniPlatform.error("POSTPROCESS_FAILED","成品没有音轨")};return}
        guard actual.width>0,actual.height>0,actual.durationMs>0 else{throw OmniPlatform.error("POSTPROCESS_FAILED","成品不是有效视频")}
        let expected=(task.selectedWidth ?? 0)*(task.selectedHeight ?? 0)
        guard expected==0 || Double(actual.width*actual.height)>=Double(expected)*0.98 else{throw OmniPlatform.error("QUALITY_UNAVAILABLE","成品尺寸低于所选源")}
        if (task.selectedWidth ?? 0)==0,let edge=task.selectedHeight,edge>0,min(actual.width,actual.height)<edge{throw OmniPlatform.error("QUALITY_UNAVAILABLE","成品低于所选清晰度")}
        if let duration=task.expectedDurationMs,duration>0,abs(actual.durationMs-duration)>max(2000,duration/100){throw OmniPlatform.error("POSTPROCESS_FAILED","成品时长与目标不符")}
        if task.downloadType == .videoOnly,actual.audio{throw OmniPlatform.error("POSTPROCESS_FAILED","纯画面成品仍包含音轨")}
    }
    static func gifToVideo(_ source:URL,output:URL)async throws{
        guard source != output else{throw OmniPlatform.error("POSTPROCESS_FAILED","源与输出路径相同")}
        try await run(["-ignore_loop","1","-i",source.path,"-vf","pad=ceil(iw/2)*2:ceil(ih/2)*2","-vsync","vfr","-an","-c:v","libx264","-pix_fmt","yuv420p","-movflags","+faststart","-f","mp4",output.path])
        let header=try FileHandle(forReadingFrom:output);defer{try? header.close()}
        let bytes=try header.read(upToCount:12) ?? Data()
        guard bytes.count>=8,String(decoding:bytes[4..<8],as:UTF8.self)=="ftyp" else{throw OmniPlatform.error("POSTPROCESS_FAILED","MP4 容器无效")}
        let actual=try await probe(output)
        guard actual.width>0,actual.height>0,actual.durationMs>0 else{throw OmniPlatform.error("POSTPROCESS_FAILED","MP4 成品无效")}
    }
    static func gif(_ source:URL,output:URL)async throws{
        try await gif(source,output:output,fps:15,maxWidth:480,maxDurationSec:15)
    }
    static func gif(_ source:URL,output:URL,fps:Int,maxWidth:Int,maxDurationSec:Int)async throws{
        let safeFps=min(30,max(5,fps))
        let safeWidth=min(1080,max(240,maxWidth))
        let hls=source.pathExtension=="m3u8" ? ["-protocol_whitelist","file,crypto,data","-allowed_extensions","ALL"]:[]
        var durationArgs:[String]=[]
        if maxDurationSec>0 { durationArgs=["-t","\(min(120,max(1,maxDurationSec)))"] }
        do{
            try await run(hls+["-i",source.path]+durationArgs+["-filter_complex","[0:v]fps=\(safeFps),scale='min(\(safeWidth),iw)':-1:flags=lanczos,split[a][b];[a]palettegen=max_colors=256:stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle","-an","-loop","0","-f","gif",output.path])
        }catch is CancellationError{
            throw CancellationError()
        }catch{
            // 回退单 Pass 编码，兼容极少见调色板异常的视频流。
            try await run(hls+["-i",source.path]+durationArgs+["-vf","fps=\(safeFps),scale='min(\(safeWidth),iw)':-1:flags=lanczos","-pix_fmt","rgb8","-an","-loop","0","-f","gif",output.path])
        }
    }
    /// 将视频重新封装为目标容器（优先无损流复制，失败回退转码）。
    static func remuxToContainer(_ source:URL,output:URL,targetContainer:VideoContainer,videoOnly:Bool)async throws{
        guard targetContainer != .auto else{
            if source != output{try? FileManager.default.removeItem(at:output);try FileManager.default.copyItem(at:source,to:output)}
            return
        }
        let ext=targetContainer.rawValue
        var copyArgs=["-i",source.path,"-map","0:v:0"]
        if videoOnly{copyArgs += ["-an","-c:v","copy"]}
        else{copyArgs += ["-map","0:a?","-c","copy"]}
        if ext=="mp4"{copyArgs += ["-movflags","+faststart"]}
        copyArgs.append(output.path)
        do{
            try await run(copyArgs)
            return
        }catch is CancellationError{
            throw CancellationError()
        }catch{
            try? FileManager.default.removeItem(at:output)
        }
        var encodeArgs=["-i",source.path,"-map","0:v:0"]
        if !videoOnly{encodeArgs += ["-map","0:a?"]}
        if ext=="webm"{
            encodeArgs += ["-c:v","libvpx-vp9","-crf","32","-b:v","0","-deadline","realtime","-cpu-used","4"]
            encodeArgs += videoOnly ? ["-an"]:["-c:a","libopus","-b:a","128k"]
        }else{
            encodeArgs += ["-c:v","libx264","-pix_fmt","yuv420p","-preset","veryfast","-crf","23"]
            encodeArgs += videoOnly ? ["-an"]:["-c:a","aac","-b:a","192k"]
            if ext=="mp4"{encodeArgs += ["-movflags","+faststart"]}
        }
        encodeArgs.append(output.path)
        try await run(encodeArgs)
    }
    static func audio(_ source:URL,output:URL,format:AudioFormat)async throws{
        let codec:[String]
        switch format{
        case .mp3:codec=["-c:a","libmp3lame","-b:a","192k"]
        case .opus:codec=["-c:a","libopus","-b:a","128k"]
        case .flac:codec=["-c:a","flac"]
        case .wav:codec=["-c:a","pcm_s16le"]
        case .aac:codec=["-c:a","aac","-b:a","192k","-f","adts"]
        case .m4a:codec=["-c:a","aac","-b:a","192k"]
        }
        let hls=source.pathExtension=="m3u8" ? ["-protocol_whitelist","file,crypto,data","-allowed_extensions","ALL"]:[]
        try await run(hls+["-i",source.path,"-map","0:a:0","-vn"]+codec+[output.path])
    }
}
