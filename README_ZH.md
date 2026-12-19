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
  <img src="docs/images/screenshot.jpg" alt="OmniDownloader 主界面截图" />
</p>

<p align="center">
  <img src="docs/images/screenshot-rules.jpg" alt="OmniDownloader Windows 下载规则界面" />
</p>

</div>

---

## 功能阐述

**OmniDownloader** 是一款功能强大的新晋跨平台流媒体下载工具，致力于提供更便利、更全面的下载服务与流畅的原生客户端体验。软件原生支持 **Android、iOS、Windows**；如需 **macOS** 版本，可参考仓库源码自行打包编译。

- **多平台解析与抓取**：原生适配哔哩哔哩（4K/1080P60 DASH、多 P 合集）、抖音、快手、小红书、微博、小黑盒、YouTube、TikTok、X (Twitter)、Instagram、Facebook、Pixiv（含 Ugoira 与主页批量抓图）、Reddit、Pinterest；Windows 与 Android 内置 `yt-dlp` 覆盖 1,600+ 站点，并支持内置浏览器媒体抓取与中转站辅助。
- **多样化导出与转码**：支持 `MP4` 音画无损混流、纯视频画面、`MP3`/`M4A`/`FLAC`/`OPUS` 音频提取、`GIF` ↔ `MP4` 双向转换、HDR 标识、原图与高清封面保存及图文 ZIP 打包。
- **批量队列与下载规则**：支持多链接/TXT 导入、自动去重与合集分组进度；Windows 端内置下载规则引擎，可按平台、URL、标题/作者关键词及时长自动执行下载、画质回退、重名处理与分类目录保存。
- **账号隔离与本地安全**：支持按平台隔离的内置浏览器登录及 Netscape `cookies.txt` 导入，凭据本地加密存储（Windows DPAPI / Android Keystore AES-GCM / iOS 钥匙串）；支持 HTTP/HTTPS/SOCKS5 代理；全端提供简中、繁中、English、日本語四语界面。

---

## 下载与支持的操作系统

- **GitHub 官方发布页**：[https://github.com/baishu136/OmniDownloader/releases/latest](https://github.com/baishu136/OmniDownloader/releases/latest)
- **Windows x64 便携版** [OmniDownloader 1.0.0](https://github.com/baishu136/OmniDownloader/releases/tag/v1.0.0)
- **Android 最新安装包**：[OmniDownloader\_LATEST.apk](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_LATEST.apk)
- **完整源码归档**：[OmniDownloader\_Source\_LATEST.zip](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_Source_LATEST.zip)

| 平台 | 系统要求 | 获取与说明 |
| :--- | :--- | :--- |
| **Android** | Android 8.0 及以上 | 下载最新 APK 直接安装 |
| **Windows** | Windows 10 / 11，64 位 | 前往 Latest Release 下载整合便携包，解压即用（[Windows 说明](windows/README.md)） |
| **iOS** | iOS 15.0 及以上 | 需自行签名或侧载安装（[iOS 编译与侧载指南](OmniDownloader-iOS/README_IOS.md)） |
| **Web（1.7.65 及以下）** | 通过配套服务使用浏览器访问 | 整合包内置或下载独立后台包，默认监听 `127.0.0.1:58000` |

---

## 常见问题

### 快速排查

遇到解析失败、下载异常或软件无法正常运行时，建议优先尝试以下步骤：

1. 将 OmniDownloader 更新至最新版本。
2. 检查并更新 `yt-dlp` 等下载组件（若客户端提供组件更新功能）。
3. 确认原始链接可以在浏览器中正常访问和播放。
4. 检查网络连接及代理设置。
5. 对于需要登录的平台，检查 Cookie 是否有效。
6. 检查设备剩余存储空间及下载目录权限。
7. 重启软件并重新解析链接。

如果问题仍然存在，请保留完整错误信息以便排查或反馈。

<details>
<summary><strong>1. 解析与下载异常</strong></summary>

#### 提示 `Unsupported URL`
表示当前解析器无法识别或处理该链接。
- 使用作品详情页的完整链接。
- 将短链接在浏览器中打开后，复制跳转后的完整地址。
- 避免直接输入搜索页、不受支持的个人主页或集合页面。
- 更新 `yt-dlp`。
- 若仍然无法识别，请提交链接及错误日志。

#### 提示 `No video formats found`
表示解析器未获取到可下载的媒体格式。常见原因包括：视频需登录访问、Cookie 已过期、平台接口变化、地区或账号限制、内容尚未处理完成、下载组件不兼容。
1. 确认原视频可以正常播放。
2. 更新 `yt-dlp`。
3. 根据平台要求重新登录或导入有效 Cookie。
4. 更换可正常访问该平台的网络。
5. 尝试解析同平台其他公开视频。若仅特定视频失败，通常与该作品的访问条件或格式有关。

#### 提示 `HTTP Error 403: Forbidden`
服务器拒绝了当前请求，可能与身份验证、IP 风控、临时媒体地址失效或平台限制有关。
- 重新解析链接，不要反复重试旧任务中的临时媒体地址。
- 更新下载组件并检查 Cookie 是否有效。
- 确保浏览器与 OmniDownloader 使用一致且稳定的网络环境。
- 降低同时解析及下载的任务数量。

#### 提示 `HTTP Error 429: Too Many Requests`
表示请求过于频繁，触发了平台限流。
- 暂停批量任务，降低同时下载及解析数量。
- 等待平台限制解除，避免短时间内重复提交相同链接。

#### 提示 `HTTP Error 404` 或 `410`
目标资源可能已删除、地址失效或不再公开。请重新获取原始作品链接并确认内容仍然存在。

#### 解析成功，但下载失败
解析与下载属于不同阶段。即使已获取标题、封面和格式信息，实际下载时仍可能因 CDN 无法访问、媒体地址过期、权限变化、目录不可写或音视频合并组件异常而失败。请重新解析并下载，同时检查网络、存储权限和错误日志。

#### 下载进度长时间停留在 0%
可能正在建立连接、获取媒体地址、等待任务队列或重连。建议检查网络状态、减少并行任务数量、暂停其他高带宽占用软件，或取消异常任务后重新解析。

#### 为什么下载速度很慢？
下载速度主要取决于平台服务器及 CDN、本地网络质量、代理节点质量、平台限速、下载并发数量及存储设备性能。可尝试更换网络、减少并行任务或适当调整下载参数。提高下载线程数不一定能提速，反而可能触发平台限流。

#### 下载中断后能否继续？
取决于平台、媒体类型、临时文件是否保留以及服务器是否支持断点续传。部分普通文件可以继续下载，但分段媒体、已失效的下载地址或已进入转码阶段的任务可能需要重新下载。请勿在任务未完成前手动删除临时文件。

#### 更新软件后依然无法下载
软件版本与解析组件版本并不完全相同。若客户端提供组件管理功能，请同步检查 `yt-dlp`、`yt-dlp-ejs`、`FFmpeg` 等组件。平台临时调整接口时，即使使用最新版 OmniDownloader，也可能需要等待上游解析器或客户端适配更新。

</details>

<details>
<summary><strong>2. Cookie 与登录会话</strong></summary>

#### 什么是 Cookie？
Cookie 是网站用于保存登录会话、身份验证和访问状态的数据。部分平台允许直接访问公开视频，但对高画质、年龄限制内容及其他受限资源要求登录；Cookie 可让下载组件在受支持的情况下复用已有登录会话。

#### 哪些平台可能需要 Cookie？

| 平台 | 常见需要登录的情况 |
| :--- | :--- |
| Bilibili | 高画质、高帧率及部分受限内容 |
| YouTube | 身份验证及部分受限内容 |
| Instagram | 登录验证、访问频率限制 |
| X / Twitter | 账号验证及部分媒体 |
| TikTok | 部分内容及访问验证 |
| 抖音 | 部分接口及登录验证 |
| 小红书 | 部分笔记及接口验证 |
| 快手 | 部分作品及账号验证 |
| Facebook | 需要登录访问的内容 |
| Pixiv | 部分作品及受限内容 |

> 并非所有平台或所有作品都必须配置 Cookie。

#### 如何配置 Cookie？
不同客户端支持的配置方式略有差异，常见方式包括：
- 通过客户端隔离登录窗口（Windows 独立 Edge / WebView2、Android WebView、iOS WKWebView）登录对应平台。
- 手动导入 Netscape 格式的 `cookies.txt` 文件。
- 对 Bilibili 使用扫码登录或 `SESSDATA` 快捷配置。

#### Cookie 文件应该使用什么格式？
若客户端要求导入 `cookies.txt`，需要标准的 **Netscape Cookie 文件格式**。普通 JSON、网页源码或仅修改扩展名的文本文件不可用。请确认导入的 Cookie 属于对应平台且会话仍然有效。

#### 为什么已经登录，仍然提示需要登录？
常见原因：登录窗口会话未正确保存同步、Cookie 已过期或被撤销、导出不完整、导入到了错误平台、登录与下载使用了不同网络环境，或平台要求额外的安全验证。请重新登录并保存会话，确认配置无误后重新解析。

#### Cookie 为什么会自动失效？
账号退出登录、修改密码、设备或网络环境变化、会话自然过期或触发安全验证时，平台均可能更新或撤销登录会话。Cookie 并非永久有效，也无法保证所有解析器始终兼容。

</details>

<details>
<summary><strong>3. 画质、格式与媒体处理</strong></summary>

#### 为什么无法下载 1080P、2K 或 4K？
OmniDownloader 只能获取平台实际提供且当前会话能够访问的媒体流。最高画质受原视频分辨率、平台转码规格、账号权限、视频编码格式、平台接口及解析器支持情况限制。请尝试使用有效登录会话重新解析并查看可用格式列表。

#### 为什么下载画质与官方客户端显示的不一致？
官方客户端与第三方解析器可能使用不同的媒体接口、编码策略及访问权限，官方客户端显示的画质不代表第三方接口一定提供相同流。部分高清晰度还需要特定客户端或账号权限。

#### OmniDownloader 会自动提高视频画质吗？
不会凭空增加原视频不存在的画面细节。如需保留原始画质，建议选择原始媒体流及无损封装方式，避免不必要的重新编码。

#### 为什么下载的视频没有声音？
可能选择了纯视频格式，或音频合并失败。请选择音视频合并下载模式、检查 `FFmpeg` 是否正常、重新下载合并，并使用支持对应编码的播放器。

#### 为什么下载的视频和音频是两个文件？
部分平台采用 DASH 等音视频分离传输方式，高清晰度视频需分别下载视频流和音频流，再由 `FFmpeg` 合并为完整文件。若最终仍保留两个独立文件，请检查合并阶段是否报错。

#### 为什么 MP4 文件无法播放？
MP4 只是封装容器，内部可能包含 HEVC、AV1 等部分设备不支持的编码，或文件尚未完成合并。建议使用支持对应编码的播放器，或在需要时转码为兼容性更好的 H.264 + AAC 格式。

#### 为什么下载的 FLAC 文件仍不是无损音质？
将原本有损压缩的音频转换为 FLAC 无法恢复已经丢失的声音信息。输出格式为无损格式，不代表原始音频源本身是无损的。

#### 为什么转换后的 GIF 文件很大？
GIF 的压缩效率远低于现代视频编码。可通过降低分辨率、降低帧率、缩短时长、减少颜色数量来缩小体积，或在兼容场景中直接使用 MP4 替代 GIF。

#### 为什么下载的文件仍然带有水印？
无水印下载依赖平台提供的无水印媒体源。若水印已直接嵌入原始视频画面，普通下载无法去除；并非所有平台和作品都提供无水印版本。

#### 为什么 HDR 视频颜色异常？
通常是播放器、显示器或操作系统不支持对应 HDR 格式，或缺少正确的色彩映射。建议使用支持 HDR 的播放环境，或在普通设备上转换为 SDR 播放。

#### 提示 `Requested format is not available`
所选格式可能已失效或当前登录状态无权访问。请重新解析链接，使用自动画质选择或从当前可用格式中重新选择。

#### 提示 `FFmpeg not found` 或合并失败
请检查 `FFmpeg` 组件是否完整、是否被安全软件隔离，以及输出目录是否具备写入权限。若客户端支持组件修复或更新，可优先使用该功能。

</details>

<details>
<summary><strong>4. 网络与代理</strong></summary>

#### 为什么浏览器可以播放，OmniDownloader 却无法下载？
浏览器与下载引擎可能使用了不同的网络代理、DNS 配置、登录会话、请求方式或媒体服务器地址。浏览器可打开网页不代表下载引擎能访问实际媒体 CDN，请检查软件网络设置及代理规则是否覆盖对应进程。

#### 如何配置代理？
若目标平台无法直接访问，请在客户端设置中填入正确的代理地址与端口。注意区分 HTTP 代理、SOCKS5 代理、系统代理与 TUN 模式，切勿将代理软件的管理面板端口误填为实际代理端口。

#### 为什么国内平台可以下载，海外平台却不行？
不同平台的服务器、CDN 和访问条件不同。请确认当前网络可访问目标平台及其媒体服务器，并确保下载引擎使用了正确的网络连接。

</details>

<details>
<summary><strong>5. 客户端运行问题（Android / Windows）</strong></summary>

#### 软件启动后出现白屏（Android）
部分设备可能出现首次启动正常、再次启动白屏的情况。可先尝试重启软件并更新至最新版本；若每次启动都需清除数据，请提交设备型号、系统版本及复现步骤。

#### 切换到后台后下载自动停止 / 锁屏后速度下降（Android）
部分 Android 系统会限制后台应用运行或启用省电/Wi-Fi 休眠策略（vivo、iQOO、小米、OPPO 等入口略有不同）。建议将 OmniDownloader 加入电池优化白名单、允许后台运行与必要通知权限，下载大文件时避免手动清理后台。

#### 下载时手机发热或耗电较高
高速传输、音视频合并及转码（尤其是高分辨率视频转码与 GIF 转换）都会消耗较多算力。可减少并发任务、避免不必要的转码，并在散热良好的环境下处理大文件。

#### 软件提示无法连接本地服务（Windows）
Windows 客户端通过本地核心服务处理解析、下载及任务管理，可能因服务启动失败、端口被占用、后台进程异常退出、组件缺失或防火墙/安全软件拦截导致。
1. 完全退出 OmniDownloader，并在任务管理器中检查是否有残留相关进程。
2. 重新启动软件，检查本地服务配置与端口（默认 `127.0.0.1:58000`）。
3. 必要时重新解压完整发行包。

#### 内置浏览器无法启动或显示空白（Windows）
Windows 内置辅助浏览器依赖 `WebView2` 等组件，隔离登录窗口依赖本机 Microsoft Edge。请检查 `WebView2 Runtime` 与 Edge 是否正常安装、Windows 是否完成必要更新、网络代理是否适用于内置浏览器以及发行包组件是否完整。

#### 窗口透明背景异常（Windows）
不同 Windows 版本、显卡驱动、系统透明效果设置及桌面采集权限均可能影响背景材质（不受支持的环境下会自动回退）。建议更新显卡驱动、检查 Windows 透明效果与采集权限、重新切换材质，或暂时使用默认/纯色背景。

#### 下载文件无法删除或移动
文件可能正被下载引擎、`FFmpeg`、内置/外部播放器或文件预览程序占用。请先停止相关任务或关闭预览后再操作。

#### 更新软件会删除原来的文件吗？
正常更新不会主动删除保存在独立下载目录中的已下载文件。

</details>

<details>
<summary><strong>6. 平台特有问题</strong></summary>

- **Bilibili**
  - **无法选择 1080P60、1080P+ 或 4K**：检查登录状态与账号权限，重新配置有效会话后解析。
  - **合集或分 P 解析不完整**：使用完整视频详情页链接，并检查合集与分 P 选择设置。
  - **合集封面与实际分 P 不一致**：可能为封面匹配逻辑异常，可暂时单独下载正确封面并提交对应链接反馈。
  - **无法连接 `api.bilibili.com`**：检查网络、DNS 及代理配置。
- **YouTube**
  - **`Sign in to confirm you're not a bot`**：平台要求完成身份验证，请更新下载组件并检查合法登录会话与网络环境。
  - **无法获取部分视频格式**：检查 `yt-dlp`、`yt-dlp-ejs` 及 JS 运行环境是否完整（Windows 端为内置 `Deno`，Android 端为内置 `QuickJS`）。
  - **`PO Token` 或 `SABR` 相关警告**：与平台媒体访问验证或传输方式变化有关，请更新组件并参考 `yt-dlp` 官方说明。
  - **直播无法下载**：取决于直播状态、平台格式及解析器支持，可在直播结束生成回放后重新解析。
- **抖音 / 快手 / 小红书 / TikTok**
  - **分享链接无法识别**：在浏览器中打开短链接后，复制跳转后的完整作品地址。
  - **无法下载最高画质**：平台接口可能仅向当前解析方式提供部分画质。
  - **图集解析失败或数量不完整**：可能与作品类型、登录状态或接口变化有关，请更新软件后重试。
- **Instagram / Facebook / X**
  - **提示没有可用视频格式**：检查作品是否公开、是否需要登录以及 Cookie 是否有效。
  - **同一平台链接突然全部失败**：可能因接口更新、风控验证或临时网络限制，请更新解析组件并用其他公开作品对照测试。
  - **图文作品只获取到部分媒体**：不同类型图文集合可能使用不同接口，解析器暂无法完整覆盖所有资源。
- **Pixiv**
  - **图片无法下载**：检查作品可访问性及账号登录状态。
  - **动图无法直接保存为视频或 GIF**：Pixiv 动图以帧序列及时间数据存储，需要额外转换，请检查客户端支持情况与 `FFmpeg` 是否正常。

</details>

<details>
<summary><strong>7. 下载组件与更新</strong></summary>

- **`yt-dlp` 是什么？**  
  OmniDownloader 使用的开源媒体解析与下载组件之一，负责识别受支持网站、获取媒体信息及执行部分下载任务（部分平台使用客户端自身的专用解析逻辑）。项目地址：[yt-dlp](https://github.com/yt-dlp/yt-dlp) · [yt-dlp-nightly-builds](https://github.com/yt-dlp/yt-dlp-nightly-builds)。
- **`FFmpeg` 是什么？**  
  用于音视频合并、格式转换、音频提取、视频转码、GIF 与视频互转及媒体封装处理。项目地址：[FFmpeg](https://github.com/FFmpeg/FFmpeg)。
- **`Deno` / `QuickJS` 是什么？**  
  JavaScript 运行环境（Windows 端内置 `Deno`，Android 端内置 `QuickJS`），用于配合 `yt-dlp-ejs` 处理 YouTube 等平台解析过程中的 JavaScript 挑战，本身不是独立下载器。
- **`yt-dlp` Stable 与 Nightly 有什么区别？**

  | 版本 | 特点 |
  | :--- | :--- |
  | **Stable** | 正式发布版本，更新相对集中、稳定性更高（客户端内置更新默认拉取稳定版） |
  | **Nightly** | 更新频率高，通常更早包含平台兼容性修复，但也可能引入新问题 |

- **为什么有时更新 `yt-dlp` 也无法解决问题？**  
  OmniDownloader 不同平台采用不同解析方案。若问题出在客户端专用解析器、登录会话管理、文件合并或界面逻辑中，仅更新 `yt-dlp` 未必生效。

</details>

<details>
<summary><strong>8. 其他常见问题</strong></summary>

- **支持列表中包含某个平台，为什么仍然下载失败？**  
  支持某平台不代表支持该平台的所有内容类型、链接形式、画质及访问条件，兼容性也会随平台接口变化而波动。
- **是否支持 DRM 加密内容？**  
  不支持直接下载或解密受 DRM 保护的内容。OmniDownloader 仅用于获取用户拥有访问与下载权限的媒体资源。
- **下载是否必须经过第三方服务器？**  
  本地解析与下载由客户端及其核心引擎直接处理；仅当主动启用第三方解析、中转或其他外部服务时，相关请求才会经过对应服务。请按自身隐私需求选择。
- **是否需要付费？**  
  OmniDownloader 是开源项目，通过官方 GitHub 仓库免费获取，无需购买软件激活码。第三方平台会员或外部服务费用与本项目无关。
- **是否支持所有网站？**  
  不支持所有网站，实际兼容性取决于内置解析器、`yt-dlp` 支持情况以及目标站点的访问条件。

</details>

---

## 常见报错与排查指南

<details>
<summary><strong>0. OmniDownloader 内置错误码</strong></summary>

| 错误码 | 含义 | 排查方法 |
| :--- | :--- | :--- |
| `[AUTH_REQUIRED]` | 需要登录或授权 | 登录对应平台或导入有效 Cookie 后重新解析 |
| `[COOKIE_INVALID]` | Cookie 文件无效或无法读取 | 确认文件为标准 Netscape 格式，重新登录或导出导入 |
| `[CHALLENGE_REQUIRED]` | 触发风控验证码或人机验证 | 在内置浏览器或官方页面完成验证后重试 |
| `[BROWSER_ASSIST_REQUIRED]` | 页面无公开直连媒体 | 在内置浏览器打开并播放目标内容后捕获媒体 |
| `[MEDIA_ID_MISMATCH]` | 平台未返回目标作品 | 拒绝误下推荐视频，请检查原链接或登录后重试 |
| `[MEDIA_UNCONFIRMED]` | 未取得有效媒体流 | 重试、验证会话或更新解析组件 |
| `[PREVIEW_ONLY]` | 仅取得试看内容 | 检查目标视频的会员或充电权限 |
| `[ACCESS_DENIED]` | 当前账号无权访问 | 确认作品权限及当前登录账号 |
| `[QUALITY_UNAVAILABLE]` | 所选清晰度或编码不可用 | 重新解析并从当前可用格式中选择 |
| `[SOURCE_EXPIRED]` | 临时媒体地址已过期 | 重新解析链接获取新地址 |
| `[RATE_LIMITED]` | 请求频率过高触发限流 | 暂停批量任务、降低并发并稍后重试 |
| `[PROXY_ERROR]` | 代理连接或握手失败 | 核对代理协议/端口，使用系统 VPN 时可留空应用代理 |
| `[NETWORK_ERROR]` | 网络连接失败 | 检查网络、DNS 及防火墙 |
| `[CONTENT_UNAVAILABLE]` | 内容已删除、私密或受限 | 在浏览器确认作品仍可正常访问 |
| `[NO_MEDIA]` | 非受支持的视频/音频内容 | 确认链接指向具体作品，图文内容请使用图文导出 |
| `[EXTRACTOR_CHANGED]` | 平台结构或接口已变化 | 更新软件及 `yt-dlp` 组件，或提交 Issue |
| `[ENGINE_UNAVAILABLE]` | 下载引擎组件缺失或不兼容 | 检查发行包完整性或修复/更新组件 |
| `[POSTPROCESS_FAILED]` | 音视频合并或转码失败 | 检查 FFmpeg 组件与磁盘空间，查看完整日志 |
| `[EXPORT_FAILED]` | 成品写入或导出失败 | 检查目录权限、磁盘空间及文件名长度，更换目录重试 |

</details>

<details>
<summary><strong>1. 网络连接类错误</strong></summary>

| 错误关键词 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `Connection timed out` | 连接超时 | 检查网络、代理及防火墙 |
| `Read timed out` | 服务器响应超时 | 更换网络、降低下载并发量 |
| `Connection refused` | 目标服务拒绝连接 | 检查代理端口及本地服务 |
| `Connection reset by peer` | 连接被远程服务器重置 | 检查网络稳定性，重新解析 |
| `RemoteDisconnected` | 服务器提前断开连接 | 降低请求频率，重新尝试 |
| `Network is unreachable` | 无法访问目标网络 | 检查网络连接及代理路由 |
| `Failed to establish a new connection` | 无法建立连接 | 检查代理、DNS、防火墙 |
| `Failed to resolve hostname` | DNS 解析失败 | 检查或更换 DNS |
| `getaddrinfo failed` | 域名解析失败 | 检查 DNS 与网络配置 |
| `ProxyError` | 代理连接异常 | 检查代理协议、地址及端口 |
| `SSLError` | SSL/TLS 连接异常 | 检查系统时间、证书及代理 |
| `Certificate verify failed` | SSL 证书验证失败 | 更新系统证书，检查 HTTPS 拦截 |
| `IncompleteRead` | 数据传输不完整 | 更换稳定网络，重新下载 |
| `Unexpected EOF` | 数据传输意外结束 | 检查网络，重新解析下载 |

</details>

<details>
<summary><strong>2. HTTP 状态码错误</strong></summary>

| 错误关键词 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `HTTP Error 400` | 请求参数异常 | 更新解析组件，检查 Cookie 格式 |
| `HTTP Error 401` | 身份验证失败 | 重新登录或导入有效 Cookie |
| `HTTP Error 403` | 访问被拒绝 | 检查登录权限、网络环境及媒体地址有效性 |
| `HTTP Error 404` | 资源不存在 | 检查原始链接，重新解析 |
| `HTTP Error 410` | 资源已移除 | 确认资源是否仍然存在 |
| `HTTP Error 416` | 下载范围无效 | 重新解析，必要时重新下载 |
| `HTTP Error 429` | 请求频率过高 | 暂停任务，降低并发，等待限制解除 |
| `HTTP Error 451` | 资源受法律限制 | 确认内容访问条件 |
| `HTTP Error 500` | 服务器内部错误 | 稍后重新尝试 |
| `HTTP Error 502` | 网关异常 | 检查代理或中转服务 |
| `HTTP Error 503` | 服务暂时不可用 | 检查平台服务状态 |
| `HTTP Error 504` | 网关响应超时 | 更换网络，检查中转服务 |

</details>

<details>
<summary><strong>3. 链接与媒体解析错误</strong></summary>

| 错误关键词 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `Unsupported URL` | 链接类型不支持 | 使用完整作品链接，更新解析器 |
| `Invalid URL` | 链接无效或不完整 | 重新复制原始链接 |
| `No video formats found` | 未获取可用媒体格式 | 检查登录、网络及解析组件 |
| `No suitable extractor` | 无匹配解析器 | 更新 `yt-dlp`，检查平台支持情况 |
| `Unable to extract` | 媒体信息提取失败 | 更新组件，测试其他同平台链接 |
| `Unable to extract initial data` | 网页数据提取失败 | 检查登录状态及平台接口变化 |
| `Failed to parse JSON` | 接口返回异常数据 | 检查网络、登录及解析器版本 |
| `JSONDecodeError` | 接口响应无法解析 | 检查是否返回验证页面或错误页面 |
| `Video unavailable` | 视频当前不可访问 | 检查作品状态和访问权限 |
| `Private video` | 私有视频 | 确认账号是否具有访问权限 |
| `This video is not available` | 内容不可用 | 检查原始作品及平台限制 |
| `This live event has not started` | 直播尚未开始 | 在直播开始或生成回放后重新解析 |
| `Requested format is not available` | 所选画质或格式不可用 | 重新解析，重新选择格式 |
| `No matching formats` | 无符合条件的媒体格式 | 取消过于严格的画质或编码限制 |
| `DRM protected` | 内容受到 DRM 保护 | 当前内容不属于普通媒体下载范围 |

</details>

<details>
<summary><strong>4. Cookie 与身份验证错误</strong></summary>

| 错误关键词 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `Login required` | 平台要求登录 | 登录对应平台并保存会话 |
| `Authentication required` | 缺少身份验证 | 配置有效 Cookie |
| `Authentication failed` | 身份验证失败 | 重新登录并导入 Cookie |
| `Sign in to confirm you're not a bot` | YouTube 要求身份验证 | 完成平台验证，检查登录会话及网络 |
| `Sign in to confirm your age` | 内容存在年龄访问限制 | 使用符合访问条件的账号 |
| `Invalid cookies` | Cookie 无效 | 重新获取并导入 Cookie |
| `Cookies are no longer valid` | 登录会话失效 | 重新登录 |
| `does not look like a Netscape format cookies file` | Cookie 文件格式错误 | 导入正确的 Netscape 格式文件 |
| `CookieLoadError` / `http.cookiejar.LoadError` | Cookie 文件解析失败 | 检查文件编码与 Netscape 格式，重新导出导入 |
| `Session expired` | 登录会话过期 | 重新登录 |

</details>

<details>
<summary><strong>5. 下载过程错误</strong></summary>

| 错误关键词 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `Unable to download video data` | 媒体数据下载失败 | 检查后续具体错误信息 |
| `Unable to download webpage` | 无法获取网页内容 | 检查网络、登录状态及 HTTP 状态码 |
| `Unable to download API page` | 平台接口请求失败 | 检查网络及解析组件 |
| `ContentTooShortError` | 下载数据不完整 | 更换网络后重新下载 |
| `fragment not found` | 媒体分片不存在 | 重新解析媒体地址 |
| `giving up after retries` | 多次重试均失败 | 检查原始错误，避免无限重试 |
| `The downloaded file is empty` | 未获取有效媒体数据 | 检查媒体地址、权限及格式 |
| `Unable to resume` | 无法继续断点下载 | 保留必要文件后重新创建任务 |
| `Unable to rename file` | 文件重命名失败 | 检查文件占用、路径及权限 |
| `HTTP Error 403 during download` | 媒体服务器拒绝访问 | 重新解析并检查登录和网络 |

</details>

<details>
<summary><strong>6. FFmpeg 与媒体处理错误</strong></summary>

| 错误关键词 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `FFmpeg not found` | FFmpeg 缺失 | 修复或更新 FFmpeg 组件，检查杀毒软件隔离记录 |
| `ffmpeg exited with code 1` | 媒体处理失败 | 查看完整 FFmpeg 错误日志 |
| `Invalid data found when processing input` | 输入文件损坏或格式异常 | 重新下载，检查输入文件 |
| `moov atom not found` | MP4 文件不完整或损坏 | 重新下载或检查封装过程 |
| `Unknown encoder` | 编码器不可用 | 检查 FFmpeg 版本及编译支持 |
| `Encoder not found` | 缺少指定编码器 | 更换编码格式或修复组件 |
| `Decoder not found` | 缺少解码器 | 更新 FFmpeg |
| `Error initializing output stream` | 输出编码参数不兼容 | 恢复默认转码参数 |
| `Could not write header` | 文件封装或写入失败 | 检查输出格式、编码及目录权限 |
| `Error opening output file` | 无法创建输出文件 | 检查文件路径及写入权限 |
| `Unable to merge formats` | 音视频合并失败 | 检查 FFmpeg、临时文件及磁盘空间 |
| `Conversion failed` | 格式转换失败 | 检查前面的具体错误日志 |
| `Cannot allocate memory` | 内存分配失败 | 降低并发量，减少转码负载 |

</details>

<details>
<summary><strong>7. 文件系统与存储错误</strong></summary>

| 错误关键词 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `Permission denied` | 文件访问权限不足 | 授权或更换保存目录 |
| `Access is denied` | 系统拒绝文件访问 | 检查目录权限及文件占用 |
| `No space left on device` | 存储空间不足 | 清理磁盘或更换保存位置 |
| `Disk quota exceeded` | 存储配额不足 | 检查磁盘或账号存储限制 |
| `Read-only file system` | 目标存储为只读状态 | 更换可写入目录 |
| `FileNotFoundError` | 文件或目录不存在 | 检查保存路径及临时文件 |
| `File name too long` | 文件名称或路径过长 | 缩短文件名及保存路径 |
| `Invalid argument` | 路径或参数不合法 | 检查文件名及自定义参数 |
| `WinError 32` | 文件正在被占用 | 关闭播放器或其他相关程序 |
| `WinError 5` | Windows 拒绝访问 | 检查文件权限及安全软件 |
| `File already exists` | 目标文件已存在 | 修改文件名或检查覆盖设置 |
| `Input/output error` | 存储设备读写异常 | 检查磁盘及文件系统状态 |

</details>

<details>
<summary><strong>8. Bilibili 特有错误</strong></summary>

| 错误关键词 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `412 Precondition Failed` | 请求触发平台访问限制 | 降低请求频率，检查登录及网络 |
| `-101` | 未登录 | 重新配置登录会话 |
| `-111` | CSRF 校验失败 | 重新登录，检查完整会话 |
| `-400` | 请求参数异常 | 更新解析组件 |
| `-403` / `-10403` | 访问权限不足或地区/版权受限 | 检查账号权限与地区限制 |
| `-404` | 资源不存在 | 确认作品状态 |
| `-412` | 请求受到限制 | 暂停请求并检查网络环境 |
| `-509` | 请求频率过高 | 降低并发及请求频率 |
| `-352` | 风控或访问验证 | 在官方页面完成必要验证 |
| `Failed to connect to api.bilibili.com` | 无法连接 Bilibili API | 检查 DNS、网络及代理 |

</details>

<details>
<summary><strong>9. YouTube 特有错误</strong></summary>

| 错误关键词 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `Sign in to confirm you're not a bot` | 平台身份验证 | 检查登录状态及网络 |
| `No supported JavaScript runtime could be found` | 缺少 JS 运行环境 | 检查 Windows 端 Deno 或 Android 端 QuickJS 组件 |
| `Signature extraction failed` | 视频签名解析异常 | 更新 `yt-dlp` 和相关组件 |
| `nsig extraction failed` | JavaScript 挑战处理异常 | 更新 `yt-dlp`、JS 运行环境及 `yt-dlp-ejs` |
| `n challenge solving failed` | JavaScript 挑战处理失败 | 检查 Deno / QuickJS 和 `yt-dlp-ejs` 组件 |
| `PO Token` | 部分格式需要额外访问验证 | 更新组件，参考上游兼容性说明 |
| `SABR` | 平台媒体传输方式变化 | 更新 `yt-dlp`，尝试其他可用格式 |
| `Only images are available for download` | 未获取可用音视频流 | 检查 JS 运行环境及解析器 |
| `The following content is not available on this app` | 当前解析方式无法访问内容 | 更新组件，检查平台访问条件 |

</details>

<details>
<summary><strong>10. Instagram / X / Facebook 特有错误</strong></summary>

| 错误关键词 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `No video formats found` | 未获取媒体格式 | 检查 Cookie，更新解析器 |
| `Login required` | 需要登录 | 配置有效会话 |
| `Rate-limit reached` | 请求受到频率限制 | 暂停任务，降低并发 |
| `This tweet is unavailable` | 帖文不可访问 | 检查原始链接及访问权限 |
| `Unable to extract media` | 媒体信息提取失败 | 更新组件，检查作品类型 |
| `Please wait a few minutes before you try again` | 平台临时限制请求 | 停止重复请求，等待限制解除 |

</details>

<details>
<summary><strong>11. Windows 客户端运行错误</strong></summary>

| 错误关键词 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `Windows App Runtime` | 发行包自包含运行时缺失或损坏 | 重新完整解压官方发行包，勿单独移动主程序 |
| `0xc000007b` | 依赖库或架构不兼容 | 重新解压完整发行包，检查 Visual C++ 运行库 |
| `0xc0000135` | 缺少必要运行组件 | 重新解压完整发行包，检查 .NET 及程序依赖 |
| `DLL not found` | DLL 缺失 | 检查发行包完整性及安全软件隔离记录 |
| `WebView2 Runtime not found` | 缺少浏览器运行环境 | 安装 Microsoft Edge WebView2 Runtime |
| `ModuleNotFoundError` | Python 模块缺失 | 检查核心引擎完整性，重新解压发行包 |
| `Address already in use` | 本地服务端口被占用 | 检查端口（默认 `58000`）及残留进程 |
| `WinError 10048` | 本地端口已被占用 | 检查本地服务进程 |
| `WinError 10061` | 本地连接被拒绝 | 检查核心引擎是否启动 |
| `Failed to start server` | 核心服务启动失败 | 查看服务日志及依赖组件 |

</details>

<details>
<summary><strong>12. Android 客户端运行错误</strong></summary>

| 错误关键词或现象 | 可能原因 | 排查方法 |
| :--- | :--- | :--- |
| `INSTALL_FAILED_UPDATE_INCOMPATIBLE` | 应用签名冲突 | 备份数据后卸载旧版本 |
| `INSTALL_FAILED_INSUFFICIENT_STORAGE` | 存储空间不足 | 清理存储空间 |
| `INSTALL_FAILED_OLDER_SDK` | Android 版本过低 | 检查最低系统要求（Android 8.0+） |
| `SecurityException` | 系统权限或组件访问异常 | 检查权限及系统兼容性 |
| `EACCES` | 存储访问被拒绝 | 重新授权或选择保存目录 |
| `ENOSPC` | 存储空间不足 | 清理设备存储 |
| `OutOfMemoryError` | 内存不足或异常占用 | 减少并发任务，重启软件 |
| `ANR` | 应用长时间无响应 | 重启应用并提交复现信息 |
| `SIGSEGV` | 原生组件访问异常 | 更新软件并提交崩溃日志 |
| 启动白屏 | 初始化或持久化状态异常 | 强制停止、清除缓存、更新软件 |
| 后台下载自动停止 | 系统后台运行限制 | 检查电池优化及后台权限 |

</details>

---

## 问题反馈

如果上述方法无法解决问题，请前往 [GitHub Issues](https://github.com/baishu136/OmniDownloader/issues) 提交反馈。

- **建议至少提供**：OmniDownloader 版本、客户端类型（Android / Windows / iOS / Web）、出现问题的平台及可公开访问的示例链接、完整错误日志。
- **可选补充**：操作系统及版本、设备型号或硬件配置、`yt-dlp` 等组件版本、是否配置 Cookie 或代理、问题复现步骤、截图或录屏。

> **隐私提醒**：提交日志或截图前，请务必脱敏，**切勿公开 Cookie、Token、账号密码或其他敏感信息**。

---

## 构建 / 快速开始

各平台详细构建步骤与依赖说明请参阅对应子目录文档：

- **Windows（Python 3.12 + .NET 8 / Windows App SDK 1.6）**：详见 [windows/README.md](windows/README.md) 与 [windows/winui3/README.md](windows/winui3/README.md)
  ```powershell
  # 调试本地核心服务
  python -m uvicorn omni_server:app --app-dir windows --host 127.0.0.1 --port 58000

  # 构建并运行 WinUI 3 客户端
  powershell -ExecutionPolicy Bypass -File "windows\winui3\build_winui.ps1" -RunApp
  ```
- **Android（Gradle / Android Studio）**：根目录执行 `./gradlew assembleDebug` 构建调试包。
- **iOS（Xcode 16.4+）**：打开 `OmniDownloader-iOS/OmniDownloader.xcodeproj`，完整签名与构建流程见 [OmniDownloader-iOS/README\_IOS.md](OmniDownloader-iOS/README_IOS.md)。
- **本地 CLI 工具**：基于 Windows 本地 REST API 控制下载队列，详见 [agent-harness/OMNIDOWNLOADER.md](agent-harness/OMNIDOWNLOADER.md)。

---

## 开源协议与免责声明

本项目遵循 [MIT License](LICENSE) 开源协议。

OmniDownloader 的部分功能依赖第三方平台接口与开源下载组件，平台接口调整、访问限制及网络环境变化均可能影响正常使用。请仅下载拥有合法使用权限的内容，并遵守相关法律法规与平台服务条款。

---

## ☕ 赞助与支持

如果您觉得本项目对您有所帮助，欢迎赞助支持作者！您的支持是持续维护与迭代的最大动力。

- **爱发电**：[https://afdian.com/a/BaiShu123987](https://afdian.com/a/BaiShu123987)
- **赞赏码**（扫码赞赏）：

<p align="center">
  <img src="docs/images/sponsor_reward.png" width="240" alt="赞赏码" />
</p>

---

## Star History

[Star History Chart](https://www.star-history.com/#baishu136/OmniDownloader&Date)
