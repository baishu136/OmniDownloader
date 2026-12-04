# Windows 材质验证工具

`MaterialPrototype` 是独立 WinUI 3 技术原型，不启动后端或 SSE，不保存输入图像。只在明确授权后使用 `--allow-desktop-capture` 启动，系统采集提示保持启用。它检查 WGC→Win2D/D3D、主/小窗排除、GPU 变化标记，以及原生 HostBackdrop/Backdrop 的实际限制。原型并非正式客户端。

在 ASCII 路径的完整源码副本中先还原原型 NuGet 包，再生成本项目的 GPU 字节码和原生桥接：

```powershell
dotnet restore tools/materials/MaterialPrototype/MaterialPrototype.csproj -p:Platform=x64
./tools/performance/compile_glass_shaders.ps1 -Root $PWD
./tools/build_winui_graphics.ps1 -Root $PWD -Output "$PWD/windows/build/prototype-native/OmniGraphics.dll" -Win2DInclude "$env:USERPROFILE/.nuget/packages/microsoft.graphics.win2d/1.2.0/include"
dotnet publish tools/materials/MaterialPrototype/MaterialPrototype.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained true -o windows/build/material-prototype
./windows/build/material-prototype/MaterialPrototype.exe --allow-desktop-capture
```

可通过 `OMNI_PROTOTYPE_RESULT` 指定仅包含统计和错误信息的 JSON 文件。

正式客户端的视觉驱动使用 `tools/performance/backdrop_probe.py --live-materials --visual-case video`，需要带 `PERFORMANCE_PROBE` 的独立构建。它使用受控的其他进程窗口、真实本地视频以及黑白测试图案，不以纹理变化计数替代最终画面验证。系统排除机制不会为了录屏而关闭：照片在会话停止后拍摄最后实际 GPU 输出；动态记录是处理后的 GPU 结果，不保存原始 WGC 帧。此导出路径不进入普通构建。

`resources.py` 只读取进程 CPU/内存、PDH 应用/DWM GPU 引擎计数及 WM_NULL 往返，不采集图像。CPU 按整机逻辑处理器数归一化；GPU 是引擎计数之和，DWM 还包含其他应用和桌面负载，不能称为本应用独占开销。WM_NULL 响应也不等于帧时间。`compare_resources.py` 使用普通构建和只绘制背景的受控辅助窗口，对比静态/动态场景。

`native_threads.cpp` 仅用于独立原型的线程栈诊断，不生成进程转储或图像。实际窗口截图/录制使用已有 `capture_motion.cpp` 的严格所有权及遮挡检查；不得放宽检查来取得其他窗口的屏幕内容。
# 普通 Release 生命周期验收

`ordinary_material_stress.ps1` 通过 UI Automation 操作实际设置控件，支持
`-Cycles 200 -Rapid 100 -TrayPerMaterial 20 -Interleave`；`-Dual` 额外打开现有独立小窗。
只接受 `launch_isolated.py` 创建的隔离资料。`-Interleave` 在切换中执行移动、尺寸调整、
最大化及最小化，不能用仅在动画稳定后的隐藏测试代替。

客户端 `OmniDownloader-WindowMaterials` 是默认关闭的标准 EventSource，不提供测试命令或图像导出。
使用本地 dotnet-stack 所带诊断库构建 `MaterialTraceCollector`：
`dotnet build tools/materials/MaterialTraceCollector -p:DiagnosticsToolRoot=<工具的 tools/net8.0/any 目录>`。
依赖仅用于外部验收工具，不加入客户端。

`capture_lifecycle_regression.py --metadata <隔离启动资料> --collector <采集工具 DLL> --output <私有前缀>`
验证同步 ShowWindow、最后消费者停止、恢复后 GPU 首帧与场景呈现。EventPipe 会缓冲低频事件，
所以实时屏障使用 HWND 自排除状态，事件在停止采集后离线核验；事件间隔不是客户端渲染 FPS。
`ordinary_capture_permission.ps1` 用真实开关撤销/恢复已授予的采集权限，并检查材质与主题偏好不变。

`compare_resources.py --suspend-halftone` 增加最小化、隐藏和恢复的正常客户端对照；
`native_idle_soak.ps1 -HiddenSeconds 300` 保留五分钟隐藏段。原始结果、个人资料和备份放在 `.local/`，
不得提交。无法实际执行的锁屏、休眠、物理 GPU 重置或多显示器测试必须单列为未验证。

`deactivation_regression.py --client <普通构建> --output <全新私有目录> --theme dark --cycles 20`
用另一进程的专用小窗口实际接收焦点，并验证 `GetForegroundWindow`，分别记录五种材质失焦前、
失焦后及稍后画面。测试窗口必须位于截图区域以外；背景为工具自建的合成图案，仍拒绝任何外来
窗口覆盖截图区域，不修改采集自排除。`--no-images` 仅运行状态与响应检查，不能声称视觉验收通过。
可通过 `--collector <MaterialTraceCollector.dll>` 同时记录控制器配置、窗口活动与采集生命周期。
全屏应用抢占前台或覆盖测试区域时会失败，不能放宽保护或将该失败记作材质验证通过。

`ordinary_focus_cases.ps1` 覆盖双窗真实焦点互切、开始菜单、操作中心及 Alt+Tab。
UIA Invoke 可能激活按钮所在窗口，结果记录实际前台，不能据此声称主窗一直在后台。
`tray_capture_regression.ps1 -Metadata <隔离资料> -Output <私有 JSON> -Cycles 20 -RequireResume`
要求当前真正选中且授权半调，打开/取消原生托盘菜单，检查安全停止后的保护状态恢复。
失败时须结合 `capture-exclusion-denied` 的原生错误和窗口类诊断，不能忽略无法排除的窗口。
`visible_background_soak.py --metadata <隔离资料> --output <新私有目录> --seconds 300`
只生成受控动态背景并读取性能计数，不导出桌面图像；在重新激活前核验采集仍保持自排除。
`compare_resources.py --deactivation` 为激活/非激活分段，`--styles halftone` 可用于有依据的局部复测。
可见的静态、动态及恢复分段会确认测试窗口实际取得并保持前台，避免把后台旧包与前台新包混为同一场景。

`liquid_restore_regression.py --metadata <隔离资料> --output <新私有 JSONL> --iterations 3`
覆盖 Aero → 其余材质 → Aero 的往返及系统命令、最小化后托盘、隐藏后托盘三条恢复路径，
检查外观偏好未被临时状态覆盖、窗口线程仍响应。`--check-client-geometry` 另检查正常窗口
`WM_NCCALCSIZE(FALSE)` 的物理 RECT，避免 DPI 虚拟化掩盖非客户区内缩。此驱动不读取画面，
应另配受控背景观察器；`SC_RESTORE` 不代表已执行物理任务栏点击，消息延迟也不是 FPS。
