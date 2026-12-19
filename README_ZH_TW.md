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
  <img src="docs/images/screenshot.jpg" alt="OmniDownloader 主畫面截圖" />
</p>

<p align="center">
  <img src="docs/images/screenshot-rules.jpg" alt="OmniDownloader Windows 下載規則介面" />
</p>

</div>

---

## 功能闡述

**OmniDownloader** 是一款功能強大的新晉跨平台串流媒體下載工具，致力於提供更便利、更全面的下載服務與流暢的原生用戶端體驗。軟體原生支援 **Android、iOS、Windows**；如需 **macOS** 版本，可參考儲存庫原始碼自行打包編譯。

- **多平台解析與擷取**：原生適配 Bilibili（4K/1080P60 DASH、多 P 合集）、抖音、快手、小紅書、微博、小黑盒、YouTube、TikTok、X (Twitter)、Instagram、Facebook、Pixiv（含 Ugoira 與創作者主頁批次抓圖）、Reddit、Pinterest；Windows 與 Android 內建 `yt-dlp` 涵蓋 1,600+ 網站，並支援內建瀏覽器媒體擷取與中轉站輔助。
- **多樣化匯出與轉碼**：支援 `MP4` 影音無損混流、純影片畫面、`MP3`/`M4A`/`FLAC`/`OPUS` 音訊提取、`GIF` ↔ `MP4` 雙向轉換、HDR 標示、原圖與高畫質封面儲存及圖文 ZIP 打包。
- **批次佇列與下載規則**：支援多連結/TXT 匯入、自動去重與合集分組進度；Windows 端內建下載規則引擎，可依平台、URL、標題/作者關鍵字及片長自動執行下載、畫質回退、重名處理與分類資料夾儲存。
- **帳號隔離與本機安全**：支援依平台隔離的內建瀏覽器登入及 Netscape `cookies.txt` 匯入，憑證採本機加密儲存（Windows DPAPI / Android Keystore AES-GCM / iOS 鑰匙圈）；支援 HTTP/HTTPS/SOCKS5 代理伺服器；全端提供簡中、繁中、English、日本語四語介面。

---

## 下載與支援的作業系統

- **GitHub 官方發佈頁**：[https://github.com/baishu136/OmniDownloader/releases/latest](https://github.com/baishu136/OmniDownloader/releases/latest)
- **Windows x64 免安裝版** [OmniDownloader 1.0.0](https://github.com/baishu136/OmniDownloader/releases/tag/v1.0.0)
- **Android 最新安裝包**：[OmniDownloader\_LATEST.apk](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_LATEST.apk)
- **完整原始碼歸檔**：[OmniDownloader\_Source\_LATEST.zip](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_Source_LATEST.zip)

| 平台 | 系統需求 | 取得與說明 |
| :--- | :--- | :--- |
| **Android** | Android 8.0 及以上 | 下載最新 APK 直接安裝 |
| **Windows** | Windows 10 / 11，64 位元 | 前往 Latest Release 下載整合可攜包，解壓縮即可使用（[Windows 說明](windows/README.md)） |
| **iOS** | iOS 15.0 及以上 | 需自行簽章或側載安裝（[iOS 編譯與側載指南](OmniDownloader-iOS/README_IOS.md)） |
| **Web（1.7.65 及以下）** | 透過配套服務使用瀏覽器存取 | 整合包內建或下載獨立背景包，預設監聽 `127.0.0.1:58000` |

---

## 常見問題

### 快速排查

遇到解析失敗、下載異常或軟體無法正常執行時，建議優先嘗試以下步驟：

1. 將 OmniDownloader 更新至最新版本。
2. 檢查並更新 `yt-dlp` 等下載元件（若用戶端提供元件更新功能）。
3. 確認原始連結可在瀏覽器中正常開啟與播放。
4. 檢查網路連線及代理伺服器設定。
5. 對於需要登入的平台，檢查 Cookie 是否仍有效。
6. 檢查裝置剩餘儲存空間及下載資料夾權限。
7. 重新啟動軟體並重新解析連結。

若問題依然存在，請保留完整錯誤訊息以便排查或回報。

<details>
<summary><strong>1. 解析與下載異常</strong></summary>

#### 提示 `Unsupported URL`
表示目前解析器無法識別或處理該連結。
- 使用作品詳情頁的完整連結。
- 將短連結在瀏覽器開啟後，複製跳轉後的完整網址。
- 避免直接輸入搜尋頁、不支援的個人主頁或集合頁面。
- 更新 `yt-dlp`。
- 若仍無法識別，請提交連結與錯誤日誌。

#### 提示 `No video formats found`
表示解析器未取得可下載的媒體格式。常見原因包含：影片需登入存取、Cookie 已過期、平台介面變更、地區或帳號限制、內容尚未處理完成、下載元件不相容。
1. 確認原影片可正常播放。
2. 更新 `yt-dlp`。
3. 依平台需求重新登入或匯入有效 Cookie。
4. 更換可正常連線該平台的網路。
5. 嘗試解析同平台其他公開影片；若僅特定影片失敗，通常與該作品的存取條件或格式有關。

#### 提示 `HTTP Error 403: Forbidden`
伺服器拒絕了目前請求，可能與身分驗證、IP 風控、暫時媒體網址失效或平台限制有關。
- 重新解析連結，勿反覆重試舊任務中的暫時媒體網址。
- 更新下載元件並檢查 Cookie 是否有效。
- 確保瀏覽器與 OmniDownloader 使用一致且穩定的網路環境。
- 降低同時解析與下載的任務數量。

#### 提示 `HTTP Error 429: Too Many Requests`
請求過於頻繁，觸發了平台限流。
- 暫停批次任務，降低同時下載與解析數量。
- 等待限制解除，避免短時間內重複送出相同連結。

#### 提示 `HTTP Error 404` 或 `410`
目標資源可能已刪除、網址失效或不再公開。請重新取得原始作品連結並確認內容仍然存在。

#### 解析成功，但下載失敗
解析與下載屬於不同階段。即使已取得標題、封面與格式資訊，實際下載時仍可能因 CDN 無法連線、媒體網址過期、權限變更、目錄無法寫入或影音合併元件異常而失敗。請重新解析並下載，同時檢查網路、儲存權限與錯誤日誌。

#### 下載進度長時間停留在 0%
可能正在建立連線、取得媒體網址、等待任務佇列或重新連線。建議檢查網路狀態、減少並行任務、暫停其他高頻寬軟體，或取消異常任務後重新解析。

#### 為什麼下載速度很慢？
下載速度主要取決於平台伺服器及 CDN、本機網路品質、代理節點品質、平台限速、下載併發數與儲存裝置效能。可嘗試更換網路、減少並行任務或適當調整下載參數。提高執行緒數不一定能提速，反而可能觸發限流。

#### 下載中斷後能否繼續？
取決於平台、媒體類型、暫存檔是否保留及伺服器是否支援續傳。部分一般檔案可續傳，但分段媒體、已失效的網址或已進入轉碼階段的任務可能需要重新下載。請勿於任務完成前手動刪除暫存檔。

#### 更新軟體後依然無法下載
軟體版本與解析元件版本不完全相同。若用戶端提供元件管理，請同步檢查 `yt-dlp`、`yt-dlp-ejs`、`FFmpeg` 等元件。平台臨時調整介面時，即使已更新最新版，仍可能需要等待上游解析器或用戶端適配。

</details>

<details>
<summary><strong>2. Cookie 與登入工作階段</strong></summary>

#### 什麼是 Cookie？
Cookie 是網站用於保存登入工作階段、身分驗證與存取狀態的資料。部分平台允許直接下載公開影片，但高畫質、年齡限制或受限資源需要登入；Cookie 可讓下載元件在受支援的情況下重複使用登入狀態。

#### 哪些平台可能需要 Cookie？

| 平台 | 常見需要登入的情況 |
| :--- | :--- |
| Bilibili | 高畫質、高影格率及部分受限內容 |
| YouTube | 身分驗證及部分受限內容 |
| Instagram | 登入驗證、存取頻率限制 |
| X / Twitter | 帳號驗證及部分媒體 |
| TikTok | 部分內容及存取驗證 |
| 抖音 | 部分介面及登入驗證 |
| 小紅書 | 部分筆記及介面驗證 |
| 快手 | 部分作品及帳號驗證 |
| Facebook | 需要登入存取的內容 |
| Pixiv | 部分作品及受限內容 |

> 並非所有平台或所有作品都必須設定 Cookie。

#### 如何設定 Cookie？
不同用戶端支援的方式略有差異，常見方式如下：
- 透過用戶端隔離登入視窗（Windows 獨立 Edge / WebView2、Android WebView、iOS WKWebView）登入對應平台。
- 手動匯入 Netscape 格式的 `cookies.txt` 檔案。
- 對 Bilibili 使用掃碼登入或 `SESSDATA` 快速設定。

#### Cookie 檔案應使用什麼格式？
若用戶端要求匯入 `cookies.txt`，需為標準 **Netscape Cookie 檔案格式**。一般 JSON、網頁原始碼或僅改副檔名的文字檔皆無法使用。請確認檔案屬於對應平台且工作階段仍有效。

#### 為什麼已經登入，仍提示需要登入？
常見原因：登入視窗工作階段未正確保存同步、Cookie 已過期或遭撤銷、匯出不完整、匯入至錯誤平台、登入與下載使用不同網路環境，或平台要求額外安全驗證。請重新登入並保存工作階段後重新解析。

#### Cookie 為什麼會自動失效？
帳號登出、修改密碼、裝置或網路環境變動、工作階段自然過期或觸發安全驗證時，平台皆可能撤銷登入狀態。Cookie 並非永久有效。

</details>

<details>
<summary><strong>3. 畫質、格式與媒體處理</strong></summary>

#### 為什麼無法下載 1080P、2K 或 4K？
OmniDownloader 僅能取得平台實際提供且目前工作階段可存取的媒體串流。最高畫質受原片解析度、平台轉碼規格、帳號權限、影片編碼格式、平台介面及解析器支援度限制。請使用有效登入狀態重新解析並查看可用格式。

#### 為什麼下載畫質與官方用戶端顯示不一致？
官方用戶端與第三方解析器可能使用不同的媒體介面、編碼策略與權限，官方用戶端顯示的畫質不代表第三方介面必然提供相同串流。

#### OmniDownloader 會自動提升影片畫質嗎？
不會憑空增加原片不存在的細節。如需保留原始畫質，請選擇原始串流與無損封裝，避免不必要的重新編碼。

#### 為什麼下載的影片沒有聲音？
可能選擇了純影片格式，或音訊合併失敗。請選擇影音合併模式、檢查 `FFmpeg` 是否正常、重新下載合併，並使用支援該編碼的播放器。

#### 為什麼下載的影片和音訊分成兩個檔案？
部分平台採用 DASH 影音分離傳輸，高畫質影片需分別下載視訊與音訊串流再由 `FFmpeg` 合併。若最終保留兩個檔案，請檢查合併階段是否報錯。

#### 為什麼 MP4 檔案無法播放？
MP4 僅為封裝容器，內部可能包含 HEVC、AV1 等部分裝置不支援的編碼，或尚未完成合併。建議使用支援該編碼的播放器，或於需要時轉碼為 H.264 + AAC。

#### 為什麼下載的 FLAC 仍非無損音質？
將原本有損壓縮的音訊轉為 FLAC 無法還原已遺失的聲音資訊；輸出無損格式不代表原始音源本身為無損。

#### 為什麼轉換後的 GIF 檔案很大？
GIF 壓縮效率遠低於現代影片編碼。可透過降低解析度、降低影格率、縮短長度或減少色彩數量來縮小體積，或於相容情境改用 MP4。

#### 為什麼下載的檔案仍有浮水印？
無浮水印下載仰賴平台提供的無浮水印串流。若浮水印已直接嵌進原始畫面，一般下載無法去除。

#### 為什麼 HDR 影片顏色異常？
通常是播放器、螢幕或作業系統不支援該 HDR 格式或缺少正確色調對應。建議使用支援 HDR 的播放環境，或轉換為 SDR 播放。

#### 提示 `Requested format is not available`
所選格式可能已失效或目前登入狀態無權存取。請重新解析連結並從最新可用格式中選擇。

#### 提示 `FFmpeg not found` 或合併失敗
請檢查 `FFmpeg` 元件是否完整、是否遭防毒軟體隔離，以及輸出資料夾是否可寫入。若用戶端支援元件修復或更新，可優先使用。

</details>

<details>
<summary><strong>4. 網路與代理伺服器</strong></summary>

#### 為什麼瀏覽器可以播放，OmniDownloader 卻無法下載？
瀏覽器與下載引擎可能使用不同的代理伺服器、DNS 設定、登入狀態、請求方式或媒體 CDN。請檢查軟體網路設定及代理規則是否涵蓋對應程序。

#### 如何設定代理伺服器？
若目標平台無法直連，請於設定中填入正確的代理位址與連接埠。注意區分 HTTP 代理、SOCKS5 代理、系統代理與 TUN 模式，切勿誤填代理軟體的管理介面連接埠。

#### 為什麼部分地區平台可下載，海外平台卻不行？
各平台的伺服器、CDN 與存取條件不同，請確認目前網路與代理可正常存取目標平台及其媒體伺服器。

</details>

<details>
<summary><strong>5. 用戶端執行問題（Android / Windows）</strong></summary>

#### 軟體啟動後出現白畫面（Android）
部分裝置可能首次啟動正常、再次啟動出現白畫面。建議先重啟並更新至最新版；若每次都需清除資料，請回報裝置型號、系統版本與重現步驟。

#### 切換至背景後下載自動停止 / 鎖定螢幕後降速（Android）
部分 Android 系統會限制背景程式或啟用省電／Wi-Fi 休眠策略（vivo、iQOO、小米、OPPO 等入口不同）。建議將 OmniDownloader 加入電池最佳化白名單、允許背景執行與通知權限，下載大檔時避免手動清除背景。

#### 下載時手機發熱或耗電較高
高速傳輸、影音合併與轉碼（特別是高解析度轉碼與 GIF 轉換）耗用較多運算資源，可降低併發任務並避免不必要的轉碼。

#### 軟體提示無法連線本機服務（Windows）
Windows 用戶端透過本機核心服務處理解析、下載與任務管理，可能因服務啟動失敗、連接埠遭佔用、背景程序異常退出、元件缺失或防火牆／防毒軟體攔截所致。
1. 完全結束 OmniDownloader，並在工作管理員確認無殘留程序。
2. 重新啟動軟體並檢查本機服務設定與連接埠（預設 `127.0.0.1:58000`）。
3. 必要時重新解壓縮完整發佈包。

#### 內建瀏覽器無法啟動或顯示空白（Windows）
Windows 內建輔助瀏覽器依賴 `WebView2`，隔離登入視窗依賴本機 Microsoft Edge。請確認 `WebView2 Runtime` 與 Edge 已安裝、Windows 已更新、代理設定適用且元件完整。

#### 視窗透明背景異常（Windows）
不同 Windows 版本、顯示卡驅動、系統透明效果設定及桌面擷取權限皆可能影響材質（不支援的環境會自動回退）。建議更新驅動、檢查透明效果與擷取權限、重新切換材質或暫時使用預設／純色背景。

#### 下載檔案無法刪除或移動
檔案可能正被下載引擎、`FFmpeg`、內建／外部播放器或預覽程式佔用，請先停止任務或關閉預覽再操作。

#### 更新軟體會刪除原有檔案嗎？
正常更新不會主動刪除保存在獨立下載資料夾中的既有檔案。

</details>

<details>
<summary><strong>6. 平台特有問題</strong></summary>

- **Bilibili**
  - **無法選擇 1080P60、1080P+ 或 4K**：檢查登入狀態與帳號權限，重新設定有效工作階段後解析。
  - **合集或分 P 解析不完整**：使用完整影片詳情頁連結，並檢查合集與分 P 選擇設定。
  - **合集封面與實際分 P 不一致**：可能為封面對應異常，可暫時單獨下載正確封面並提交連結回報。
  - **無法連線 `api.bilibili.com`**：檢查網路、DNS 及代理設定。
- **YouTube**
  - **`Sign in to confirm you're not a bot`**：平台要求身分驗證，請更新元件並檢查合法登入工作階段與網路環境。
  - **無法取得部分影片格式**：檢查 `yt-dlp`、`yt-dlp-ejs` 與 JS 執行環境是否完整（Windows 端為內建 `Deno`，Android 端為內建 `QuickJS`）。
  - **`PO Token` 或 `SABR` 相關警告**：與平台驗證或傳輸機制變動有關，請更新元件並參考 `yt-dlp` 官方說明。
  - **直播無法下載**：取決於直播狀態與解析器支援度，可於直播結束產生回放後再試。
- **抖音 / 快手 / 小紅書 / TikTok**
  - **分享連結無法識別**：先於瀏覽器開啟短連結，再複製跳轉後的完整作品網址。
  - **無法下載最高畫質**：平台介面可能僅對目前解析方式開放部分畫質。
  - **圖集解析失敗或數量不完整**：可能與作品類型、登入狀態或介面變更有關，請更新軟體後重試。
- **Instagram / Facebook / X**
  - **提示無可用影片格式**：檢查作品是否公開、是否需登入及 Cookie 是否有效。
  - **同一平台連結突然全部失敗**：可能為介面更新、風控驗證或暫時限流，請更新解析元件並以其他公開作品測試。
  - **圖文作品僅取得部分媒體**：不同類型圖文集合介面不同，解析器暫無法完整覆蓋所有資源。
- **Pixiv**
  - **圖片無法下載**：確認作品可正常存取及登入帳號權限。
  - **動圖無法直接存為影片或 GIF**：Pixiv 動圖以影格序列與時間資料儲存，需額外轉換，請確認用戶端支援與 `FFmpeg` 正常。

</details>

<details>
<summary><strong>7. 下載元件與更新</strong></summary>

- **`yt-dlp` 是什麼？**  
  OmniDownloader 使用的開源媒體解析與下載元件之一，負責識別受支援網站、取得媒體資訊及執行部分下載任務（部分平台採用用戶端專用解析器）。專案位址：[yt-dlp](https://github.com/yt-dlp/yt-dlp) · [yt-dlp-nightly-builds](https://github.com/yt-dlp/yt-dlp-nightly-builds)。
- **`FFmpeg` 是什麼？**  
  用於影音合併、格式轉換、音訊提取、影片轉碼、GIF 與影片互轉及封裝處理。專案位址：[FFmpeg](https://github.com/FFmpeg/FFmpeg)。
- **`Deno` / `QuickJS` 是什麼？**  
  JavaScript 執行環境（Windows 端內建 `Deno`，Android 端內建 `QuickJS`），配合 `yt-dlp-ejs` 處理 YouTube 等平台的 JS 驗證挑戰，本身並非獨立下載器。
- **`yt-dlp` Stable 與 Nightly 差異**

  | 版本 | 特點 |
  | :--- | :--- |
  | **Stable** | 正式發佈版本，穩定性較高（用戶端內建更新預設拉取穩定版） |
  | **Nightly** | 更新頻繁，較早包含平台相容性修復，但亦可能引入新問題 |

- **為什麼有時更新 `yt-dlp` 仍無法解決問題？**  
  不同平台採用不同解析方案；若問題出在用戶端專用解析器、工作階段管理、檔案合併或介面邏輯，僅更新 `yt-dlp` 未必生效。

</details>

<details>
<summary><strong>8. 其他常見問題</strong></summary>

- **支援清單包含某平台，為何仍下載失敗？**  
  支援某平台不代表涵蓋該平台所有內容類型、連結格式、畫質與權限，相容性亦會隨平台介面變動。
- **是否支援 DRM 加密內容？**  
  不支援直接下載或解密受 DRM 保護的內容，僅用於取得使用者具存取與下載權限的資源。
- **下載是否必須經過第三方伺服器？**  
  本機解析與下載由用戶端與核心引擎直接處理；僅在主動啟用第三方中轉或代理時，請求才會經過對應服務。
- **是否需要付費？**  
  OmniDownloader 為開源專案，透過官方 GitHub 儲存庫免費取得，無需購買序號。第三方平台會員費用與本專案無關。
- **是否支援所有網站？**  
  不支援所有網站，實際相容性取決於內建解析器、`yt-dlp` 支援度與目標網站存取限制。

</details>

---

## 常見報錯與排查指南

<details>
<summary><strong>0. OmniDownloader 內建錯誤碼</strong></summary>

| 錯誤碼 | 含義 | 排查方法 |
| :--- | :--- | :--- |
| `[AUTH_REQUIRED]` | 需要登入或授權 | 登入對應平台或匯入有效 Cookie 後重新解析 |
| `[COOKIE_INVALID]` | Cookie 檔案無效或無法讀取 | 確認為標準 Netscape 格式，重新登入或匯出匯入 |
| `[CHALLENGE_REQUIRED]` | 觸發風控驗證碼或人機驗證 | 於內建瀏覽器或官方頁面完成驗證後重試 |
| `[BROWSER_ASSIST_REQUIRED]` | 頁面無公開直連媒體 | 於內建瀏覽器開啟並播放目標內容後擷取 |
| `[MEDIA_ID_MISMATCH]` | 平台未回傳目標作品 | 拒絕誤下推薦影片，請檢查原連結或登入後重試 |
| `[MEDIA_UNCONFIRMED]` | 未取得有效媒體串流 | 重試、驗證工作階段或更新解析元件 |
| `[PREVIEW_ONLY]` | 僅取得試看內容 | 檢查目標影片的會員或付費權益 |
| `[ACCESS_DENIED]` | 目前帳號無權存取 | 確認作品權限與目前登入帳號 |
| `[QUALITY_UNAVAILABLE]` | 所選畫質或編碼不可用 | 重新解析並從目前可用格式中選擇 |
| `[SOURCE_EXPIRED]` | 暫時媒體網址已過期 | 重新解析連結取得新網址 |
| `[RATE_LIMITED]` | 請求過於頻繁觸發限流 | 暫停批次任務、降低併發並稍後重試 |
| `[PROXY_ERROR]` | 代理連線或交握失敗 | 核對代理協定／連接埠，使用系統 VPN 時可留空應用代理 |
| `[NETWORK_ERROR]` | 網路連線失敗 | 檢查網路、DNS 及防火牆 |
| `[CONTENT_UNAVAILABLE]` | 內容已刪除、私密或受限 | 於瀏覽器確認作品仍可正常存取 |
| `[NO_MEDIA]` | 非受支援的影片／音訊內容 | 確認連結指向具體作品，圖文內容請使用圖文匯出 |
| `[EXTRACTOR_CHANGED]` | 平台結構或介面已變更 | 更新軟體及 `yt-dlp` 元件，或提交 Issue |
| `[ENGINE_UNAVAILABLE]` | 下載引擎元件缺失或不相容 | 檢查發佈包完整性或修復／更新元件 |
| `[POSTPROCESS_FAILED]` | 影音合併或轉碼失敗 | 檢查 FFmpeg 元件與磁碟空間，查看完整日誌 |
| `[EXPORT_FAILED]` | 成品寫入或匯出失敗 | 檢查目錄權限、磁碟空間及檔名長度，更換目錄重試 |

</details>

<details>
<summary><strong>1. 網路連線類錯誤</strong></summary>

| 錯誤關鍵字 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `Connection timed out` | 連線逾時 | 檢查網路、代理及防火牆 |
| `Read timed out` | 伺服器回應逾時 | 更換網路、降低下載併發數 |
| `Connection refused` | 目標服務拒絕連線 | 檢查代理連接埠及本機服務 |
| `Connection reset by peer` | 連線遭遠端伺服器重設 | 檢查網路穩定性，重新解析 |
| `RemoteDisconnected` | 伺服器提前中斷連線 | 降低請求頻率，重新嘗試 |
| `Network is unreachable` | 無法存取目標網路 | 檢查網路連線及代理路由 |
| `Failed to establish a new connection` | 無法建立連線 | 檢查代理、DNS、防火牆 |
| `Failed to resolve hostname` | DNS 解析失敗 | 檢查或更換 DNS |
| `getaddrinfo failed` | 網域解析失敗 | 檢查 DNS 與網路設定 |
| `ProxyError` | 代理連線異常 | 檢查代理協定、位址及連接埠 |
| `SSLError` | SSL/TLS 連線異常 | 檢查系統時間、憑證及代理 |
| `Certificate verify failed` | SSL 憑證驗證失敗 | 更新系統憑證，檢查 HTTPS 攔截 |
| `IncompleteRead` | 資料傳輸不完整 | 更換穩定網路，重新下載 |
| `Unexpected EOF` | 資料傳輸意外結束 | 檢查網路，重新解析下載 |

</details>

<details>
<summary><strong>2. HTTP 狀態碼錯誤</strong></summary>

| 錯誤關鍵字 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `HTTP Error 400` | 請求參數異常 | 更新解析元件，檢查 Cookie 格式 |
| `HTTP Error 401` | 身分驗證失敗 | 重新登入或匯入有效 Cookie |
| `HTTP Error 403` | 存取遭拒 | 檢查登入權限、網路環境及媒體網址有效性 |
| `HTTP Error 404` | 資源不存在 | 檢查原始連結，重新解析 |
| `HTTP Error 410` | 資源已移除 | 確認資源是否仍存在 |
| `HTTP Error 416` | 下載範圍無效 | 重新解析，必要時重新下載 |
| `HTTP Error 429` | 請求頻率過高 | 暫停任務，降低併發，等待限制解除 |
| `HTTP Error 451` | 資源受法律限制 | 確認內容存取條件 |
| `HTTP Error 500` | 伺服器內部錯誤 | 稍後再試 |
| `HTTP Error 502` | 閘道異常 | 檢查代理或中轉服務 |
| `HTTP Error 503` | 服務暫時無法使用 | 檢查平台服務狀態 |
| `HTTP Error 504` | 閘道回應逾時 | 更換網路，檢查中轉服務 |

</details>

<details>
<summary><strong>3. 連結與媒體解析錯誤</strong></summary>

| 錯誤關鍵字 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `Unsupported URL` | 連結類型不支援 | 使用完整作品連結，更新解析器 |
| `Invalid URL` | 連結無效或不完整 | 重新複製原始連結 |
| `No video formats found` | 未取得可用媒體格式 | 檢查登入、網路及解析元件 |
| `No suitable extractor` | 無相符解析器 | 更新 `yt-dlp`，檢查平台支援狀況 |
| `Unable to extract` | 媒體資訊擷取失敗 | 更新元件，測試其他同平台連結 |
| `Unable to extract initial data` | 網頁資料擷取失敗 | 檢查登入狀態及平台介面變化 |
| `Failed to parse JSON` | 介面回傳異常資料 | 檢查網路、登入及解析器版本 |
| `JSONDecodeError` | 介面回應無法解析 | 檢查是否回傳驗證頁或錯誤頁 |
| `Video unavailable` | 影片目前無法存取 | 檢查作品狀態與存取權限 |
| `Private video` | 私人影片 | 確認帳號具備存取權限 |
| `This video is not available` | 內容無法使用 | 檢查原始作品與平台限制 |
| `This live event has not started` | 直播尚未開始 | 於直播開始或產生回放後重新解析 |
| `Requested format is not available` | 所選畫質或格式不可用 | 重新解析並重新選擇格式 |
| `No matching formats` | 無符合條件的媒體格式 | 放寬過嚴的畫質或編碼限制 |
| `DRM protected` | 內容受 DRM 保護 | 不屬於一般媒體下載範圍 |

</details>

<details>
<summary><strong>4. Cookie 與身分驗證錯誤</strong></summary>

| 錯誤關鍵字 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `Login required` | 平台要求登入 | 登入對應平台並保存工作階段 |
| `Authentication required` | 缺少身分驗證 | 設定有效 Cookie |
| `Authentication failed` | 身分驗證失敗 | 重新登入並匯入 Cookie |
| `Sign in to confirm you're not a bot` | YouTube 要求驗證 | 完成平台驗證，檢查工作階段及網路 |
| `Sign in to confirm your age` | 年齡限制內容 | 使用符合條件的帳號登入 |
| `Invalid cookies` | Cookie 無效 | 重新取得並匯入 Cookie |
| `Cookies are no longer valid` | 登入工作階段失效 | 重新登入 |
| `does not look like a Netscape format cookies file` | Cookie 檔案格式錯誤 | 匯入正確的 Netscape 格式檔案 |
| `CookieLoadError` / `http.cookiejar.LoadError` | Cookie 檔案解析失敗 | 檢查檔案編碼與 Netscape 格式，重新匯出匯入 |
| `Session expired` | 登入工作階段過期 | 重新登入 |

</details>

<details>
<summary><strong>5. 下載過程錯誤</strong></summary>

| 錯誤關鍵字 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `Unable to download video data` | 媒體資料下載失敗 | 檢查後續具體錯誤訊息 |
| `Unable to download webpage` | 無法取得網頁內容 | 檢查網路、登入狀態及 HTTP 狀態碼 |
| `Unable to download API page` | 平台介面請求失敗 | 檢查網路及解析元件 |
| `ContentTooShortError` | 下載資料不完整 | 更換網路後重新下載 |
| `fragment not found` | 媒體分片不存在 | 重新解析媒體網址 |
| `giving up after retries` | 多次重試均失敗 | 檢查原始錯誤，避免無限重試 |
| `The downloaded file is empty` | 未取得有效媒體資料 | 檢查媒體網址、權限及格式 |
| `Unable to resume` | 無法續傳 | 保留必要檔案後重新建立任務 |
| `Unable to rename file` | 重新命名失敗 | 檢查檔案佔用、路徑及權限 |
| `HTTP Error 403 during download` | 媒體伺服器拒絕存取 | 重新解析並檢查登入與網路 |

</details>

<details>
<summary><strong>6. FFmpeg 與媒體處理錯誤</strong></summary>

| 錯誤關鍵字 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `FFmpeg not found` | FFmpeg 缺失 | 修復或更新 FFmpeg 元件，檢查防毒隔離紀錄 |
| `ffmpeg exited with code 1` | 媒體處理失敗 | 查看完整 FFmpeg 錯誤日誌 |
| `Invalid data found when processing input` | 輸入檔損毀或格式異常 | 重新下載，檢查輸入檔 |
| `moov atom not found` | MP4 檔案不完整或損毀 | 重新下載或檢查封裝過程 |
| `Unknown encoder` | 編碼器不可用 | 檢查 FFmpeg 版本及編譯支援 |
| `Encoder not found` | 缺少指定編碼器 | 更換編碼格式或修復元件 |
| `Decoder not found` | 缺少解碼器 | 更新 FFmpeg |
| `Error initializing output stream` | 輸出編碼參數不相容 | 恢復預設轉碼參數 |
| `Could not write header` | 檔案封裝或寫入失敗 | 檢查輸出格式、編碼及目錄權限 |
| `Error opening output file` | 無法建立輸出檔 | 檢查檔案路徑及寫入權限 |
| `Unable to merge formats` | 影音合併失敗 | 檢查 FFmpeg、暫存檔及磁碟空間 |
| `Conversion failed` | 格式轉換失敗 | 檢查前段具體錯誤日誌 |
| `Cannot allocate memory` | 記憶體配置失敗 | 降低併發數，減少轉碼負載 |

</details>

<details>
<summary><strong>7. 檔案系統與儲存錯誤</strong></summary>

| 錯誤關鍵字 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `Permission denied` | 檔案存取權限不足 | 授權或更換儲存資料夾 |
| `Access is denied` | 系統拒絕存取 | 檢查目錄權限及檔案佔用 |
| `No space left on device` | 儲存空間不足 | 清理磁碟或更換儲存位置 |
| `Disk quota exceeded` | 儲存配額不足 | 檢查磁碟或帳號配額限制 |
| `Read-only file system` | 目標儲存為唯讀狀態 | 更換可寫入資料夾 |
| `FileNotFoundError` | 檔案或目錄不存在 | 檢查儲存路徑及暫存檔 |
| `File name too long` | 檔名或路徑過長 | 縮短檔名與儲存路徑 |
| `Invalid argument` | 路徑或參數不合法 | 檢查檔名及自訂參數 |
| `WinError 32` | 檔案正被佔用 | 關閉播放器或其他相關程式 |
| `WinError 5` | Windows 拒絕存取 | 檢查檔案權限及防毒軟體 |
| `File already exists` | 目標檔案已存在 | 修改檔名或檢查覆蓋設定 |
| `Input/output error` | 儲存裝置讀寫異常 | 檢查磁碟及檔案系統狀態 |

</details>

<details>
<summary><strong>8. Bilibili 特有錯誤</strong></summary>

| 錯誤關鍵字 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `412 Precondition Failed` | 請求觸發平台限制 | 降低請求頻率，檢查登入及網路 |
| `-101` | 未登入 | 重新設定登入工作階段 |
| `-111` | CSRF 校驗失敗 | 重新登入，檢查完整工作階段 |
| `-400` | 請求參數異常 | 更新解析元件 |
| `-403` / `-10403` | 權限不足或地區／版權受限 | 檢查帳號權限與地區限制 |
| `-404` | 資源不存在 | 確認作品狀態 |
| `-412` | 請求受限 | 暫停請求並檢查網路環境 |
| `-509` | 請求頻率過高 | 降低併發與請求頻率 |
| `-352` | 風控或存取驗證 | 於官方頁面完成必要驗證 |
| `Failed to connect to api.bilibili.com` | 無法連線 Bilibili API | 檢查 DNS、網路及代理 |

</details>

<details>
<summary><strong>9. YouTube 特有錯誤</strong></summary>

| 錯誤關鍵字 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `Sign in to confirm you're not a bot` | 平台身分驗證 | 檢查登入狀態及網路 |
| `No supported JavaScript runtime could be found` | 缺少 JS 執行環境 | 檢查 Windows 端 Deno 或 Android 端 QuickJS 元件 |
| `Signature extraction failed` | 影片簽章解析異常 | 更新 `yt-dlp` 與相關元件 |
| `nsig extraction failed` | JS 挑戰處理異常 | 更新 `yt-dlp`、JS 執行環境及 `yt-dlp-ejs` |
| `n challenge solving failed` | JS 挑戰處理失敗 | 檢查 Deno / QuickJS 與 `yt-dlp-ejs` 元件 |
| `PO Token` | 部分格式需額外驗證 | 更新元件，參考上游相容性說明 |
| `SABR` | 平台媒體傳輸方式變更 | 更新 `yt-dlp`，嘗試其他可用格式 |
| `Only images are available for download` | 未取得可用影音串流 | 檢查 JS 執行環境及解析器 |
| `The following content is not available on this app` | 目前解析方式無法存取 | 更新元件，檢查平台存取條件 |

</details>

<details>
<summary><strong>10. Instagram / X / Facebook 特有錯誤</strong></summary>

| 錯誤關鍵字 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `No video formats found` | 未取得媒體格式 | 檢查 Cookie，更新解析器 |
| `Login required` | 需要登入 | 設定有效工作階段 |
| `Rate-limit reached` | 觸發頻率限制 | 暫停任務，降低併發 |
| `This tweet is unavailable` | 貼文無法存取 | 檢查原始連結及存取權限 |
| `Unable to extract media` | 媒體資訊擷取失敗 | 更新元件，檢查作品類型 |
| `Please wait a few minutes before you try again` | 平台暫時限制請求 | 停止重複請求，等待限制解除 |

</details>

<details>
<summary><strong>11. Windows 用戶端執行錯誤</strong></summary>

| 錯誤關鍵字 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `Windows App Runtime` | 發佈包自包含執行階段缺失或損毀 | 重新完整解壓縮官方發佈包，勿單獨移動主程式 |
| `0xc000007b` | 依賴函式庫或架構不相容 | 重新解壓縮完整發佈包，檢查 Visual C++ 執行階段 |
| `0xc0000135` | 缺少必要執行元件 | 重新解壓縮完整發佈包，檢查 .NET 依賴 |
| `DLL not found` | DLL 缺失 | 檢查發佈包完整性及防毒軟體隔離紀錄 |
| `WebView2 Runtime not found` | 缺少瀏覽器執行環境 | 安裝 Microsoft Edge WebView2 Runtime |
| `ModuleNotFoundError` | Python 模組缺失 | 檢查核心引擎完整性，重新解壓縮發佈包 |
| `Address already in use` | 本機服務連接埠遭佔用 | 檢查連接埠（預設 `58000`）及殘留程序 |
| `WinError 10048` | 本機連接埠已被佔用 | 檢查本機服務程序 |
| `WinError 10061` | 本機連線遭拒 | 檢查核心引擎是否啟動 |
| `Failed to start server` | 核心服務啟動失敗 | 查看服務日誌及依賴元件 |

</details>

<details>
<summary><strong>12. Android 用戶端執行錯誤</strong></summary>

| 錯誤關鍵字或現象 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `INSTALL_FAILED_UPDATE_INCOMPATIBLE` | 應用簽章衝突 | 備份資料後移除舊版本 |
| `INSTALL_FAILED_INSUFFICIENT_STORAGE` | 儲存空間不足 | 清理儲存空間 |
| `INSTALL_FAILED_OLDER_SDK` | Android 版本過低 | 檢查最低系統需求（Android 8.0+） |
| `SecurityException` | 系統權限或元件存取異常 | 檢查權限與系統相容性 |
| `EACCES` | 儲存存取遭拒 | 重新授權或選擇儲存資料夾 |
| `ENOSPC` | 儲存空間不足 | 清理裝置儲存空間 |
| `OutOfMemoryError` | 記憶體不足或異常佔用 | 減少併發任務，重新啟動軟體 |
| `ANR` | 應用程式無回應 | 重新啟動並提交重現資訊 |
| `SIGSEGV` | 原生元件存取異常 | 更新軟體並提交當機日誌 |
| 啟動白畫面 | 初始化或持久化狀態異常 | 強制停止、清除快取、更新軟體 |
| 背景下載自動停止 | 系統背景執行限制 | 檢查電池最佳化及背景權限 |

</details>

---

## 問題回報

若上述方法仍無法解決問題，請前往 [GitHub Issues](https://github.com/baishu136/OmniDownloader/issues) 提交回報。

- **建議至少提供**：OmniDownloader 版本、用戶端類型（Android / Windows / iOS / Web）、發生問題的平台與可公開存取的範例連結、完整錯誤日誌。
- **可選補充**：作業系統與版本、裝置型號或硬體配置、`yt-dlp` 等元件版本、是否設定 Cookie 或代理、問題重現步驟、截圖或錄影。

> **隱私提醒**：提交日誌或截圖前請務必去敏，**切勿公開 Cookie、Token、帳號密碼或其他敏感資訊**。

---

## 建置 / 快速開始

各平台詳細建置步驟與依賴說明請參閱對應子目錄文件：

- **Windows（Python 3.12 + .NET 8 / Windows App SDK 1.6）**：詳見 [windows/README.md](windows/README.md) 與 [windows/winui3/README.md](windows/winui3/README.md)
  ```powershell
  # 偵錯本機核心服務
  python -m uvicorn omni_server:app --app-dir windows --host 127.0.0.1 --port 58000

  # 建置並啟動 WinUI 3 用戶端
  powershell -ExecutionPolicy Bypass -File "windows\winui3\build_winui.ps1" -RunApp
  ```
- **Android（Gradle / Android Studio）**：於根目錄執行 `./gradlew assembleDebug` 建置偵錯包。
- **iOS（Xcode 16.4+）**：開啟 `OmniDownloader-iOS/OmniDownloader.xcodeproj`，完整簽章與建置流程見 [OmniDownloader-iOS/README\_IOS.md](OmniDownloader-iOS/README_IOS.md)。
- **本機 CLI 工具**：透過 Windows 本機 REST API 控制下載佇列，詳見 [agent-harness/OMNIDOWNLOADER.md](agent-harness/OMNIDOWNLOADER.md)。

---

## 開源授權與免責聲明

本專案遵循 [MIT License](LICENSE) 開源授權協議。

OmniDownloader 的部分功能依賴第三方平台介面與開源下載元件，平台介面調整、存取限制及網路環境變化皆可能影響正常使用。請僅下載擁有合法使用權限的內容，並遵守相關法律規範與平台服務條款。

---

## ☕ 贊助與支持

如果您覺得本專案對您有所幫助，歡迎贊助支持作者！您的支持是持續維護與迭代的最大動力。

- **愛發電**：[https://afdian.com/a/BaiShu123987](https://afdian.com/a/BaiShu123987)
- **讚賞碼**（掃碼讚賞）：

<p align="center">
  <img src="docs/images/sponsor_reward.png" width="240" alt="讚賞碼" />
</p>

---

## Star History

[Star History Chart](https://www.star-history.com/#baishu136/OmniDownloader&Date)
