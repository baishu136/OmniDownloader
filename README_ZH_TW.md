<div align="center">

# OmniDownloader

<p>
  <a href="README.md">English</a> •
  <a href="README_ZH.md">简体中文</a> •
  <a href="README_ZH_TW.md">繁體中文</a> •
  <a href="README_JA.md">日本語</a>
</p>

[![Release](https://img.shields.io/github/v/release/baishu136/OmniDownloader?color=blue&label=Release)](https://github.com/baishu136/OmniDownloader/releases)
[![Android](https://img.shields.io/badge/Android-Jetpack%20Compose-green.svg)](app)
[![iOS](https://img.shields.io/badge/iOS-SwiftUI%20Native-orange.svg)](OmniDownloader-iOS)
[![Windows](https://img.shields.io/badge/Windows-WinUI%203%20%2B%20Web-blue.svg)](windows)
[![License](https://img.shields.io/badge/License-MIT-orange.svg)](LICENSE)

<p align="center">
  <img src="docs/images/screenshot.jpg" alt="OmniDownloader 主介面截圖" />
</p>

<p align="center">
  <img src="docs/images/screenshot-rules.jpg" alt="OmniDownloader Windows 下載規則介面" />
</p>

**面向個人離線歸檔與素材整理的跨平台本機多媒體下載工具。**  
涵蓋 **Windows 原生桌面端（含本機 Web 服務）**、**Android 原生端** 與 **iOS 原生端**，所有解析、混流與轉碼均在本機完成，不依賴第三方雲端解析伺服器。

</div>

---

## 軟體定位

OmniDownloader 並非簡單的命令列外殼，而是圍繞**本機直連、真實規格校驗與多端原生體驗**打造的個人影音歸檔工具：

- **原生擷取 + 通用後備**：針對常見國內外影音與圖文平台撰寫原生解析適配器，Windows 與 Android 同時內建 `yt-dlp` 涵蓋 1,600+ 站點，並輔以內建瀏覽器擷取以應對動態載入頁面。
- **嚴格內容校驗**：核對目標作品 ID（拒絕以推薦流取代原內容），匯出前透過媒體探測校驗實際解析度、音軌與檔案完整性；不會靜默降低使用者指定的畫質或編碼要求，匯出失敗時保留已驗證快取，免重新下載即可重試。
- **資料與憑證本機化**：各平台瀏覽器工作階段與 Cookie 獨立隔離，並採用系統級加密儲存（Windows DPAPI / iOS 鑰匙串 / Android 本機儲存），介面不回傳明文憑證。

---

## 平台形態與支援範圍

| 平台 | 執行環境 | 核心技術棧 | 特點與取得方式 |
| :--- | :--- | :--- | :--- |
| **Windows 桌面整合版** | Windows 10 / 11 (x64) | .NET 8 WinUI 3 + Python FastAPI + 內建 FFmpeg / Deno | 免安裝解壓即用，內建下載規則引擎、迷你視窗、影音／圖片檢視器及 WebView2 輔助擷取；可選開啟本機 Web UI · [Latest Release](https://github.com/baishu136/OmniDownloader/releases/latest) · [Windows 說明](windows/README.md) |
| **Windows 獨立 Web 版** | Windows 本機瀏覽器 | 輕量 Win32 系統匣程序 + FastAPI Web 服務 + 內建 FFmpeg | 預設監聽 `127.0.0.1:58000`，與桌面用戶端共用設定、佇列與加密憑證，可透過 [CLI 工具](agent-harness/OMNIDOWNLOADER.md) 呼叫本機 API · [Latest Release](https://github.com/baishu136/OmniDownloader/releases/latest) |
| **Android 原生版** | Android 8.0+ | Kotlin + Jetpack Compose + 內建 Python / yt-dlp / FFmpeg | 原生前景下載服務、多執行緒分段下載、內建 WebView 擷取與中轉站輔助 · [下載最新 APK](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_LATEST.apk) |
| **iOS 原生版** | iPhone / iPad (iOS 15.0+) | Swift 5.9 + SwiftUI + FFmpegKit (`libavformat`) | 原生支援 B 站、抖音、X、Pixiv、微博及 WebKit 擷取與相簿匯出；不含 Python/yt-dlp 執行環境，需自行簽名安裝 · [編譯與側載指南](OmniDownloader-iOS/README_IOS.md) |

---

## 核心功能

### 1. 多平台影音與圖文解析
- **國內平台**：
  - **Bilibili**：單一影片、多 P 分集與合輯辨識，支援 4K / 1080P60 DASH 音畫分離流及 AVC/HEVC/AV1 編碼篩選，支援 WBI 簽章與獨立登入狀態。
  - **抖音 / 快手 / 小紅書 / 微博 / 小黑盒**：支援短連結與分享口令正規化、無浮水印影片與原圖筆記擷取；抖音在介面受限時可透過本機瀏覽器自動補全更高畫質來源。
- **國際平台**：
  - **YouTube / TikTok**：支援最高 4K 串流、Shorts 與圖文貼文擷取。
  - **X (Twitter) / Instagram / Facebook / Pixiv / Reddit / Pinterest**：支援多影片、高畫質原圖批次預覽與打包；支援 Pixiv Ugoira 原始影格（`ZIP` / `MP4` / `GIF`）及 X / Pixiv 創作者主頁批次抓圖。
- **通用站點與輔助擷取**：Windows 與 Android 內建 `yt-dlp` 後備；面對強互動或登入驗證頁面，可透過內建瀏覽器媒體嗅探或自訂中轉站完成擷取。

### 2. 匯出模式與本機轉碼
- **影片匯出**：音畫合流（`MP4` 串流複製無損混流）、僅純視訊畫面（剝離音軌便於剪輯）、HDR 串流標示。
- **音訊擷取**：直接擷取或轉碼為 `MP3`、`M4A`、`FLAC`、`OPUS`。
- **動圖與圖文**：基於 FFmpeg 的 `GIF` ↔ `MP4` 雙向調色盤轉換與格式校驗；圖文原圖篩選、燈箱預覽與 ZIP 打包；支援單獨或伴隨儲存高畫質封面。
- **硬體加速**：Windows 端支援可選 GPU 硬體編碼加速。

### 3. 批次佇列與自動化下載規則
- **批次處理**：支援多連結／混合文字自動擷取、TXT 檔案匯入、自動去重與合輯分組進度卡。
- **下載規則引擎（Windows）**：支援依平台、網域、URL 模式（包含 / 萬用字元 / 正規表示式）、媒體類型、標題／作者關鍵字及長度條件比對，自動觸發「直接下載 / 僅解析 / 確認 / 忽略」，並依規則控制畫質回退、同名處理（重新命名 / 跳過 / 覆寫）以及影片、圖片（含 GIF）、音訊的分類儲存目錄。

### 4. 工作階段隔離、網路代理與介面體驗
- **帳號與代理**：支援依平台隔離的內建瀏覽器登入及 Netscape `cookies.txt` 匯入；支援自訂 HTTP / HTTPS / SOCKS5 代理與連通性測試。
- **桌面體驗與多語系**：Windows 端支援自訂主題強調色與多種 Fluent 視窗材質（Default / Solid / Frosted Glass / Liquid Glass / Monochrome Halftone），並同步至配套 Web UI；全端內建 **繁體中文、简体中文、English、日本語** 四語介面。

---

## 快速取得與文件

- **Android 最新安裝包**：[`OmniDownloader_LATEST.apk`](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_LATEST.apk)
- **Windows 桌面整合版 / 獨立 Web 版**：前往 [GitHub Latest Release](https://github.com/baishu136/OmniDownloader/releases/latest) 下載免安裝包與 `SHA256SUMS.txt`
- **各端詳細文件**：[Windows 端說明](windows/README.md) · [WinUI 3 工程文件](windows/winui3/README.md) · [iOS 編譯與側載指南](OmniDownloader-iOS/README_IOS.md) · [本機 CLI 說明](agent-harness/OMNIDOWNLOADER.md)
- **完整原始碼封存**：[`OmniDownloader_Source_LATEST.zip`](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_Source_LATEST.zip)

---

## 邊界與限制

- 最高可下載畫質取決於目標作品目前工作階段實際可存取的媒體串流，不等同於平台原始上傳母帶。
- 本專案不繞過任何平台的會員、付費／充電權益、地區限制或 DRM 保護。
- 涉及風控驗證碼或強互動登入的頁面，仍需使用者於內建瀏覽器或隔離登入視窗中手動完成驗證。

---

## ☕ 贊助與支持

如果您覺得本專案對您有所幫助，歡迎贊助支持作者！您的支持是持續維護與迭代的最大動力。

- **愛發電**：[https://afdian.com/a/BaiShu123987](https://afdian.com/a/BaiShu123987)
- **贊賞碼**（掃碼贊賞）：

<p align="center">
  <img src="docs/images/sponsor_wechat.jpg" width="240" alt="微信贊賞碼" />
  <img src="docs/images/sponsor_alipay.jpg" width="240" alt="支付寶贊賞碼" />
</p>

---

## 📄 開源協議與免責聲明

本專案遵循 [MIT License](LICENSE) 開源協議，僅供程式學習與個人影音離線歸檔使用。所解析與下載內容之著作權歸原平台及原作者所有，請遵守相關平台服務條款與當地法律法規。
