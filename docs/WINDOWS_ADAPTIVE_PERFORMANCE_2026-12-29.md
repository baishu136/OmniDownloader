# Windows 自适应性能模式与验收记录

在「设置 → 常规 → 性能模式」选择自动、节能、均衡或性能。旧配置默认使用自动。手动档位不随电池切换，内存压力和后台收缩仍生效。设置保存在本机的 `winui_state.json` 中。

## 预算

| 档位 | 图片 LRU | 预解码屏数 | 解码并发 | 解析 / FFmpeg 上限 | mpv 前向 / 回退 | 空闲实例 | 后台收缩 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 节能 | 80 MiB | 0.5 | 2 | 2 / 1 | 48 / 12 MiB | 0 秒 | 30 秒 |
| 均衡 | 192 MiB | 1 | 4 | 4 / 2 | 128 / 32 MiB | 30 秒 | 150 秒 |
| 性能 | 448 MiB | 2 | 4–8 | 8 / 4 | 256 / 64 MiB | 60 秒 | 360 秒 |

- 自动模式按物理内存和逻辑核心数的短板选择档位。内存不超过 8 GiB 或少于 6 核时使用节能，至少 24 GiB 且至少 12 核时使用性能，其余使用均衡。5 核按未达到均衡门槛处理。电池供电降一档，最低为节能。
- 性能档解码并发为核心数减 2，限制在 4 到 8 之间。解析和混流分别再受核心数减 2 和核心数除以 3 取整限制，最低为 1。保留用户的最大下载并发和同平台串行约束。缩减并发只影响后续准入。
- 每 30 秒检查内存和供电。内存负载达到 85% 时图片预算减半，停止预热，解码并发最多为 2，解析与混流各为 1。负载降至 75% 时恢复。后台超过档位延迟后图片预算再缩至四分之一。后台持续至少 5 分钟且收缩累计至少 8 MiB 时，最多请求一次非阻塞优化回收。
- 图片按解码后的宽 × 高 × 4 计费，图库大图缓存另计保留的原始字节。预算只覆盖可淘汰缓存。当前显示的图像、临时解码缓冲、XAML、合成器、播放器和运行时均可能额外占用内存。
- 前台静止 420 毫秒后允许预热。点击、滚动、切页、后台和压力变化会取消等待中的预热任务。已经进入原生解码的操作可能在返回后才响应取消。
- 本地核心读取由启动进程写入的 `resource-budget.json`，校验父进程标识。无需更改后端 API。诊断见状态目录下的 `logs/performance.log`，在启动、预算变化、收缩与播放器生命周期事件时记录。

## 已验证

| 检查 | 结果 |
| --- | --- |
| 构建 | 项目声明的平台为 x64 / win-x64。Debug 和 Release 通过，普通自包含 Release 发布成功，关闭性能探针。另将提交内容单独导出构建，Release 零错误、零警告。 |
| .NET 测试 | 工作目录 480 项通过。仅导出本次提交及其 Git 基线的独立版本通过 466 项，区别来自工作目录已有的其他测试。 |
| Python | 并发、批处理、子进程和解析相关测试 42 项通过。Windows 全量运行 595 项通过、3 项失败、8 个警告。 |
| 设置 | 在真实窗口验证四种模式、四种语言、搜索命中和重启保留节能档。本机约 32 GiB、16 个逻辑核心，插电自动选性能。无压力时本地核心预算文件实测为 2/1、4/2、8/4。 |
| 图片 | 初次以 242 条合成任务滚动。修正缩略图解码后，首页同一样本计费从 3,686,400 降到 449,792 字节。打开 240 张 1280×720 图片的 ZIP，网格首尾往返 3 轮，6 次停下均有响应，进程私有内存约 436–449 MiB。唤醒后截图确认可见缩略图正常显示。 |
| 压力 | 实机负载达到 85% 后，节能档前台缓存上限从 80 降至 40 MiB，记录保留 41,426,176 字节。另一次后台性能档在 85% 和 75% 两个采样点分别降到 56 MiB、恢复到 112 MiB。 |
| 视频 | 实际打开、关闭并快速重开本地 MP4。均衡档 libmpv 前向 128 MiB、回退 32 MiB，两个参数返回值均为 0。最后一次关闭后约 30.02 秒记录空闲释放。节能档 48/12 MiB 设置成功。 |
| 托盘 | 高压下节能档驻留约 4 秒无收缩，约 34 秒触发收缩，缓存计费降至 9,695,488 字节。再次启动同路径唤醒原窗口，两个场景的窗口句柄恢复分别约 394 和 399 毫秒，含启动第二个进程与单实例通知时间。另一次后台满 5 分钟仅记录一次温和回收请求。 |
| 本机更新 | 已核对原入口、活动任务与文件句柄，正常退出，备份程序后替换 6 个 WinUI 文件和核心可执行文件。原入口重启成功，确认窗口响应、本地核心连接、任务、设置、会话及崩溃日志。版本号保持原值。备份位于 `.local/adaptive/previous-client-20261229-152820/`。 |

### 既有失败与复测范围

全量 Python 失败项为 `test_audit_localization_passes_with_zero_errors`、`test_native_settings_subtitles_and_search_descriptions_are_audited`、`test_all_owned_static_ui_copy_has_locale_entries_and_safe_placeholders`。对比改动前后，审计中的 88 条缺失记录完全相同，涉及既有快捷键、协议及 iOS 文案，另有断言仍要求已移除的设置副标题。本次新增 5 个键在四种语言中均已验证。

仍需在低内存设备及笔记本实测插拔电源、不同 DPI 和超长图库滚动。在真实多平台工作负载下测量解析与混流吞吐，并复测音频和性能档 60 秒释放。上述窗口恢复时间与进程内存为抽样值，未测量首帧耗时、逐帧掉帧率、1 帧内让权或长时间堆增长。

## 提交和文件清单

| 提交 | 内容 |
| --- | --- |
| `e50e167` | 硬件档位、预算、像素 LRU 与测试 |
| `c72ece5` | 解析与 FFmpeg 共享并发限制 |
| `35c1b7b` | 图像、播放器和窗口生命周期接入 |
| `e4ffee3` | 设置、搜索、持久化与本地化 |
| `578396b` | 固定尺寸缩略图和按序唤醒解码队列 |

以下为 28 个代码、资源与测试文件，另有本验收记录。

- `windows/core/batch_manager.py`
- `windows/core/resource_budget.py`
- `windows/engine/bilibili_extractor.py`
- `windows/engine/ffmpeg_helper.py`
- `windows/engine/subprocess_util.py`
- `windows/engine/ytdlp_engine.py`
- `windows/tests/test_resource_budget.py`
- `windows/winui3/src/OmniDownloader.WinUI.Core/Assets/strings.json`
- `windows/winui3/src/OmniDownloader.WinUI.Core/Services/BackendProcessManager.cs`
- `windows/winui3/src/OmniDownloader.WinUI.Core/Services/ComponentRegistryService.cs`
- `windows/winui3/src/OmniDownloader.WinUI.Core/Services/LocalStateService.cs`
- `windows/winui3/src/OmniDownloader.WinUI.Core/Services/PerformanceProfileService.cs`
- `windows/winui3/src/OmniDownloader.WinUI.Core/Services/PixelCache.cs`
- `windows/winui3/src/OmniDownloader.WinUI/Controls/NativeImageGalleryView.xaml`
- `windows/winui3/src/OmniDownloader.WinUI/Controls/NativeImageGalleryView.xaml.cs`
- `windows/winui3/src/OmniDownloader.WinUI/Controls/Settings/SettingsSearchCatalog.cs`
- `windows/winui3/src/OmniDownloader.WinUI/Helpers/ImageDecodePipeline.cs`
- `windows/winui3/src/OmniDownloader.WinUI/Helpers/NativeShellHelper.cs`
- `windows/winui3/src/OmniDownloader.WinUI/MainWindow.xaml.cs`
- `windows/winui3/src/OmniDownloader.WinUI/Services/AppServices.cs`
- `windows/winui3/src/OmniDownloader.WinUI/Services/AppUpdateService.cs`
- `windows/winui3/src/OmniDownloader.WinUI/Services/MpvEngine.cs`
- `windows/winui3/src/OmniDownloader.WinUI/Services/PerformanceRuntime.cs`
- `windows/winui3/src/OmniDownloader.WinUI/ViewModels/SettingsViewModel.cs`
- `windows/winui3/src/OmniDownloader.WinUI/Views/SettingsPage.xaml`
- `windows/winui3/src/OmniDownloader.WinUI/Views/SettingsPage.xaml.cs`
- `windows/winui3/src/OmniDownloader.WinUI/Views/TasksPage.xaml.cs`
- `windows/winui3/tests/OmniDownloader.WinUI.Tests/PerformanceProfileTests.cs`
