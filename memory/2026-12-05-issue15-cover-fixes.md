# Issue #15 与 Windows 封面保存错误：修复记录

日期：2026-12-04–05，Asia/Shanghai。状态：DONE_WITH_CONCERNS；确定性问题已复现并修复，Android 设备实测和原完整套件的间歇 Edge 集成异常仍有边界。

## 症状与根因

来源：[Issue #15](https://github.com/baishu136/OmniDownloader/issues/15)，评论明确为 Android。示例 `BV1fYpn6SEk9/?p=1` 的预期附件与公开 B 站 API `data.pic` 原始字节完全相同（2560×1440）；错误附件与 P2 的 `first_frame` 完全相同（1280×720）。原多 P 构造优先使用 `first_frame`，错误地用首帧预览替代投稿正式封面，不是下载器在保存时重编码或降低分辨率。

Windows 原生格式选择及规则任务把所选封面图片直链同时写入 `url` 和 `thumbnailUrl`。旧 `YtDlpEngine` 却按视频提取，设置 `skip_download + writethumbnail`；实际 yt-dlp 将直链图片识别为直接媒体，但没有独立 thumbnail，于是唯一图片被跳过，暂存目录为空，触发 `[POSTPROCESS_FAILED] 引擎未返回已完成媒体文件`。修复前使用真实 yt-dlp 与本地 HTTP 图片可稳定复现。

## 最小修复

- Android `BiliCoverPolicy`：多 P 正式 `pic` 优先；仅缺失时回退分 P 首帧，支持协议相对 URL，保留原始图片地址。UGC 合集每稿独立的 `arc.pic` 保持原样。
- Windows `YtDlpEngine`：COVER 在视频格式选择前独立分流，优先下载选定的封面，兼容旧视频 metadata 获取封面；不再跳过图片或要求视频输出。封面缓存签名纳入 `thumbnailUrl`，普通视频签名不变。
- `engine/thumbnail.py`：复用既有 Cookie、代理、平台 Referer 与响应状态处理；流式 10MB 上限，验证图片真实格式及完整性，按真实格式导出，拒绝 HTML/错误页/截断内容。取消或验证失败不写 ready，不导出；导出失败保留验证后的图片供重试。
- 服务端原封面请求头纯函数移入上述共享模块，保留 `_resolve_thumb_platform_and_headers` 导入别名；封面代理公网 URL 检查没有改变。

未新增默认下载配置功能，没有修改 WinUI 布局、其他视频下载方式或版本号。开始时两份已有 Windows 修改由并行会话提交为 `7017e1b`；文件哈希与本轮开始时一致，未覆盖、回退或混入本轮修改。

## 回归证据

| 检查 | 实际结果 |
|---|---|
| Android 旧逻辑红测 | 318 项中仅新增封面优先级回归失败，得到首帧而非正式封面 |
| Android 修复后 JVM | 318 项全部通过；含 3 项新增策略测试 |
| Android 普通 Release | `:app:assembleRelease` 成功，APK ZIP CRC 与 v2 签名校验通过；无连接设备，未声称设备实测 |
| Windows 旧路径红测 | 初版真实 HTTP 回归 4 失败、1 通过，复现空输出及相关失败分支 |
| Windows 封面、代理及本地化复测 | 18 项通过；新增进度文案曾触发目录审计，已改用现有“正在下载”翻译键并复测 |
| 最终 Windows 其余完整套件 | 183 项通过、明确排除下行 3 项实际 Edge 测试 |
| 3 项实际 Edge 成对复跑 | `7017e1b` 基线 3/3 通过（11.02s），当前源码 3/3 通过（10.18s），实际导入路径均已核验 |
| 普通包实际 WinUI 联动 | 新核心真实 HTTP 下载 PNG/JPEG/WebP，图片字节、96×64 尺寸与真实后缀均正确；404 为 CONTENT_UNAVAILABLE，HTML 为 MEDIA_UNCONFIRMED；真实任务页面显示五条受控任务和完成/失败状态，窗口响应正常 |
| 测试进程退出 | 隔离 WinUI 与新核心正常退出，无新增隔离 GUI 崩溃日志；自建 HTTP 服务及线程正常关闭 |

首次完整 Windows 套件实际为 **182 通过、4 失败**：一项新增文案目录审计已修复；另三项为实际 Edge 登录/专用 profile 的 PROFILE_BUSY 或本地回传超时。基线和当前单独复跑都通过，不能宣称已确定这三项的根因，也不能把后续通过覆盖原失败。所有浏览器测试仅使用隔离 profile、合成 Cookie 和本地 HTTP，没有使用真实用户登录凭据。

## 普通构建与本机交付

Windows 普通核心构建入口 `windows/build_release.py --mode core`。未启用或新增 PERFORMANCE_PROBE、诊断专用入口。Python 依赖锁、FFmpeg/Deno 锁及前端构建配置未修改。

- Windows 核心产物：`windows/dist/1.7.65/OmniDownloader_Core/`，1,297 文件清单校验。核心 EXE SHA256：`9fb0cd828939a1189c9ac39bd7c3c988615a14a9e0d69f007f544cfc9c81d2c2`。
- Android APK：`app/build/outputs/apk/release/app-release.apk`，61,009,680 字节，arm64-v8a，版本仍为 1.7.62/code119。SHA256：`a15cc3166d7d61304a5fb5374809c646a5749b64402d055943d21c9b550e9e5e`。
- 正式入口仍为 `windows/dist/1.7.65/OmniDownloader/OmniDownloader_WinUI.exe`。替换前没有运行的正式客户端/核心或监听的正式核心端口，不中断下载；仅更新其内置 `OmniDownloader_Core/`。
- 按构建清单替换 45 个不同文件：核心 EXE、Python base_library.zip、UCRT/API-set 运行时文件；后者由现有构建环境收集，补丁版本由 10.0.26100.1742 到 10.0.26100.4654。其他已部署文件保留，1,297 项构建文件全部匹配。没有重建或替换 WinUI 前端。
- 差量备份：`.local/client-replacement-20261205-000528/`，18,602,627 字节，含 45 个旧程序文件、14 个关键用户资料文件、SHA256 清单及 `RESTORE.txt`。未重复复制媒体缓存、浏览器 profile 或下载文件，未修改这些数据。
- 正式入口真实启动成功，所属核心路径及新 EXE 哈希匹配；首页/任务/设置导航可用，API 正常，配置、主题偏好、会话和任务历史保留。崩溃日志仍为 16,844 字节，无新增。

原有“COVER + 平台视频页 URL”仍可能先经过该平台的视频解析派发；本轮修复的是已确认的 UI/规则图片直链路径及通用引擎内的 metadata 封面路径，没有改写其他平台派发规则。未完成 Android 设备实测及所有外部站点/账号/代理组合，亦未测量或宣称帧率、资源占用提升。

## 源码提交边界

只提交 Android 三份实现/测试文件、Windows 四份实现/测试文件及本记录。私有截图、公开素材的本地副本、Cookie、个人配置、下载历史、隔离资料、运行日志、构建输出与备份均不提交。按平台拆分提交并安全推送；实际 SHA 和推送状态由交付回复及 Git 日志核验。不创建 GitHub Release/Tag，不提高版本，不发布公开安装包。
