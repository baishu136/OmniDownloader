package com.omni.downloader.ui.localization

private val progressCopies = mapOf(
    "准备下载..." to listOf("準備下載...", "Preparing download...", "ダウンロード準備中..."),
    "刷新同一媒体地址（仅一次）" to listOf("更新同一媒體網址（僅一次）", "Refreshing this media URL (once)", "同じメディア URL を更新中（1 回のみ）"),
    "核验原作品并下载原图…" to listOf("核驗原作品並下載原圖…", "Verifying the post and downloading originals…", "投稿を確認して元画像をダウンロード中…"),
    "检测到 HLS/M3U8 分片流，正在拉取分片并合成 MP4..." to listOf("偵測到 HLS/M3U8，正在下載分段並合成 MP4...", "Downloading HLS/M3U8 segments and creating MP4...", "HLS/M3U8 のセグメントを取得して MP4 を作成中..."),
    "正在下载 Ugoira 帧包..." to listOf("正在下載 Ugoira 影格包...", "Downloading Ugoira frames...", "Ugoira フレームをダウンロード中..."),
    "正在下载分段媒体…" to listOf("正在下載分段媒體…", "Downloading media segments…", "メディアセグメントをダウンロード中…"),
    "正在下载原始帧…" to listOf("正在下載原始影格…", "Downloading original frames…", "元のフレームをダウンロード中…"),
    "正在下载媒体…" to listOf("正在下載媒體…", "Downloading media…", "メディアをダウンロード中…"),
    "正在下载封面…" to listOf("正在下載封面…", "Downloading cover…", "カバーをダウンロード中…"),
    "正在下载封面图片..." to listOf("正在下載封面圖片...", "Downloading cover image...", "カバー画像をダウンロード中..."),
    "正在下载音轨…" to listOf("正在下載音軌…", "Downloading audio track…", "音声トラックをダウンロード中…"),
    "正在保存到媒体库..." to listOf("正在儲存到媒體庫...", "Saving to media library...", "メディアライブラリに保存中..."),
    "正在保存原图" to listOf("正在儲存原圖", "Saving originals", "元画像を保存中"),
    "正在保存图片..." to listOf("正在儲存圖片...", "Saving images...", "画像を保存中..."),
    "正在保存封面..." to listOf("正在儲存封面...", "Saving cover...", "カバーを保存中..."),
    "正在准备 Ugoira..." to listOf("正在準備 Ugoira...", "Preparing Ugoira...", "Ugoira を準備中..."),
    "正在切换同画质视频源…" to listOf("正在切換相同畫質的視頻來源…", "Switching to an equivalent quality source…", "同等画質のソースに切り替え中…"),
    "正在刷新目标作品的视频地址…" to listOf("正在更新目標作品的視頻網址…", "Refreshing the source URL…", "ソース URL を更新中…"),
    "正在启动引擎环境检查与初始化..." to listOf("正在檢查並初始化引擎...", "Checking and initializing the engine...", "エンジンを確認して初期化中..."),
    "正在处理媒体…" to listOf("正在處理媒體…", "Processing media…", "メディアを処理中…"),
    "正在处理并保存媒体..." to listOf("正在處理並儲存媒體...", "Processing and saving media...", "メディアを処理して保存中..."),
    "正在导出" to listOf("正在匯出", "Exporting", "書き出し中"),
    "正在导出成品…" to listOf("正在匯出成品…", "Exporting output…", "出力ファイルを書き出し中…"),
    "正在抽取音频并转码..." to listOf("正在擷取音訊並轉碼...", "Extracting and converting audio...", "音声を抽出して変換中..."),
    "正在提前解析…" to listOf("正在預先解析…", "Pre-analyzing…", "事前解析中…"),
    "正在提取并转码音频..." to listOf("正在擷取並轉碼音訊...", "Extracting and converting audio...", "音声を抽出して変換中..."),
    "正在极速下载直链..." to listOf("正在下載直接連結...", "Downloading direct media...", "直接メディアをダウンロード中..."),
    "正在校验并解压帧资源..." to listOf("正在校驗並解壓影格...", "Verifying and extracting frames...", "フレームを確認して展開中..."),
    "正在核对视频尺寸…" to listOf("正在核對視頻尺寸…", "Checking video dimensions…", "動画サイズを確認中…"),
    "正在消除视频音频..." to listOf("正在移除視頻音軌...", "Removing audio track...", "音声トラックを除去中..."),
    "正在渲染生成 GIF..." to listOf("正在生成 GIF...", "Rendering GIF...", "GIF を生成中..."),
    "正在渲染生成动图 GIF..." to listOf("正在生成 GIF...", "Rendering GIF...", "GIF を生成中..."),
    "正在编码 Ugoira GIF..." to listOf("正在編碼 Ugoira GIF...", "Encoding Ugoira GIF...", "Ugoira GIF をエンコード中..."),
    "正在编码 Ugoira MP4..." to listOf("正在編碼 Ugoira MP4...", "Encoding Ugoira MP4...", "Ugoira MP4 をエンコード中..."),
    "正在自动补全画质…" to listOf("正在自動補全畫質…", "Resolving quality options…", "画質候補を取得中…"),
    "正在获取高清封面..." to listOf("正在取得高畫質封面...", "Fetching the cover...", "カバーを取得中..."),
    "正在获取高清直链..." to listOf("正在取得高畫質直接連結...", "Fetching high-quality source...", "高画質ソースを取得中..."),
    "正在补全可用画质，可先选择下载。" to listOf("正在取得可用畫質，可先選擇下載。", "Finding quality options; you can choose a download now.", "画質候補を取得中です。先にダウンロードを選択できます。"),
    "正在解析" to listOf("正在解析", "Analyzing", "解析中"),
    "正在读取批次记录，请稍后重试" to listOf("正在讀取批次記錄，請稍後重試", "Reading batch history; try again shortly", "一括履歴を読み込み中です。しばらくして再試行してください"),
    "正在读取本地视频" to listOf("正在讀取本機視頻", "Reading local video", "ローカル動画を読み込み中"),
    "正在读取草稿与批次记录" to listOf("正在讀取草稿與批次記錄", "Reading drafts and batch history", "下書きと一括履歴を読み込み中"),
    "正在读取视频信息…" to listOf("正在讀取視頻信息…", "Reading video information…", "動画情報を読み込み中…"),
    "正在转换 GIF" to listOf("正在轉換 GIF", "Converting GIF", "GIF を変換中"),
    "正在转换 GIF…" to listOf("正在轉換 GIF…", "Converting GIF…", "GIF を変換中…"),
    "正在转换为 GIF 动图 (FFmpeg)..." to listOf("正在轉換為 GIF（FFmpeg）...", "Converting to GIF (FFmpeg)...", "GIF に変換中（FFmpeg）..."),
    "正在音画无损合成 (FFmpeg)..." to listOf("正在無損合併影音（FFmpeg）...", "Merging video and audio (FFmpeg)...", "映像と音声を無劣化で結合中（FFmpeg）..."),
    "自动切换安全通道重试中..." to listOf("正在切換安全通道並重試...", "Retrying through the alternate secure connection...", "別の安全な接続で再試行中..."),
    "下载音频数据" to listOf("下載音訊資料", "Downloading audio data", "音声データをダウンロード中"),
    "准备极速下载..." to listOf("準備極速下載...", "Preparing high-speed download...", "高速ダウンロードを準備中..."),
    "切换官方 MP4 直链通道..." to listOf("切換官方 MP4 直接連結通道...", "Switching to official MP4 direct channel...", "公式 MP4 直接チャネルに切り替え中..."),
    "封装 MP4 格式..." to listOf("封裝 MP4 格式...", "Muxing MP4 container...", "MP4 コンテナに格納中..."),
    "正在下载插件媒体…" to listOf("正在下載插件媒體…", "Downloading plugin media…", "プラグインメディアをダウンロード中…"),
    "正在下载插件音轨…" to listOf("正在下載插件音軌…", "Downloading plugin audio track…", "プラグイン音声トラックをダウンロード中…"),
    "正在下载插件音频…" to listOf("正在下載插件音訊…", "Downloading plugin audio…", "プラグイン音声をダウンロード中…"),
    "正在合并插件音视频轨…" to listOf("正在合併插件影音軌…", "Merging plugin video and audio tracks…", "プラグイン映像・音声トラックを結合中…"),
    "正在处理 GIF 动图…" to listOf("正在處理 GIF 動圖…", "Processing GIF animation…", "GIF アニメーションを処理中…"),
    "正在提取插件音轨…" to listOf("正在擷取插件音軌…", "Extracting plugin audio track…", "プラグイン音声トラックを抽出中…"),
    "正在剥离音轨…" to listOf("正在移除音軌…", "Stripping audio track…", "音声トラックを除去中…"),
    "正在封装容器…" to listOf("正在封裝容器…", "Muxing container…", "コンテナに格納中…"),
    "正在转码导出音频…" to listOf("正在轉碼匯出音訊…", "Transcoding and exporting audio…", "音声を変換して書き出し中…"),
    "插件媒体来源已过期，正在重新解析…" to listOf("插件媒體來源已過期，正在重新解析…", "Plugin media source expired; re-analyzing…", "プラグインのメディア元が期限切れのため再解析中…"),
    "媒体直链失效，正在通过插件刷新…" to listOf("媒體直接連結失效，正在透過插件重新整理…", "Direct media link expired; refreshing via plugin…", "直接リンクが無効のためプラグインで更新中…"),
)

private val remuxFormatRegex = Regex("^正在封装为\\s+([A-Za-z0-9]+)[…\\.]{1,3}$")
private val exportFormatRegex = Regex("^正在导出\\s+([A-Za-z0-9]+)[…\\.]{1,3}$")

fun AppStrings.progressText(value: String): String {
    val index = when (this) { ZhHantStrings -> 0; EnStrings -> 1; JaStrings -> 2; else -> return value }
    progressCopies[value]?.get(index)?.let { return it }
    remuxFormatRegex.matchEntire(value)?.let { m ->
        val fmt = m.groupValues[1]
        return when (index) {
            0 -> "正在封裝為 $fmt…"
            1 -> "Muxing as $fmt…"
            else -> "$fmt 形式に格納中…"
        }
    }
    exportFormatRegex.matchEntire(value)?.let { m ->
        val fmt = m.groupValues[1]
        return when (index) {
            0 -> "正在匯出 $fmt..."
            1 -> "Exporting $fmt..."
            else -> "$fmt を書き出し中..."
        }
    }
    return value
}
