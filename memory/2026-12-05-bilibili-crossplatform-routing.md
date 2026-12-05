# Bilibili 分流错误与跨平台封面复查

日期：2026-12-05，Asia/Shanghai。基线 `e1acfd8`，开始时工作区干净。状态：DONE_WITH_CONCERNS——已确认的应用层问题均已修复并验证；日本用户网络中的底层拒绝原因尚未确认，不能宣布所有地区下载问题已解决。

## 反馈与复现边界

用户提供日本 Windows 用户截图及短链 `https://b23.tv/9eo1geA`，并确认对方使用 1.7.65。截图错误为 `[NO_MEDIA] 需要B站单条动态或opus图文链接`；同一网络浏览器能否播放、是否使用代理尚未确认。

匿名公开请求中，短链经 302、301 跳转至 `https://www.bilibili.com/zh-Hans/video/BV1o7k1z2EZf/`，标题“正源司陽子のannx20261203”。信息与播放接口均 code=0，返回 4 条 DASH 视频、3 条音轨、时长 3,479,978ms。视频和音频分别仅请求并读取 4096 字节初始化段，HTTP 206、MP4 ftyp 合法。没有下载约 58 分钟全片，也没有日本出口实测，因此不能将此结果写成完整下载成功或日本网络通过。

## 实际根因与修改

### Windows

`/api/media/analyze` 原来把所有 B 站 URL 都视为可在视频、图文解析器间回退。当视频解析返回 MEDIA_UNCONFIRMED 或 EXTRACTOR_CHANGED，图文解析器对 BV 视频必然再报“需要动态或 opus”，第二个错误掩盖第一个。截图是该错误覆盖链的结果，本身不能证明底层失败来自地区、网络、风控或账户。

现在先解析 B 站短链，再按实际内容路径分流。BV/av/bangumi 视频路径只走视频解析；支持 `ja-JP`、`zh-Hans` 等路径前缀。动态/opus 走图文；未知类型仍可尝试两者，但双失败保留首次异常。信息接口复用原有错误分类，保留平台数值 code 和脱敏 message。没有加入海外专用线路、权限绕过、无上限重试或降低媒体真实性要求。

封面复查同时发现任务调度遗漏：即使 COVER 已有 `thumbnailUrl`，B 站等专用下载器仍可能先请求视频详情或播放权限。现由调度器直接交给既有封面图片路径，所选图片不再依赖视频可播放；图片验证、代理、会话、导出重试继续复用已有实现。Windows 分 P 正式封面原来已优先使用稿件 pic，不存在 iOS/Android 的首帧优先问题；增加了回归保护。

### iOS

iOS 首页对 B 站解析直接保留原异常，没有 Windows 同样的视频错误被图文覆盖的链路。但确有两项封面缺陷：分 P `first_frame` 优先于正式 `pic`；即使已有显式封面地址，也先读取或重取视频 metadata。

修正后正式 pic 优先，仅缺失时回退首帧；显式封面直接下载，缺失时才查 metadata。封面 ready 签名纳入所选图片地址，普通视频签名不变。UGC 各稿独立封面和界面布局未改。另将既有 `let isHdr=!(...)` 的赋值与前缀取反分开，仅修正空白，以通过现有 Swift 语法检查；旧 CI 在排队阶段取消，没有把它描述为已复现的旧 Xcode 编译失败。

iOS 短链跳转失败仍会返回原地址，这项既有行为没有日本网络失败证据，本轮未猜测性重写。

## 测试与构建证据

| 检查 | 实际结果 |
|---|---|
| Windows 路由旧逻辑红测 | 新增 16 项回归：15 失败、1 通过，复现错误覆盖、短链及语言路径分流缺失 |
| 显式封面调度旧逻辑红测 | 5 个平台/通用路径：3 失败、2 通过，证实不必要的视频调用；不是仅验证引擎内部辅助函数 |
| 最终 Windows 整套 | **208 项通过**，8 条既有警告；没有排除 Edge 集成项 |
| Windows 普通核心包 | `windows/build_release.py --mode core` 成功，1,297 文件清单；三个改动模块的包内 Python code object 与最终源码编译结果一致，未包含私人驱动或测试模块 |
| 真实 WinUI + 新核心 | 本地 PNG/JPEG/WebP 分别以 B站/抖音/TikTok 视频页作为任务 URL、独立封面作为 thumbnail，均保存成功、字节匹配；404/HTML 保留正确错误分类，任务页面显示完成/失败且保持响应 |
| 新核心真实 B 站入口 | 提供的短链返回 kind=video、正确 BV、4 个格式；无效 BV 的错误保留为 EXTRACTOR_CHANGED，不再出现动态/opus提示 |
| iOS 宿主检查 | 44 个 Swift 源文件、工程路径/ID及 5 个 YouTube 脚本 fixture 全部通过；该检查本身不是 Apple SDK 验证 |
| iOS macOS 原生 CI | [run 47385970366](https://github.com/baishu136/OmniDownloader/actions/runs/47385970366)，macos-15 / Xcode 16.4，结论 success，iOS 源码对应 `2b28a12` |
| iPhone 模拟器 | **20 项原生单测、2 项 UI 测试，0 失败**；新增 5 项封面测试全部实际执行并通过，含 LocalMediaServer 真实图片传输 |
| iPad 模拟器 | **2 项 UI/布局测试，0 失败** |
| iOS ARM64 Release | 未签名 IPA 构建成功，依赖审计 9 个二进制、errors=[]；下载后核对 CI SHA256 与 ZIP CRC，通过 |

旧 run `47384622675` 长时间排队且没有执行步骤，已由本轮取消，改为验证包含完整 iOS 修正的最新提交；不把旧 run 记为测试失败或通过。iOS CI 运行的四份 iOS 源码/测试与最终交付源码相同，后续提交仅改 Windows 及本记录。

## 本机 Windows 替换

确认正式入口仍为 `windows/dist/1.7.65/OmniDownloader/OmniDownloader_WinUI.exe`。替换前 API 确认无活动下载，按既有退出设置正常关闭所属客户端和核心，等待句柄释放；没有强制中止任何任务或无关进程。

差量备份位于 `.local/client-replacement-20261205-011712/`：旧核心 EXE、base_library.zip 两文件，以及 15 个关键用户资料文件，含 SHA256 清单和恢复说明，共 **16,284,892 字节**。未重复复制媒体缓存、浏览器 profile 或下载文件。

替换范围仅上述两个内置核心构建文件，1297 项产物校验一致。原 WinUI 前端及启动入口保留。正式入口已真实启动：所属核心路径/新 EXE 哈希匹配、API正常、首页/任务/设置导航可用；主题、配置、会话和任务身份/状态均保留，崩溃日志仍为 16,844 字节，无新增。隔离验收客户端和核心均正常退出。

## 可用产物与提交

- Windows 核心：`windows/dist/1.7.65/OmniDownloader_Core/`；ZIP：`windows/release/OmniDownloader_Core-1.7.65.zip`。核心 EXE SHA256：`7fde977580104764871dde86221f079a196e280c16574c0088aee5c20f3043f1`。
- iOS 未签名 IPA：`OmniDownloader-iOS/build/bili-followup/OmniDownloader-1.7.61-unsigned.ipa`，12,235,079 字节，版本仍为 1.7.61/build118。SHA256：`ce71443204aebd1c3cadc47d88dff8350d2bd308728333b280d86b246ca957a8`。未安装实体设备；模拟器测试不能替代实体 iPhone 或日本用户环境验证。
- iOS 封面修复：`ee194e6`；语法空白修正：`2b28a12`；Windows 修复：`d6fc05c`，均已安全推送 main。验收记录单独提交，最终 SHA 见交付回复和 Git 日志。

没有提高版本号，因此 Windows 显示 1.7.65 不足以区分历史包和本次修复包，应使用本次构建或提交标识进行复测。没有修改 Android、依赖锁或发布工作流，没有创建 Release 或 Tag；CI 使用既有验证工作流，产物仅保留为 CI 附件及本地构建。私人截图、日志、个人资料、采集内容、构建输出、Cookie 和备份均不提交。

日本用户的原始底层拒绝尚需在其网络下用新包复测；现在真实错误不会再被无关图文提示覆盖。未声称解除地区、版权或账户限制，也未宣称任何未经测量的性能提升。
