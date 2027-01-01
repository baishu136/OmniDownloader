import Foundation

public final class BilibiliExtractor{
    public static let shared=BilibiliExtractor()
    private struct Item{
        let url:String;let bvid:String;let cid:Int64;let episode:Int?;let title:String;let author:String;let thumbnail:String;let duration:Int64;let exclusive:Bool
        var mediaId:String{episode.map{"ep\($0)"} ?? "\(bvid).\(cid)"}
    }
    private func api(_ endpoint:String)async throws->[String:Any]{
        let json=try await ImagePostEngine.json("https://api.bilibili.com/"+endpoint,site:"哔哩哔哩")
        let code=NativeMediaParser.number(json["code"])
        guard code==0 else{throw OmniPlatform.error([-101,-400].contains(code) ? "AUTH_REQUIRED":code == -10403 ? "ACCESS_DENIED":"EXTRACTOR_CHANGED",json["message"] as? String ?? "B站接口未返回可用内容")}
        guard let data=json["data"] as? [String:Any] ?? json["result"] as? [String:Any] else{throw OmniPlatform.error("EXTRACTOR_CHANGED","B站数据不完整")};return data
    }
    public func extractAuid(from url: String) -> String? {
        guard let parts = URLComponents(string: url),
              let host = parts.host?.lowercased(),
              host == "bilibili.com" || host.hasSuffix(".bilibili.com") else { return nil }
        if let regex = try? NSRegularExpression(pattern: #"/audio/au([0-9]+)(?:/|$)"#, options: .caseInsensitive),
           let match = regex.firstMatch(in: parts.path, range: NSRange(parts.path.startIndex..., in: parts.path)) {
            return (parts.path as NSString).substring(with: match.range(at: 1))
        }
        if parts.path.lowercased().contains("/audio/"),
           let sid = parts.queryItems?.first(where: { $0.name == "sid" })?.value,
           sid.range(of: #"^[0-9]+$"#, options: .regularExpression) != nil {
            return sid
        }
        return nil
    }

    private func parseAudioBitrateKbps(_ raw: Any?, qtype: Int) -> Double {
        let text = String(describing: raw ?? "").lowercased()
        if let regex = try? NSRegularExpression(pattern: #"([0-9]+(?:\.[0-9]+)?)\s*([km])?"#),
           let match = regex.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)) {
            let ns = text as NSString
            let num = Double(ns.substring(with: match.range(at: 1))) ?? 0
            if num > 0 {
                let unit = match.range(at: 2).location != NSNotFound ? ns.substring(with: match.range(at: 2)) : ""
                return unit == "m" ? num * 1000 : num
            }
        }
        switch qtype {
        case 3: return 900
        case 2: return 320
        case 1: return 192
        default: return 128
        }
    }

    private func inferAudioExt(_ cdnUrl: String, qtype: Int) -> String {
        let path = URLComponents(string: cdnUrl)?.path.lowercased() ?? ""
        if path.hasSuffix(".flac") || qtype == 3 { return "flac" }
        if path.hasSuffix(".mp3") { return "mp3" }
        return "m4a"
    }

    private func fetchAudioPlayData(auid: String, quality: Int) async throws -> [String: Any] {
        let primaryURL = "https://api.bilibili.com/audio/music-service-c/url?songid=\(auid)&quality=\(quality)&privilege=2&mid=0&platform=web"
        if let primary = try? await ImagePostEngine.json(primaryURL, site: "哔哩哔哩"),
           NativeMediaParser.number(primary["code"]) == 0,
           let data = primary["data"] as? [String: Any],
           let cdns = data["cdns"] as? [String], cdns.contains(where: NativeMediaParser.safeURL) {
            return data
        }
        let fallbackURL = "https://www.bilibili.com/audio/music-service-c/web/url?sid=\(auid)&privilege=2&quality=\(quality)"
        let fallback = try await ImagePostEngine.json(fallbackURL, site: "哔哩哔哩")
        let code = NativeMediaParser.number(fallback["code"])
        guard code == 0, let data = fallback["data"] as? [String: Any] else {
            throw OmniPlatform.error(code == -101 ? "AUTH_REQUIRED" : code == -403 ? "ACCESS_DENIED" : "EXTRACTOR_CHANGED", fallback["message"] as? String ?? "B站音频接口未返回可用内容")
        }
        return data
    }

    private func extractAudio(auid: String) async throws -> VideoMetadata {
        let scope = PlatformSession.shared.generation("哔哩哔哩")
        let infoJSON = try await ImagePostEngine.json("https://www.bilibili.com/audio/music-service-c/web/song/info?sid=\(auid)", site: "哔哩哔哩")
        let code = NativeMediaParser.number(infoJSON["code"])
        guard code == 0, let data = infoJSON["data"] as? [String: Any] else {
            throw OmniPlatform.error(code == -101 ? "AUTH_REQUIRED" : code == -403 ? "ACCESS_DENIED" : code == -404 ? "CONTENT_UNAVAILABLE" : "EXTRACTOR_CHANGED", infoJSON["message"] as? String ?? "B站音频信息获取失败")
        }
        let playData = try await fetchAudioPlayData(auid: auid, quality: 3)
        let cdns = (playData["cdns"] as? [String] ?? []).filter(NativeMediaParser.safeURL)
        guard let firstCdn = cdns.first else {
            throw OmniPlatform.error("ACCESS_DENIED", "当前账号未获取到该音频的播放地址，可能需要大会员或付费权益")
        }
        guard scope == PlatformSession.shared.generation("哔哩哔哩") else { throw CancellationError() }
        let durationSec = max(0, NativeMediaParser.number(data["duration"]))
        let returnedType = playData["type"] != nil ? NativeMediaParser.number(playData["type"]) : 2
        let actualExt = inferAudioExt(firstCdn, qtype: returnedType)
        let rawQualities = (playData["qualities"] as? [[String: Any]] ?? []).sorted {
            NativeMediaParser.number($0["type"]) > NativeMediaParser.number($1["type"])
        }
        var audios: [FormatOption] = rawQualities.compactMap { row in
            let qtype = NativeMediaParser.number(row["type"])
            let kbps = parseAudioBitrateKbps(row["bps"], qtype: qtype)
            let desc = (row["desc"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines)
            let labelText = (desc?.isEmpty == false ? desc! : "音质 \(qtype)") + " (\(Int(kbps.rounded()))kbps)"
            let ext = qtype == 3 ? "flac" : actualExt
            let sizeBytes: Int64? = (durationSec > 0 && kbps > 0) ? Int64(kbps * 1000.0 / 8.0 * Double(durationSec)) : nil
            return FormatOption(
                formatId: "au-q\(qtype)",
                resolutionLabel: labelText,
                ext: ext,
                isAudioOnly: true,
                sizeBytes: sizeBytes,
                sourceUrl: firstCdn,
                bitrateKbps: kbps
            )
        }
        if audios.isEmpty {
            let kbps = parseAudioBitrateKbps(nil, qtype: returnedType)
            let sizeBytes: Int64? = (durationSec > 0 && kbps > 0) ? Int64(kbps * 1000.0 / 8.0 * Double(durationSec)) : nil
            audios = [FormatOption(
                formatId: "au-q\(returnedType)",
                resolutionLabel: "B站音频 (\(Int(kbps.rounded()))kbps)",
                ext: actualExt,
                isAudioOnly: true,
                sizeBytes: sizeBytes,
                sourceUrl: firstCdn,
                bitrateKbps: kbps
            )]
        }
        let title = (data["title"] as? String ?? playData["title"] as? String ?? "au\(auid)").trimmingCharacters(in: .whitespacesAndNewlines)
        let author = (data["author"] as? String ?? data["uname"] as? String ?? "B站音乐人").trimmingCharacters(in: .whitespacesAndNewlines)
        let rawCover = (data["cover"] as? String ?? playData["cover"] as? String ?? "")
        let cover = rawCover.hasPrefix("//") ? "https:" + rawCover : rawCover.replacingOccurrences(of: "http://", with: "https://")
        var result = VideoMetadata(
            url: "https://www.bilibili.com/audio/au\(auid)",
            title: title.isEmpty ? "au\(auid)" : title,
            author: author,
            durationText: String(format: "%02d:%02d", durationSec / 60, durationSec % 60),
            thumbnailUrl: cover,
            siteName: "哔哩哔哩",
            availableVideoFormats: [],
            availableAudioFormats: audios,
            mediaId: "au\(auid)",
            expectedDurationMs: Int64(durationSec) * 1000
        )
        result.sourceScope = scope
        MediaSources.shared.remember(result)
        return result
    }

    public func extractBvid(from url: String) -> String? {
        guard let parts = URLComponents(string: url) else { return nil }
        for segment in parts.path.split(separator: "/") {
            let value = String(segment)
            if value.range(of: #"(?i)^BV[a-z0-9]{10}$"#, options: .regularExpression) != nil {
                return "BV" + String(value.dropFirst(2))
            }
            if value.range(of: #"(?i)^av[0-9]+$"#, options: .regularExpression) != nil { return value.lowercased() }
        }
        if let bv = parts.queryItems?.first(where: { $0.name == "bvid" })?.value,
           bv.range(of: #"(?i)^BV[a-z0-9]{10}$"#, options: .regularExpression) != nil {
            return "BV" + String(bv.dropFirst(2))
        }
        if let aid = parts.queryItems?.first(where: { $0.name == "aid" })?.value,
           aid.range(of: #"^[0-9]+$"#, options: .regularExpression) != nil { return "av" + aid }
        return nil
    }

    static func requestedPage(_ url: String, count: Int) throws -> Int {
        let query = URLComponents(string: url)?.queryItems ?? []
        guard let item = query.first(where: { $0.name == "p" }) ?? query.first(where: { $0.name == "page" }) else { return 1 }
        guard let raw = item.value, raw.range(of: #"^[0-9]{1,9}$"#, options: .regularExpression) != nil,
              let number = Int(raw), number >= 1, number <= max(1, count) else {
            throw OmniPlatform.error("CONTENT_UNAVAILABLE", "目标视频没有可定位分集")
        }
        return number
    }

    static func coverURL(archive:String,firstFrame:String="")->String{
        // first_frame previews a part; pic is the uploader's official cover.
        let source=archive.trimmingCharacters(in:.whitespacesAndNewlines).isEmpty ? firstFrame:archive
        return source.hasPrefix("//") ? "https:"+source:source
    }
    private func item(_ raw:String,media:String?=nil)async throws->(Item,[Item]){
        let url=await UrlSniffer.resolveRedirects(for:raw)
        if let regex=try? NSRegularExpression(pattern:#"/bangumi/play/(ep|ss)(\d+)"#),let match=regex.firstMatch(in:url,range:NSRange(url.startIndex...,in:url)){
            let text=url as NSString,kind=text.substring(with:match.range(at:1)),id=text.substring(with:match.range(at:2))
            let season=try await api("pgc/view/web/season?\(kind=="ep" ? "ep_id":"season_id")=\(id)")
            let title=season["title"] as? String ?? "番剧",episodes=season["episodes"] as? [[String:Any]] ?? []
            let rows=episodes.compactMap{entry->Item? in
                let episode=NativeMediaParser.number(entry["id"]);guard episode>0 else{return nil}
                return Item(url:"https://www.bilibili.com/bangumi/play/ep\(episode)",bvid:entry["bvid"] as? String ?? "",cid:(entry["cid"] as? NSNumber)?.int64Value ?? 0,episode:episode,title:title+" · "+(entry["long_title"] as? String ?? entry["title"] as? String ?? ""),author:"",thumbnail:entry["cover"] as? String ?? season["cover"] as? String ?? "",duration:(entry["duration"] as? NSNumber)?.int64Value ?? 0,exclusive:false)
            }
            let selected = kind == "ss" ? rows.first : rows.first { $0.episode == Int(id) }
            guard let chosen = selected else { throw OmniPlatform.error("NO_MEDIA", "番剧列表没有目标分集") }
            return (chosen, rows)
        }
        guard let identifier=extractBvid(from:url) else{throw OmniPlatform.error("NO_MEDIA","需要 B站 BV、av、ep 或 ss 内容链接")}
        let data=try await api(identifier.lowercased().hasPrefix("av") ? "x/web-interface/view?aid="+String(identifier.dropFirst(2)):"x/web-interface/view?bvid="+identifier)
        guard let bvid=data["bvid"] as? String,!bvid.isEmpty else{throw OmniPlatform.error("MEDIA_ID_MISMATCH","B站没有返回目标视频 ID")}
        if identifier.hasPrefix("BV") {
            guard bvid == identifier else { throw OmniPlatform.error("MEDIA_ID_MISMATCH", "B站返回了其他视频") }
        } else if let aid = (data["aid"] as? NSNumber)?.int64Value, aid != Int64(identifier.dropFirst(2)) {
            throw OmniPlatform.error("MEDIA_ID_MISMATCH", "B站返回了其他视频")
        }
        let title=data["title"] as? String ?? bvid,author=(data["owner"] as? [String:Any])?["name"] as? String ?? ""
        let thumbnail=(data["pic"] as? String ?? "").replacingOccurrences(of:"http://",with:"https://")
        let pages = data["pages"] as? [[String:Any]] ?? []
        let requested = try Self.requestedPage(url, count: pages.count)
        let exclusive=(data["is_upower_exclusive"] as? Bool)==true || (data["is_upower_play"] as? Bool)==true
        var rows=pages.enumerated().compactMap{index,page->Item? in
            let cid=(page["cid"] as? NSNumber)?.int64Value ?? 0;guard cid>0 else{return nil}
            return Item(url:"https://www.bilibili.com/video/\(bvid)?p=\(index+1)",bvid:bvid,cid:cid,episode:nil,title:pages.count>1 ? title+" · P\(index+1) "+(page["part"] as? String ?? ""):title,author:author,thumbnail:Self.coverURL(archive:thumbnail,firstFrame:page["first_frame"] as? String ?? ""),duration:Int64(NativeMediaParser.number(page["duration"]))*1000,exclusive:exclusive)
        }
        if pages.isEmpty,let cid=(data["cid"] as? NSNumber)?.int64Value,cid>0{rows=[Item(url:"https://www.bilibili.com/video/"+bvid,bvid:bvid,cid:cid,episode:nil,title:title,author:author,thumbnail:thumbnail,duration:Int64(NativeMediaParser.number(data["duration"]))*1000,exclusive:exclusive)]}
        let selected: Item?
        if let media = media, !media.isEmpty {
            selected = rows.first { $0.mediaId == media }
        } else {
            // Missing CID rows must never shift the requested part onto a different item.
            selected = pages.isEmpty ? rows.first : rows.first { $0.url.hasSuffix("?p=\(requested)") }
        }
        guard let chosen = selected else { throw OmniPlatform.error("MEDIA_ID_MISMATCH", "原分集已不可定位，请重新解析") }
        if pages.count<=1,let season=data["ugc_season"] as? [String:Any],let sections=season["sections"] as? [[String:Any]]{
            let group=sections.flatMap{$0["episodes"] as? [[String:Any]] ?? []}.compactMap{episode->Item? in
                guard let bv=episode["bvid"] as? String,let cid=(episode["cid"] as? NSNumber)?.int64Value,cid>0 else{return nil}
                let arc=episode["arc"] as? [String:Any] ?? [:]
                return Item(url:"https://www.bilibili.com/video/"+bv,bvid:bv,cid:cid,episode:nil,title:episode["title"] as? String ?? bv,author:author,thumbnail:arc["pic"] as? String ?? thumbnail,duration:Int64(NativeMediaParser.number(arc["duration"]))*1000,exclusive:exclusive)
            }
            if group.count>1{rows=group}
        }
        return(chosen,rows)
    }
    static func validate(_ play:[String:Any],expected:Int64,exclusive:Bool,accountVerified:Bool)throws{
        let returned=(play["timelength"] as? NSNumber)?.int64Value ?? 0
        if NativeMediaParser.number(play["is_preview"]) != 0 || (expected>0 && returned>0 && returned+2000<expected){throw OmniPlatform.error("ACCESS_DENIED","平台仅返回试看内容，未取得完整视频")}
        if NativeMediaParser.number(play["is_drm"]) != 0{throw OmniPlatform.error("DRM_UNSUPPORTED","该内容受保护，不能导出")}
        if exclusive && !accountVerified{throw OmniPlatform.error("ACCESS_UNCONFIRMED","充电内容需要验证对应账号权益")}
    }
    private func play(_ item:Item)async throws->[String:Any]{
        let path=item.episode.map{"pgc/player/web/playurl?ep_id=\($0)&qn=127&fnval=4048&fourk=1"} ?? "x/player/playurl?bvid=\(item.bvid)&cid=\(item.cid)&qn=127&fnval=4048&fourk=1"
        let raw=try await api(path),data=raw["video_info"] as? [String:Any] ?? raw
        var verified=false
        if item.exclusive,let account=try? await api("x/web-interface/nav"){verified=account["isLogin"] as? Bool==true && NativeMediaParser.number(account["mid"])>0}
        try Self.validate(data,expected:item.duration,exclusive:item.exclusive,accountVerified:verified)
        return data
    }
    private func formats(_ play:[String:Any])->([FormatOption],[FormatOption]){
        let dash=play["dash"] as? [String:Any] ?? [:],videos=dash["video"] as? [[String:Any]] ?? [],audio=dash["audio"] as? [[String:Any]] ?? []
        func address(_ row:[String:Any])->String{row["baseUrl"] as? String ?? row["base_url"] as? String ?? ""}
        let rows=videos.compactMap{row->FormatOption? in
            let source=address(row);guard NativeMediaParser.safeURL(source) else{return nil}
            let w=NativeMediaParser.number(row["width"]),h=NativeMediaParser.number(row["height"]),qn=NativeMediaParser.number(row["id"]),codec=NativeMediaParser.number(row["codecid"])
            let rate=(row["frame_rate"] as? String ?? row["frameRate"] as? String ?? "0").split(separator:"/").compactMap{Double($0)}
            let fps=Int(((rate.first ?? 0)/(rate.count>1 ? max(1,rate[1]):1)).rounded())
            let bitrate=(row["bandwidth"] as? NSNumber)?.doubleValue ?? 0
            return FormatOption(formatId:"bili:\(qn):\(codec):\(w)x\(h):\(fps):\(Int(bitrate))",resolutionLabel:MediaQuality.label(w,h),width:w,height:h,fps:fps,sourceUrl:source,vcodec:row["codecs"] as? String ?? "",dynamicRange:qn==125 ? "HDR10":qn==126 ? "Dolby Vision":"SDR",bitrateKbps:bitrate/1000)
        }
        let audios=audio.compactMap{row->FormatOption? in let source=address(row);guard NativeMediaParser.safeURL(source) else{return nil};return FormatOption(formatId:"bili_audio_\(NativeMediaParser.number(row["id"]))",resolutionLabel:"音频",ext:"m4a",isAudioOnly:true,sourceUrl:source,bitrateKbps:((row["bandwidth"] as? NSNumber)?.doubleValue ?? 0)/1000)}.sorted{($0.bitrateKbps ?? 0)>($1.bitrateKbps ?? 0)}
        if !rows.isEmpty{return(MediaQuality.sorted(rows),audios)}
        let durl=play["durl"] as? [[String:Any]] ?? []
        if durl.count==1,let source=durl[0]["url"] as? String,NativeMediaParser.safeURL(source){return([FormatOption(formatId:"bili_durl",resolutionLabel:"源视频（尺寸未知）",sourceUrl:source)],[])}
        return([],[])
    }
    private func metadata(_ item:Item,video:[FormatOption]=[],audio:[FormatOption]=[])->VideoMetadata{
        VideoMetadata(url:item.url,title:item.title,author:item.author,durationText:String(format:"%02d:%02d",Int(item.duration/60000),Int(item.duration/1000%60)),thumbnailUrl:item.thumbnail,siteName:"哔哩哔哩",availableVideoFormats:video,availableAudioFormats:audio,mediaId:item.mediaId,expectedDurationMs:item.duration)
    }
    public func extract(rawUrl:String)async throws->VideoMetadata{
        let resolved=await UrlSniffer.resolveRedirects(for:rawUrl)
        if let auid=extractAuid(from:resolved){return try await extractAudio(auid:auid)}
        let scope=PlatformSession.shared.generation("哔哩哔哩"),pair=try await item(resolved),data=try await play(pair.0),streams=formats(data)
        guard !streams.0.isEmpty else{throw OmniPlatform.error("AUTH_REQUIRED","没有取得真实视频流，请检查登录状态与观看权限")}
        guard scope==PlatformSession.shared.generation("哔哩哔哩") else{throw CancellationError()}
        var result=metadata(pair.0,video:streams.0,audio:streams.1)
        result.sourceScope=scope
        if pair.1.count > 1, let index = pair.1.firstIndex(where: { $0.mediaId == pair.0.mediaId }) {
            // Keep the requested part even when it falls outside the first 200 entries.
            let start = min((index / 200) * 200, max(0, pair.1.count - 200))
            let current = result
            result.multiMediaList = pair.1.dropFirst(start).prefix(200).map {
                $0.mediaId == current.mediaId ? current : metadata($0)
            }
        }
        MediaSources.shared.remember(result);return result
    }
    public func extractHeightFromResolution(_ label:String)->Int{
        let text=label.lowercased();if text.contains("8k"){return 4320};if text.contains("4k"){return 2160};if text.contains("2k"){return 1440}
        guard let regex=try? NSRegularExpression(pattern:#"(\d{3,5})p"#),let match=regex.firstMatch(in:text,range:NSRange(text.startIndex...,in:text)) else{return 0};return Int((text as NSString).substring(with:match.range(at:1))) ?? 0
    }
    public func fetchStreamUrls(for task:DownloadTask)async throws->(videoUrl:String,audioUrl:String,realTitle:String){
        if let auid=extractAuid(from:task.url){
            let scope=PlatformSession.shared.generation("哔哩哔哩")
            let requested=task.selectedVideoFormatId ?? task.selectedResolution
            let wantQ:Int = {
                if let range=requested.range(of:#"^au-q([0-3])$"#,options:.regularExpression),
                   let last=requested[range].last,let q=Int(String(last)){return q}
                return 3
            }()
            let playData=try await fetchAudioPlayData(auid:auid,quality:wantQ)
            guard scope==PlatformSession.shared.generation("哔哩哔哩") else{throw CancellationError()}
            guard let firstCdn=(playData["cdns"] as? [String] ?? []).first(where:NativeMediaParser.safeURL) else{
                throw OmniPlatform.error("ACCESS_DENIED","当前账号未获取到该音频的播放地址，可能需要大会员或付费权益")
            }
            return("",firstCdn,task.title.isEmpty ? "au\(auid)" : task.title)
        }
        let scope=PlatformSession.shared.generation("哔哩哔哩"),pair=try await item(task.url,media:task.mediaId),payload=try await play(pair.0),streams=formats(payload)
        if let id=task.mediaId,id != pair.0.mediaId{throw OmniPlatform.error("MEDIA_ID_MISMATCH","原分集已不可定位，请重新解析")}
        guard scope==PlatformSession.shared.generation("哔哩哔哩") else{throw CancellationError()}
        let requested = task.selectedVideoFormatId ?? ""
        let height = task.maximumShortEdge != nil && requested.isEmpty ? 0 : extractHeightFromResolution(task.selectedResolution)
        let eligible=streams.0.filter{MediaQuality.meets($0,task)}
        let exact=eligible.first{$0.formatId==requested} ?? eligible.first{!requested.isEmpty && $0.formatId.split(separator:":").dropLast().joined(separator:":")==requested.split(separator:":").dropLast().joined(separator:":")}
        let chosen=exact ?? eligible.first{height>0 && min($0.width,$0.height)==height} ?? eligible.first{height==0 || min($0.width,$0.height)>=height}
        guard let chosen=chosen,MediaQuality.meets(chosen,task) else{throw OmniPlatform.error("QUALITY_UNAVAILABLE","当前账号没有满足所选尺寸、帧率、HDR 与编码要求的真实视频流")}
        if task.downloadType == .audioOnly && streams.1.isEmpty{
            return(chosen.sourceUrl ?? "",chosen.sourceUrl ?? "",pair.0.title)
        }
        return(chosen.sourceUrl ?? "",streams.1.first?.sourceUrl ?? "",pair.0.title)
    }
}
