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
