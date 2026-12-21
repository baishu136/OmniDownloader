# OmniDownloader Windows 功能移植与双端能力对齐（v1.7.75）

日期：2026-12-17  
范围：Windows WinUI 3 原生客户端 + Windows Python 后端（`omni_server.py` / `core` / `engine`），对照 Android 现有源码实现。未改动 Android 现有行为；仅同步了本地化审计要求的共享词条（见“修改文件”）。

> 说明：本文档中的“模拟测试通过”指使用本地模拟后端/假适配器/本地代理服务验证真实调用链；未使用真实 X/Pixiv 账号进行联网压力测试。真实平台在线下载需要在具备有效 Cookie 的设备上人工验收。

## 1. 移植前双端能力差距表（基于当前源码审阅）

| 功能 | Android 现状（源端行为） | Windows 修改前现状 | 本次处理 |
| --- | --- | --- | --- |
| X 用户主页图片解析 | `XProfileInput` / `XProfileImages` / `XRequestGuard` / `XGuardRuntime`，gallery-dl 单页解析 + 游标续页 | 无主页路由，单帖图片/视频由 `media_resolver`、`PlatformEngine`、`ImageEngine` 支持 | 补齐统一主页解析服务 + X 适配器/输入校验/分页合并/任务转换 |
| Pixiv 画师批量解析 | `PixivArtistInput` / `PixivArtistExtractor` / `PixivJsonClient` / `PixivRequestGuard`，作品索引、分页、Ugoira | 仅单作品 Pixiv 图片与 Ugoira（`media_resolver.resolve_pixiv`、`PlatformEngine` Ugoira、`FFmpegHelper`） | 补齐画师资料/作品索引/分批作品页/Ugoira 资源识别/任务转换 |
| 统一主页解析架构 | 主页链接识别、稳定资源 ID、游标/offset、去重、取消、失败保留 | 无 | 新增统一 `ProfileParseJob` 生命周期、资源模型、适配器和任务转换 |
| X/Pixiv 请求保护 | 平台隔离队列预算、429/403/登录跳转、Retry-After/x-rate-limit-reset、警告持久化、元数据缓存 | 无独立 X/Pixiv 主页请求保护（yt-dlp/requests 自有重试） | 新增磁盘持久化请求保护、跨进程锁、冷却/警告确认、元数据 TTL 缓存、SSE 保护状态同步 |
| 批量并行解析/预取 | BatchQueue 跨平台并行、同平台串行；BatchPreparation 预取；解析并发独立于下载并发 | BatchManager 逐条串行解析；每次重新解析 | BatchManager 改为跨平台并行（最多 3 个不同平台）、同平台串行、批次 SSE 增量推送；新增 `BatchPreparation` |
| 元数据快照/结果缓存/过期地址恢复 | MetadataSnapshots 10 分钟、按账号/代理失效；过期媒体地址刷新 | `ImageEngine._posts` 32 条/10 分钟缓存，但无过期 URL 刷新 | 保留旧缓存；增加缓存快照失败时受控单次刷新（有界、不匿名绕过认证）；主页任务持久化游标/结果 |
| 媒体完整性校验 | `MediaVerifier`、`GifInspector`、图片魔数/尺寸检查 | 视频/封面/GIF 校验已有；图片任务缺少独立解码验证 | 新增 `engine/image_verifier.py` 并接入图片任务导出前校验（ZIP/视频沿用既有校验） |
| HTTP Range 续传校验 | `HttpRangePolicy` | yt-dlp 自己处理续传，无独立策略模块 | 新增 `engine/http_range.py` 校验策略及单元测试；现有 yt-dlp 下载链路保持不变 |
| 代理连通性测试 | `ProxyConnectivityTester`：国内/国际站点、耗时、错误分类、免 Cookie CORS | 设置页仅保存/清空代理文本，无测试 | 新增 `/api/network/proxy-test`、`engine/proxy_test.py` 与设置页测试按钮/分平台结果 |
| 系统通知 | Android 通知渠道（完成/批量/错误） | 仅托盘气泡用于规则提示，无任务完成/失败系统通知 | 新增 Windows `AppNotificationManager` 通知服务（合并、前台抑制、开关、点击定位）；托盘气泡回退 |
| 本地视频转 GIF | `LocalGifConverter` + FFmpeg | 仅有远程任务 GIF/`convert_to_gif` | 新增 `engine/local_gif.py`、API 与首页“视频转 GIF”选择入口（临时文件/原子输出/取消清理） |
| 多账号资料隔离 | `SessionRepository` 账号/会话切换与作用域 | `SessionStore` 单平台内置会话 + 自定义 Cookie 档案；无主页账号选择 | 主页解析支持 `accountId`（自定义 Cookie 档案）、作用域哈希隔离/缓存失效、首页账号档案选择与持久化 |
| 主页 UI 整合 | Android 首页结果区 | WinUI 已有图文结果区/虚拟化网格/看图 | 复用 WinUI 现有图文工作区：主页信息头、增量追加、选择/全选/导出/停止/继续/保护警告、动图格式选择 |
| Windows 现有功能回归基线 | — | 任务/批处理/规则/会话/内置浏览器/播放器/看图/托盘/小窗/材质等 | 保留原有路由/模型/任务引擎，仅做增量补丁；见回归测试 |

## 2. 本次完成的移植与修复

### Phase 1：核心媒体能力
- **统一主页模型**（`windows/core/profile_models.py`）
  - `ProfileResource` / `ProfileArtwork` / `ImagePost` / `ProfileParseJob` / `ProfileParseRequest` / `ProfileDownloadRequest` / `ProfileError`。
  - 兼容既有图文 `ImagePost` 同名字段（`resources`、`platform`、`title`、`route` 等），同时增加 `profileUserId/profileCursor/profileComplete/artistUserId/artistArtworkIds/artistOffset/artistComplete`。
- **X 用户主页**
  - 链接识别严格校验协议/主机/端口/保留词；支持 `x.com/<user>`、`twitter.com/<user>/media` 等。
  - 单页解析（`x_profile_page_parse`，与 Android 内嵌 `omni_media.py` 协议一致）只读取本人时间线槽位，跳过转推、引用、推荐、非照片媒体与不可确认 URL；归一化为 `pbs.twimg.com/media/...&name=orig` 原图，并保留 `small` 预览地址。
  - 分页游标校验、无前进/空页不冒充完成、跨页身份一致、按稳定 ID 与 URL 去重。
  - 任务转换：按推文 ID 分组为 `https://x.com/<handle>/status/<id>` 的既有图片任务；支持逐图（`IMAGE`）与按推文归档（`IMAGE_ZIP`），ID 确定性生成并带合集信息。
  - 适配器使用 Windows 打包的 `gallery-dl`（`1.32.20`），有界 8 次分页请求、响应大小限制，所有请求经过 X 请求保护。
- **Pixiv 画师**
  - 链接识别支持 `pixiv.net/users/<id>`、`/en|ja|zh/users/<id>/artworks|illustrations|manga`，拒绝书签页、作品页与欺骗主机。
  - 资料 + 完整作品索引（`illusts` + `manga`，不含小说/推荐/书签，数字倒序），每批 20 个作品，作品页/动图元数据两两并发、保序合并。
  - 原图严格校验 `/img-original/` 与 `{id}(?:-32hex)?_p{n}.{ext}`；受限占位图 `limit_` 返回 `[AUTH_REQUIRED]`；Ugoira 校验帧时序 1..5000、延迟 1..60000、`.pximg.net/{id}_ugoira` 帧包与封面，输出 `UGOIRA` 资源引用既有 `PlatformEngine` 下载/FFmpeg 编码管线。
  - 任务转换支持逐图/按作品归档（`IMAGE`/`IMAGE_ZIP`）、Ugoira `ugoira_gif`/`ugoira_mp4`/`ugoira_zip`，每次选择上限 500 个任务。
- **统一生命周期与接口**
  - 状态机：`queued → resolving → partial | waiting | cancelled | failed → completed`，另支持 `partial` 多次续页（X 每次最多 100 页、Pixiv 每次最多 100 个作品），保留已经确认的结果与游标/offset。
  - 新建任务去重：相同规范 URL + 同一账号/代理/会话作用域下，活跃/部分/等待任务复用；完成结果 10 分钟内直接复用，避免重复请求。
  - SSE：`profile_update`、`profile_guard`；任务完成/失败/停止/恢复均更新 `profile_update`；断线重连后客户端拉取当前任务恢复状态；后端解析协程不因 SSE 断开而重启。
  - 持久化：`profiles.bin`（DPAPI 保护 + 原子替换 + `DeferredSnapshotWriter` 合并写），保存游标、确认资源、作品分组、账号作用域哈希；重启时把 `queued/resolving` 标记为可继续的 `waiting`（`RECOVERED`）。不落盘原始网页响应，不存 Cookie/代理凭据（`proxyUrl` 仅显示脱敏值）。
  - 下载任务提交幂等：确定性任务 ID + 作业内选择哈希/`idempotencyKey` 复用；重复提交返回原任务。
  - 批量入口支持主页/画师链接：等待解析完成后自动使用既有 `/api/download` 任务系统归档入队（有界等待、不完整则拒绝）。
- **X/Pixiv 请求保护**（`windows/engine/request_guard.py`）
  - 平台独立状态文件/锁：`request_guards/x.json|pixiv.json`，`file_lock` + 原子写入，重启保留冷却与警告。
  - 分通道间隔：X `api 2000 / image 1000 / media 250 / global 250 ms`；Pixiv `api 2000 / media 1000 / image 1000 / global 500 ms`。X 与 Pixiv 互不阻塞。
  - 429 / 登录跳转 / API 401/403 / 503+Retry-After / `x-rate-limit-remaining:0` / JSON `errors` 代码（88→429，32/64/89/326→401）/ HTML 验证页均触发保护；解析 `Retry-After` 秒数或 HTTP-date、`x-rate-limit-reset`；无服务器期限时仅进入警告阻塞，不臆造 15 分钟等待；旧状态迁移保留更长服务器期限。
  - 警告需显式确认；确认不抹除服务器冷却；损坏状态按 fail-closed 处理。
  - `MetadataCache`：GET `/ajax/` JSON 缓存 3 分钟、最多 128 条/8MB，键包含 URL+Cookie+代理；错误响应与 `no-store` 不缓存。
  - 保护状态通过任务 `protection` 字段与 `/api/profiles/guards` 暴露给前端，前端在主页卡片显示等待/警告并提供“继续解析”（自动确认当前警告后恢复）。
- **主页 UI 整合**（`HomeViewModel.cs` / `HomePage.xaml(.cs)`）
  - 复用首页既有图文结果卡片与虚拟化 `ItemsRepeater`；无新一级导航/独立主页。
  - 自动识别 X/Pixiv 主页链接：后端 `/api/media/analyze` 返回 `kind: "profile"`；首页输入区显示账号档案选择器。
  - 主页头：头像（经缩略图代理）、平台标签、名称/作者、资源与作品进度、状态文案、进度条；支持加载中/空结果/错误/警告状态。
  - 增量资源同步：同前缀资源仅追加，不重建已有卡片，保留用户已取消的选中状态；选中计数/按钮实时更新。
  - 操作：全选、取消全选、停止解析、继续解析、导出 ZIP、保存选中原图、Pixiv Ugoira 格式选择（GIF/MP4/ZIP）；Shift 点击范围选择、Ctrl+A/全选/取消全选快捷键、Ctrl 多选沿用逐项复选框。
  - 动画复用现有 `Motion.Reveal`、`Motion.ItemsMotion`、卡片选中动效与设计令牌；未引入每张卡片常驻动画或全局重排；最新解析请求 generation 生效，迟到结果不覆盖新任务。

### Phase 2：效率与可靠性
- 批量调度升级（`core/batch_manager.py`）：跨平台并行（默认 3，最多 4），同平台串行；解析调度并发与下载任务并发（`_DynamicSemaphore` 1..10，在线调整已有测试覆盖）完全独立；批次状态变更推送 `batch_update` SSE。
- `engine/batch_preparation.py`：内存型预取器（2 并发、平台互斥、TTL 30 秒、移除/重加 token 失效、失败不风暴、显式 await 重试），对应 Android `BatchPreparation`。
- 图片过期地址恢复：当任务使用了缓存快照且下载失败为 `CONTENT_UNAVAILABLE/AUTH_REQUIRED/ACCESS_DENIED` 时，刷新同一作品一次（有界，不匿名绕过认证）。
- 图片完整性校验：下载成品（非 IMAGE_ZIP）在导出前由 Pillow/GIF 检查完整解码，失败返回 `[POSTPROCESS_FAILED]`。
- SQLite 等既有存储未改；`profiles.bin` 与现有 `batches.bin`/`tasks.json` 同级、独立格式版本，未破坏旧配置/任务/Cookie。

### Phase 3：账号与辅助能力
- 代理连通性测试：后端一次性 HEAD 探测（国内站点、国际站点、X、Pixiv），免 Cookie、`trust_env=False` 不回落系统代理、不修改已保存配置；分类 `TIMEOUT/DNS/PROXY_AUTH/PROXY_UNREACHABLE/TLS/PROXY_ERROR/TARGET_SERVICE/CONNECTED`，掩码代理凭据，返回每站耗时与总耗时；设置页新增“测试当前代理/取消测试”和结果面板（按钮测试当前输入，不自动保存）。
- 本地视频转 GIF：后端流式复制到隔离临时目录、FFmpeg 调色板转换、`verify_gif` 校验、原子替换最终 `.gif`，取消/失败清理中间文件；转换并发上限 2，优雅关停时取消活动转换；首页提供“视频转 GIF”选择入口，支持取消。
- Windows 原生系统通知：`AppNotificationService`（`AppNotificationManager`）仅发送完成/批量完成/异常汇总；850ms 合并窗口；前台可见时抑制重复系统通知；只通知终态，不通知进度/分片；点击通知可恢复主窗口、跳转任务页并定位文件；设置→常规新增“系统通知”开关（本地状态 + 后端 `notificationsEnabled` 持久化）；系统不支持/显示失败时回退托盘气泡。
- 多账号资料：主页解析请求支持 `accountId`（`custom_cookies` 档案）；任务作用域包含内置会话代次 + 自定义档案更新时间/索引版本 + 代理；只有使用所选档案时才读取该档案 Cookie；删除/停用/更换账号或代理后旧解析任务不能静默续页（`[AUTH_REQUIRED]`）；首页记住上次账号选择（`LastProfileAccountId`）。

## 3. 修复的 Windows 既有缺陷（无重复开发）
- `core/task_manager.py::add_task` 支持传入确定性 `task_id` 与 `schemaVersion`；已存在同 ID 时直接返回，防止主页/重复消息重复入队并保留旧调用方默认行为。
- 请求保护/主页解析使用统一原子写入与延迟持久化，避免高频同步磁盘写。
- 设置/状态模型新增字段均提供安全默认值（`notificationsEnabled=true`、`LastProfileAccountId=""`），旧 `winui_state.json` / `config.json` / `tasks.json` / 会话文件无需清理或重新登录。
- `BatchManager` 取消/删除/清空语义保持原测试通过；仅增加跨平台并行与 SSE 通知。
- WinUI 后端最低兼容版本从 `1.7.63` 提升至 `1.7.75`，确保新客户端拒绝旧核心（避免 `/api/profiles/*` 404），部署时必须同时替换核心后端。

## 4. 修改与新增文件

### 新增（Windows 后端/测试）
- `windows/core/profile_models.py`
- `windows/engine/request_guard.py`
- `windows/engine/profile_inputs.py`
- `windows/engine/profile_adapters.py`
- `windows/engine/profile_service.py`
- `windows/engine/proxy_test.py`
- `windows/engine/local_gif.py`
- `windows/engine/image_verifier.py`
- `windows/engine/http_range.py`
- `windows/engine/batch_preparation.py`
- `windows/tests/test_profile_platform_port.py`

### 新增（WinUI）
- `windows/winui3/src/OmniDownloader.WinUI.Core/Models/ProfileModels.cs`
- `windows/winui3/src/OmniDownloader.WinUI/Services/AppNotificationService.cs`
- `windows/winui3/tests/OmniDownloader.WinUI.Tests/ProfilePortApiAndStateTests.cs`

### 修改（Windows）
- `windows/core/config.py`：`notifications_enabled` 默认与读写。
- `windows/core/task_manager.py`：确定性任务 ID / schemaVersion 幂等。
- `windows/core/batch_manager.py`：跨平台并行调度、SSE `batch_update`。
- `windows/engine/images.py`：过期快照单次刷新、图片完整性校验。
- `windows/omni_server.py`：版本 1.7.75；`/api/media/analyze` 主页识别与账号参数；`/api/profiles/*`；`/api/network/proxy-test`；`/api/local/video-to-gif`；批量主页链接；设置通知字段；停机排空/取消。
- `windows/build_release.py`：版本 1.7.75，打包 `gallery_dl` 与新增隐藏模块。
- `windows/winui3/build_winui.ps1`、`windows/winui3/src/OmniDownloader.WinUI/OmniDownloader.WinUI.csproj`：版本 1.7.75。
- `windows/winui3/src/OmniDownloader.WinUI.Core/Models/ApiModels.cs`：AnalyzeRequest accountId、AppSettings/UpdateSettings notificationsEnabled。
- `windows/winui3/src/OmniDownloader.WinUI.Core/Services/OmniApiClient.cs`：主页解析/控制/任务/保护确认、代理测试、本地 GIF API。
- `windows/winui3/src/OmniDownloader.WinUI.Core/Services/LocalStateService.cs`：通知开关、上次主页账号选择。
- `windows/winui3/src/OmniDownloader.WinUI.Core/Services/BackendProcessManager.cs`：最低后端版本 1.7.75。
- `windows/winui3/src/OmniDownloader.WinUI/Services/AppServices.cs`：通知服务单例。
- `windows/winui3/src/OmniDownloader.WinUI/ViewModels/HomeViewModel.cs`、`Views/HomePage.xaml(.cs)`：主页任务、账号档案、增量网格、停止/继续、快捷键、本地 GIF 入口。
- `windows/winui3/src/OmniDownloader.WinUI/ViewModels/MainViewModel.cs`、`MainWindow.xaml.cs`：SSE profile/batch/guard 事件、重连恢复、通知点击定位、前台状态。
- `windows/winui3/src/OmniDownloader.WinUI/ViewModels/SettingsViewModel.cs`、`Views/SettingsPage.xaml`：代理测试、系统通知开关。
- `windows/winui3/src/OmniDownloader.WinUI/Helpers/NativeShellHelper.cs`：视频文件选择器。
- `windows/winui3/tests/OmniDownloader.WinUI.Tests/DomainLogicAndApiTests.cs`：后端版本夹具更新至 1.7.75。

### 共享本地化资源（本地化审计要求）
- `windows/winui3/src/OmniDownloader.WinUI.Core/Assets/strings.json`：新增主页解析/代理测试/通知/本地 GIF 多语言词条。
- `windows/web/static/strings.json`、`OmniDownloader-iOS/OmniDownloader/Resources/strings.json`：仅补充后端新增进度词条 `正在解析主页…`、`正在继续解析…`（审计 `windows/tests/test_localization_catalog.py` 要求共享 key 全目录覆盖；未修改 iOS 功能代码）。

### 文档/产物
- `docs/WINDOWS_PROFILE_PORT_1.7.75.md`（本文件）。
- 核心包：`windows/dist/1.7.75/OmniDownloader_Core/`、`windows/release/OmniDownloader_Core-1.7.75.zip`。
- 前端发布：`.local/publish-1.7.75/`。
- 正式客户端替换备份：`F:\AGENT\Gemini\下载器\.local\client-replacement-20261217-215221\`（previous-frontend / previous-core / user-state 备份；另含 `RESTORE.txt` 恢复说明）。

## 5. 新增 API / 模型 / 状态摘要
- `POST /api/media/analyze`（已有入口）：X 主页/Pixiv 画师 URL 返回 `{"kind":"profile","data":ProfileParseJob}`；请求可选 `accountId`。
- `POST /api/profiles/parse`：`{url, accountId?, pageLimit?, idempotencyKey?, clientSource?}`。
- `GET /api/profiles/jobs`、`GET /api/profiles/jobs/{id}`。
- `POST /api/profiles/jobs/{id}/cancel`、`/resume`；`DELETE /api/profiles/jobs/{id}`；`POST /api/profiles/jobs/clear`。
- `POST /api/profiles/jobs/{id}/tasks`：`{selectedIds[], archive, animationFormat, clientSource?, idempotencyKey?, duplicatePolicy?}`，返回 `{status,idempotent,jobId,taskIds,count,tasks}`。
- `GET /api/profiles/guards`；`POST /api/profiles/guards/{platform}/acknowledge` `{warningId}`。
- `POST /api/network/proxy-test`：`{proxyUrl?}`（省略测试已保存配置；空串测试直连；不保存）。
- `POST /api/local/video-to-gif`：`{sourcePath, outputDir?, maxDuration?}`。
- SSE 事件：`profile_update`、`profile_guard`、`batch_update`（原有 `task_update`/rules 事件保持不变）。
- 持久化：`profiles.bin`（DPAPI，版本 1，最多 30 个任务，不含公开响应原文/凭据）；`request_guards/{x,pixiv}.json`（policyVersion=2）；`winui_state.json` 新字段 `NotificationsEnabled`/`LastProfileAccountId`；`config.json` 新字段 `notifications_enabled`。

## 6. 验证结果

### 自动化测试
- Windows 后端：`PYTHONPATH=仓库根;windows python -m pytest windows/tests -q` → **507 passed**（含新增 20 项主页/保护/代理/GIF/批次/压力测试；本地化审计 0 errors）。
- WinUI Core 测试：`dotnet test tests/OmniDownloader.WinUI.Tests/... -c Release` → **398 passed**。
- WinUI 客户端 Release 编译：`dotnet build ... -c Release -p:Platform=x64` → **0 warning, 0 error**；`dotnet publish ... --self-contained` 成功。
- 打包核心冒烟：启动 `windows/dist/1.7.75/OmniDownloader_Core/OmniDownloader_Core.exe --host 127.0.0.1 --port 59430`，`/api/settings.version=1.7.75`、`notificationsEnabled=true`，`/api/profiles/guards` 返回 X/Pixiv 独立策略，非法解析返回 400，非法代理返回 400。

### 模拟后端 + 真实 WinUI 界面验收（隔离状态目录，未触碰正式用户数据）
- 启动临时模拟后端（真实 FastAPI 路由 + 假 X/Pixiv 适配器 + 本地生成缩略图），启动 `publish-1.7.75` 独立实例（`BackdropStyle=solid`）截图核对：
  - X 主页输入后显示账号档案选择器；解析中显示部分结果（3 张）、停止按钮、进度/状态；完成后增量变为 8 张，已有卡片未重建。
  - 停止解析保留 1/1 项并切换为“继续解析”按钮；继续后从游标续页完成 2/2，未重新请求已完成页。
  - Pixiv 画师显示“4 / 4 个作品 · 5 个资源”、Ugoira 格式下拉；点击“保存选中原图”生成 5 个任务（3 个 IMAGE、2 个 GIF/Ugoira，`selectedVideoFormatId=ugoira_gif`，URL 为作品页）并在任务页显示合集。
  - 设置→网络与代理：输入未保存的无效代理 `http://127.0.0.1:9`，点击“测试当前代理”显示总计耗时与 4 个站点分类结果，保存的 `proxyUrl` 仍为空。
  - 设置→常规：系统通知开关显示并写入本地状态与后端 `notificationsEnabled=false`。

### 正式客户端替换验证（按项目持续授权执行）
- 替换前确认正式客户端路径 `F:\AGENT\Gemini\下载器\windows\dist\1.7.65\OmniDownloader\OmniDownloader_WinUI.exe`，旧进程 PID 31204 / 核心 PID 36184，`/api/tasks` 共 23 项且活动任务 0。
- 备份后安全关闭旧客户端与核心（未强制结束），将旧核心目录移动到备份的 `previous-core/OmniDownloader_Core`，同时替换前端与核心；`COPY_FRONTEND=True COPY_CORE=True`，前端文件版本 `1.7.75.0`，`edition.json` 更新为 1.7.75。
- 以正式绝对路径重新启动：新客户端 PID 12392 / 核心 PID 14908（实际路径为 `F:\AGENT\Gemini\下载器\windows\dist\1.7.65\OmniDownloader\OmniDownloader_WinUI.exe`），窗口句柄创建、`Responding=True`。
- 验证结果：`/api/settings.version=1.7.75`、`/api/profiles/guards` 返回 X/Pixiv 2 项、`/api/tasks` 仍为 23 项全部 COMPLETED、活动 0；用户 `winui_state.json` 的 `BackdropStyle=acrylic`、`Theme=light` 保留，`config.json` 代理保留；`winui_crash.log` 维持 55319 字节（无新增崩溃）。正式窗口截图确认界面正常显示（保留用户选择的外观，首页包含新入口）。

### 性能/资源对比（同机隔离状态、同一模拟后端、solid 背景）
环境：Windows 10 Pro 19045，Release 自包含构建，窗口正常显示，测量启动到获得主窗口句柄时间、3.5 秒后工作集、随后 3 秒进程 CPU 平均占比；每版本 2 次取原始值：

| 版本 | 启动耗时 (ms) | 工作集 (MB) | 空闲 CPU (%) |
| --- | --- | --- | --- |
| 1.7.74 | 810 / 742 | 219.6 / 218.8 | 2.08 / 0.52 |
| 1.7.75 | 719 / 758 | 219.1 / 221.2 | 1.56 / 2.08 |

结论：启动、内存、空闲 CPU 处于测量波动范围，无显著回退。未测量真实 1000 项 UI 滚动帧率；后端 1000 资源分页增量压力测试在 15 秒阈值内通过（实际约 1–2 秒），批量并行与重复停止/恢复测试通过。

## 7. 未完成项、已知限制与未验证范围
- **真实平台在线验收未执行**：本机无真实 X/Pixiv 登录会话，且按任务要求不对真实平台压测；X gallery-dl 适配、Pixiv HTTP 适配器与请求保护通过模拟/静态校验，真实登录账号的分页、429/验证码/受限作品/真实下载需在有效会话设备上人工验收。
- **真实 Ugoira/图片/视频端到端下载未在本轮重新验证**：转换与下载复用现有 `PlatformEngine`/`ImageEngine`/`FFmpegHelper`；任务创建、资源校验、参数传递已测试；FAKE 后端任务因模拟 URL 无真实文件而显示失败，未作为真实下载成功证据。
- **本地视频转 GIF 真 FFmpeg 执行未在界面验收中完成**：后端单元测试使用受控伪转换器验证了成功、失败清理、取消；实际 FFmpeg 调色板转换沿用既有 `FFmpegHelper.convert_to_gif`（已有实现未改）。
- **Windows 原生 Toast 的实际桌面展示未截图确认**：`AppNotificationManager` 代码已编译并通过启动验证，设置开关同步、合并/前台抑制逻辑已实现；受系统通知设置/焦点策略影响，通知弹窗外观与点击联动需在正式环境触发一次任务完成后确认；失败时会回退托盘气泡。
- **代理测试的真实 HTTPS 代理/需认证代理/TLS 错误**：本地 HTTP 代理成功/407/503/拒绝连接/超时与 DNS/认证/TLS 分类已覆盖单元测试；HTTPS 代理桥接依赖 requests/urllib3 行为，真实网络路径未实测。
- **多账号**：后端账号作用域隔离、作用域失效、UI 选择器与持久化已实现；多个真实自定义 Cookie 档案的真实解析切换未联网验证。
- **Web 客户端**：未新增独立主页 UI；X/Pixiv 主页结果接入 WinUI 首页与后端 API，Web 端若直接调用旧图文流程未单独改造（非本次 Windows 原生客户端范围）。
- **性能**：未做 1000 项 UI 长列表帧率/滚动 profiling；仅做了后端增量/并行压力测试与启动/内存/CPU 对比。

## 8. 后续操作
1. 在具备真实 X/Pixiv Cookie 的设备上验证：登录会话解析、受限/429 提示与恢复、Ugoira GIF/MP4/ZIP 实际导出、图片原图下载。
2. 在正式客户端触发一次下载完成/失败验证 Windows 通知展示与点击定位（或在系统设置确认通知权限）。
3. 如需更新到正式客户端：使用 `.local/publish-1.7.75` 与 `windows/dist/1.7.75/OmniDownloader_Core` 成对替换，保留用户 `%LOCALAPPDATA%\OmniDownloader` 配置、任务、会话与下载文件；旧前端/核心备份见 `.local/client-replacement-*`。
