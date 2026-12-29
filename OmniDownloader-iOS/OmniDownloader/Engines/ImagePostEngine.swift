import Foundation
import JavaScriptCore

enum ImagePostEngine {
    static func json(_ url:String,site:String)async throws->[String:Any]{
        guard let address=URL(string:url) else{throw OmniPlatform.error("NO_MEDIA","链接不合法")}
        let(data,_)=try await OmniNetwork.data(address,site:site)
        guard let object=try JSONSerialization.jsonObject(with:data) as? [String:Any] else{throw OmniPlatform.error("EXTRACTOR_CHANGED","平台响应不是有效数据")};return object
    }
    static func analyze(_ raw:String)async throws->ImagePost{
        let original=UrlSniffer.extractFirstUrl(from:raw) ?? raw,url=await UrlSniffer.resolveRedirects(for:original)
        let site=OmniPlatform.detect(url),id=OmniPlatform.identifier(url)
        let scope=PlatformSession.shared.generation(site)
        if let pluginPost = await OmniCoreService.shared.tryPluginImages(url, platform: site) {
            MediaSources.shared.remember(pluginPost)
            return pluginPost
        }
        guard !id.isEmpty else{throw OmniPlatform.error("BROWSER_ASSIST_REQUIRED","尚未确认目标图文 ID")}
        var post:ImagePost
        if site=="Pixiv"{
            let response=try await json("https://www.pixiv.net/ajax/illust/\(id)",site:site)
            guard response["error"] as? Bool != true,let body=response["body"] as? [String:Any],String(describing:body["id"] ?? "")==id else{throw OmniPlatform.error("AUTH_REQUIRED","没有取得该 Pixiv 作品，请检查登录状态和访问权限")}
            if NativeMediaParser.number(body["illustType"])==2{
                let info=try await json("https://www.pixiv.net/ajax/illust/\(id)/ugoira_meta",site:site)
                guard let metadata=info["body"] as? [String:Any],let zip=metadata["originalSrc"] as? String ?? metadata["src"] as? String,NativeMediaParser.safeURL(zip),let frames=metadata["frames"] as? [[String:Any]],!frames.isEmpty,frames.count<=2000 else{throw OmniPlatform.error("NO_MEDIA","未返回可用 Ugoira 帧")}
                let source=(body["urls"] as? [String:Any])?["original"] as? String ?? ""
                let resources=source.isEmpty ? []:[PostImageResource(id:id+"-preview",url:source,width:NativeMediaParser.number(body["width"]),height:NativeMediaParser.number(body["height"]))]
                post=ImagePost(url:url,platform:site,contentId:id,title:body["title"] as? String ?? id,author:body["userName"] as? String ?? "",resources:resources,frameArchive:zip,frameDelays:frames.map{NativeMediaParser.number($0["delay"])},frameNames:frames.compactMap{$0["file"] as? String})
            }else{
                let pages=try await json("https://www.pixiv.net/ajax/illust/\(id)/pages",site:site)
                let resources=(pages["body"] as? [[String:Any]] ?? []).enumerated().compactMap{index,item->PostImageResource? in
                    let urls=item["urls"] as? [String:Any]
                    guard let address=urls?["original"] as? String,NativeMediaParser.safeURL(address) else{return nil}
                    let preview=(urls?["regular"] as? String).flatMap{NativeMediaParser.safeURL($0) ? $0:nil}
                    return PostImageResource(id:id+"-p\(index)",url:address,width:NativeMediaParser.number(item["width"]),height:NativeMediaParser.number(item["height"]),previewUrl:preview)
                }
                post=ImagePost(url:url,platform:site,contentId:id,title:body["title"] as? String ?? id,author:body["userName"] as? String ?? "",resources:resources)
            }
        }else if site=="哔哩哔哩"{
            let response=try await json("https://api.bilibili.com/x/polymer/web-dynamic/v1/detail?id=\(id)",site:site)
            guard NativeMediaParser.number(response["code"])==0,let item=(response["data"] as? [String:Any])?["item"] as? [String:Any],item["id_str"] as? String==id else{throw OmniPlatform.error("AUTH_REQUIRED","未返回目标动态，请检查登录状态")}
            guard item["type"] as? String != "DYNAMIC_TYPE_FORWARD" else{throw OmniPlatform.error("NO_MEDIA","转发动态请使用原始动态链接")}
            let modules=item["modules"] as? [String:Any] ?? [:],dynamic=modules["module_dynamic"] as? [String:Any] ?? [:],major=dynamic["major"] as? [String:Any] ?? [:]
            let draw=major["draw"] as? [String:Any] ?? [:],opus=major["opus"] as? [String:Any] ?? [:]
            let rows=draw["items"] as? [[String:Any]] ?? opus["pics"] as? [[String:Any]] ?? []
            let resources=rows.enumerated().compactMap{index,row->PostImageResource? in
                let source=row["src"] as? String ?? row["url"] as? String ?? "";guard NativeMediaParser.safeURL(source) else{return nil}
                return PostImageResource(id:id+"-p\(index)",url:source,width:NativeMediaParser.number(row["width"]),height:NativeMediaParser.number(row["height"]))
            }
            post=ImagePost(url:url,platform:site,contentId:id,title:(dynamic["desc"] as? [String:Any])?["text"] as? String ?? (opus["summary"] as? [String:Any])?["text"] as? String ?? OmniLocalization.fmt("B站动态 %@", id),author:(modules["module_author"] as? [String:Any])?["name"] as? String ?? "",resources:resources)
        }else if site=="微博"{
            let result=try await WeiboExtractor.fetch(url)
            guard let images=try NativeMediaParser.parse(result,url:url).1 else{throw OmniPlatform.error("NO_MEDIA","该微博没有可导出的图片")};post=images
        }else if site=="X (Twitter)"{
            let result=try await xPost(url)
            guard let images=try NativeMediaParser.parse(result,url:url).1 else{throw OmniPlatform.error("NO_MEDIA","该帖子没有可导出的原图")};post=images
        }else{throw OmniPlatform.error("BROWSER_ASSIST_REQUIRED","需要自动加载目标图文页")}
        guard !post.resources.isEmpty || post.frameArchive != nil else{throw OmniPlatform.error("NO_MEDIA","目标作品没有可访问的图片")}
        guard scope==PlatformSession.shared.generation(site) else{throw CancellationError()};post.sourceScope=scope;MediaSources.shared.remember(post);return post
    }
    private static let xWebBearer = "AAAAAAAAAAAAAAAAAAAAANRILgAAAAAAnNwIzUejRCOuH5E6I8xnZz4puTs%3D1Zv7ttfk8LF81IUq16cHjhLTvJu4FA33AGWWjCpTnA"
    private static let xGraphQLURL = "https://x.com/i/api/graphql/2ICDjqPd81tulZcYrtpTuQ/TweetResultByRestId"
    private static let xBrowserUA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36"

    private static func xPublicJSON(_ request: URLRequest) async throws -> [String: Any] {
        // 匿名 Guest GraphQL 隔离用户会话 Cookie，避免公开回退混入或污染账户凭据
        let config = try OmniNetwork.configuration()
        config.httpCookieStorage = nil
        config.httpShouldSetCookies = false
        config.timeoutIntervalForRequest = 15
        config.timeoutIntervalForResource = 25
        let session = URLSession(configuration: config)
        defer { session.finishTasksAndInvalidate() }
        let (data, response) = try await session.data(for: request)
        guard let http = response as? HTTPURLResponse else {
            throw OmniPlatform.error("NETWORK_ERROR", "没有有效的网络响应")
        }
        guard (200...299).contains(http.statusCode) else {
            let code = http.statusCode == 429 ? "RATE_LIMITED" : (http.statusCode == 401 || http.statusCode == 403) ? "AUTH_REQUIRED" : (http.statusCode == 404 || http.statusCode == 410) ? "CONTENT_UNAVAILABLE" : "NETWORK_ERROR"
            throw OmniPlatform.error(code, "HTTP \(http.statusCode)")
        }
        guard data.count <= 4 * 1024 * 1024,
              let object = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw OmniPlatform.error("EXTRACTOR_CHANGED", "X 公开接口响应格式异常")
        }
        return object
    }

    static func xPost(_ url:String)async throws->[String:Any]{
        let id=OmniPlatform.identifier(url)
        guard id.range(of:#"^\d{8,24}$"#,options:.regularExpression) != nil else{throw OmniPlatform.error("MEDIA_ID_MISMATCH","需要目标 X 帖子")}
        let rawNode=try await XPublicResponse.confirmed(id:id){attempt in
            var guestReq=URLRequest(url:URL(string:"https://api.x.com/1.1/guest/activate.json")!)
            guestReq.httpMethod="POST"
            guestReq.httpBody=Data()
            guestReq.setValue("application/x-www-form-urlencoded",forHTTPHeaderField:"Content-Type")
            guestReq.setValue(xBrowserUA,forHTTPHeaderField:"User-Agent")
            guestReq.setValue("Bearer \(xWebBearer)",forHTTPHeaderField:"Authorization")
            let guestObj=try await xPublicJSON(guestReq)
            guard let guestToken=guestObj["guest_token"] as? String,!guestToken.isEmpty else{
                throw OmniPlatform.error("MEDIA_UNCONFIRMED","未取得 X 访客令牌，请重试")
            }
            let variables: [String: Any] = ["tweetId":id,"withCommunity":false,"includePromotedContent":false,"withVoice":false]
            let features: [String: Any] = [
                "creator_subscriptions_tweet_preview_api_enabled":true,
                "tweetypie_unmention_optimization_enabled":true,
                "responsive_web_edit_tweet_api_enabled":true,
                "graphql_is_translatable_rweb_tweet_is_translatable_enabled":true,
                "view_counts_everywhere_api_enabled":true,
                "longform_notetweets_consumption_enabled":true,
                "responsive_web_twitter_article_tweet_consumption_enabled":false,
                "tweet_awards_web_tipping_enabled":false,
                "freedom_of_speech_not_reach_fetch_enabled":true,
                "standardized_nudges_misinfo":true,
                "tweet_with_visibility_results_prefer_gql_limited_actions_policy_enabled":true,
                "longform_notetweets_rich_text_read_enabled":true,
                "longform_notetweets_inline_media_enabled":true,
                "responsive_web_graphql_exclude_directive_enabled":true,
                "verified_phone_label_enabled":false,
                "responsive_web_media_download_video_enabled":false,
                "responsive_web_graphql_skip_user_profile_image_extensions_enabled":false,
                "responsive_web_graphql_timeline_navigation_enabled":true,
                "responsive_web_enhance_cards_enabled":false
            ]
            let fieldToggles: [String: Any] = ["withArticleRichContentState":false]
            func jsonQuery(_ obj:[String:Any])throws->String{
                String(data:try JSONSerialization.data(withJSONObject:obj),encoding:.utf8) ?? "{}"
            }
            var parts=URLComponents(string:xGraphQLURL)!
            parts.queryItems=[
                URLQueryItem(name:"variables",value:try jsonQuery(variables)),
                URLQueryItem(name:"features",value:try jsonQuery(features)),
                URLQueryItem(name:"fieldToggles",value:try jsonQuery(fieldToggles))
            ]
            guard let targetURL=parts.url else{throw OmniPlatform.error("MEDIA_ID_MISMATCH","无效的 X 请求地址")}
            var tweetReq=URLRequest(url:targetURL)
            tweetReq.setValue(xBrowserUA,forHTTPHeaderField:"User-Agent")
            tweetReq.setValue("Bearer \(xWebBearer)",forHTTPHeaderField:"Authorization")
            tweetReq.setValue(guestToken,forHTTPHeaderField:"x-guest-token")
            if attempt>0{tweetReq.setValue("no-cache",forHTTPHeaderField:"Cache-Control")}
            let payload=try await xPublicJSON(tweetReq)
            if let errors=payload["errors"] as? [[String:Any]],!errors.isEmpty {
                let msg=errors.compactMap{$0["message"] as? String}.first ?? ""
                if !msg.isEmpty && msg.lowercased() != "dependency: unspecified" {
                    if msg.lowercased().contains("not authorized"){throw OmniPlatform.error("AUTH_REQUIRED","官方公开接口未允许访问目标内容")}
                    throw OmniPlatform.error("MEDIA_UNCONFIRMED","X 公开接口返回异常")
                }
            }
            let result=((payload["data"] as? [String:Any])?["tweetResult"] as? [String:Any])?["result"] as? [String:Any] ?? [:]
            let typename=result["__typename"] as? String ?? ""
            if result["tombstone"] != nil{throw OmniPlatform.error("CONTENT_UNAVAILABLE","目标帖子当前不可用")}
            if typename=="TweetUnavailable"{
                let reason=result["reason"] as? String ?? ""
                if ["NsfwLoggedOut","NsfwViewerHasNoStatedAge","Protected"].contains(reason){
                    throw OmniPlatform.error("AUTH_REQUIRED","目标帖子需要登录后查看")
                }
                throw OmniPlatform.error("CONTENT_UNAVAILABLE","目标帖子当前不可用")
            }
            let unwrapped=typename=="TweetWithVisibilityResults" ? (result["tweet"] as? [String:Any] ?? [:]):result
            let legacy=unwrapped["legacy"] as? [String:Any] ?? [:]
            let restId=(unwrapped["rest_id"] as? String) ?? ""
            let legacyId=(legacy["id_str"] as? String) ?? ""
            if !restId.isEmpty && !legacyId.isEmpty && restId != legacyId{
                throw OmniPlatform.error("MEDIA_ID_MISMATCH","帖子身份字段相互冲突")
            }
            var normalized=unwrapped
            normalized["id_str"]=legacyId.isEmpty ? restId:legacyId
            return normalized
        }
        let legacy=rawNode["legacy"] as? [String:Any] ?? [:]
        let details=((legacy["extended_entities"] as? [String:Any])?["media"] as? [[String:Any]]) ?? []
        var media:[[String:Any]]=[],images:[[String:Any]]=[]
        for entry in details{
            if entry["type"] as? String=="photo"{
                var source=URLComponents(string:entry["media_url_https"] as? String ?? "")
                var query=source?.queryItems ?? [];query.removeAll{$0.name=="name"};query.append(URLQueryItem(name:"name",value:"orig"));source?.queryItems=query
                let size=entry["original_info"] as? [String:Any] ?? [:]
                if let address=source?.url?.absoluteString{images.append(["url":address,"width":NativeMediaParser.number(size["width"]),"height":NativeMediaParser.number(size["height"])])}
            }else{
                let info=entry["video_info"] as? [String:Any] ?? [:]
                let variants=(info["variants"] as? [[String:Any]] ?? []).filter{["video/mp4","application/x-mpegURL","application/vnd.apple.mpegurl"].contains($0["content_type"] as? String ?? "")}.map{row->[String:Any] in
                    let address=row["url"] as? String ?? "";var width=0,height=0
                    if let regex=try? NSRegularExpression(pattern:#"/(\d+)x(\d+)/"#),let match=regex.firstMatch(in:address,range:NSRange(address.startIndex...,in:address)){width=Int((address as NSString).substring(with:match.range(at:1))) ?? 0;height=Int((address as NSString).substring(with:match.range(at:2))) ?? 0}
                    return ["url":address,"width":width,"height":height,"bitrateKbps":Double(NativeMediaParser.number(row["bitrate"]))/1000]
                }
                let source=variants.first?["url"] as? String ?? ""
                let parts=source.components(separatedBy:"/")
                let marker=parts.firstIndex(where:{["ext_tw_video","amplify_video"].contains($0)})
                let fallback=marker.flatMap{parts.indices.contains($0+1) ? parts[$0+1]:nil} ?? ""
                let identity=entry["id_str"] as? String ?? entry["media_key"] as? String ?? fallback
                if !identity.isEmpty{media.append(["mediaId":identity,"formats":variants,"durationMs":NativeMediaParser.number(info["duration_millis"]),"isGif":entry["type"] as? String=="animated_gif","thumbnailUrl":entry["media_url_https"] as? String ?? ""])}
            }
        }
        let user=(((rawNode["core"] as? [String:Any])?["user_results"] as? [String:Any])?["result"] as? [String:Any])?["legacy"] as? [String:Any] ?? [:]
        let title=(legacy["full_text"] as? String) ?? (legacy["text"] as? String) ?? "X_\(id)"
        return ["contentId":id,"title":title,"author":user["screen_name"] as? String ?? "","images":images,"media":media]
    }
}
