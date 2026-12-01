# 实时背景材质技术验证

本轮以第 006 轮已交付工作目录为基线，快照保存在 `.local/windows007/snapshot.json`，未丢弃基线已有改动。仅修改 Windows 材质、相关本地设置及验证工具。

## 原生采样与清透玻璃

实机：Windows 10 19045，RTX 4060 Ti，i5-12600K，32 GB，2560×1600，175% DPI，60/240 Hz。

独立 `tools/materials/MaterialPrototype` 不创建 AppServices、下载核心或 SSE。WGC 显示器纹理可通过同一 CanvasDevice 的 IDirect3DDevice 直接交给 CanvasBitmap，无需 CPU 帧读回或跨设备共享纹理。

原生 HostBackdrop + GaussianBlur 的 factory/连接成功，并不代表可调轻模糊可用。实拍中，半径为 0 与 2 的 HostBackdrop 均自带明显固定模糊，细线消失；普通 BackdropBrush 则不能获得窗口外背景。证据为 `.local/windows007/native-host-zero.png`、`native-host-two.png`、`native-local-two.png`。因此本机液态玻璃采用明确的兼容回退：原生透明合成 + 静态轻量光学边缘；不叠加根/卡片色罩，不把固定强模糊冒充 1–4 DIP，不启用采集。Default、Solid 和 Thin Acrylic 参数保持本轮基线。

HostBackdrop 不向应用开放可交给任意 HLSL 的原始像素纹理。原生 Composition effect graph 与可自定义的 GPU shader 是两种能力，不能以 effect factory 成功推断支持任意实时桌面半调。

## 实时半调管线

用户已明确授权半调采集，并要求保留系统提示。本地状态 `HalftoneCaptureAuthorized` 默认 false；旧配置选择半调不会自动授予权限。用户可在设置中授予或撤销。本机授权在正式交付时保存；液态玻璃不使用这项权限。

每个可见显示器共享一条 WGC 会话和一份低分辨率 GPU 缓存，主窗、小窗及跨屏片段复用同一设备/着色器。源纹理最大宽度 1024，根据处理/GPU 完成耗时可降低至 512，并调整背景处理频率至 15–30 Hz。输出网点以窗口正常像素分辨率生成，桌面物理坐标固定网点相位；UI、滚动和 Composition 动画不受该背景频率限制。

GPU compute 比较可见客户端区域，CPU 仅读取四字节变化标记。静态源不重复绘制半调；背景变化时先在 GPU 生成一份共享轻模糊结果，再供窗口采样。颜色来自实际背景，不使用固定配色或几何装饰。黑白亮度与深色反相和彩色模式复用同一 shader。

真实视频验证发现：对可变输入 bitmap 启用 effect CacheOutput 会造成“采样变化、最终画面停在首帧”。已改为显式关闭该缓存、仅在源变化时物化共享 GPU 结果；验收同时检查最终输出内容差异，变化计数不能单独作为视觉通过条件。纯黑首帧也必须强制提交，不能因与清空纹理 RGB 相同而跳过。

首次有效图像就绪前保持透明，不显示黑/白占位。就绪后通过现有 Motion 作 320 ms 淡入。黑白/彩色、深浅色参数从当前值进行有界过渡，可快速反向；没有空闲渲染定时器。

## 排除自身与生命周期

Windows 10 2004 起的 WDA_EXCLUDEFROMCAPTURE 用于排除本进程可见顶层窗口，保留原属性并在最后一条采集停止时恢复。等待 DWM 提交排除后才处理输入；新增弹窗也需重新确认排除，期间保留已渲染结果。排除失败、系统不支持或权限不可用时停止采集并明确标注壁纸回退，不采集自身递归。

隐藏、最小化、关闭和离开半调立即停止不再需要的会话；其他仍可见的半调窗口继续使用共用会话。显示器尺寸变化会重建对应源，关闭事件转为回退。多显示器分别维护源及回退状态。没有桌面截图、软件模糊、原始帧保存或上传。壁纸回退异步解码实际壁纸并按桌面坐标采样；无壁纸时使用应用背景，设置明确标注非实时桌面。

早期原型在后台跨 WinRT/Win2D 设备锁调用中阻塞。原生线程栈定位到 D2D/DComp 锁边界后，改为在设备所属 dispatcher 提交 Win2D/D3D 命令；GPU fence 异步查询，锁只在同一原生调用内持有，不跨 await。自定义 compute 使用独立 D3D context state，完整恢复 D2D 管线，避免隐式解绑 render target 破坏缓存状态。

## 验收边界

普通构建跨进程 ShowWindow 恢复测试发现，AppWindow.Changed 可处于 input-synchronous 消息回调内，此时直接调用 GraphicsCaptureSession.IsSupported 会返回 RPC_E_CANTCALLOUT_ININPUTSYNCCALL（0x8001010D）。同进程诊断驱动没有触发这个条件。采样源初始化改为投递到所属 dispatcher，待窗口消息返回后执行；不增加常驻轮询。对应官方错误定义见 [HRESULT Values](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-erref/705fb797-2175-4a90-b5a3-3918024b10b8)。普通构建异常保留本地错误日志，不包含采样图像。

系统排除采集机制也阻止其他录屏工具读取本应用。未为录制关闭正在运行会话的排除保护。完整客户端照片在停止会话后拍摄最后真实 GPU 输出；动态背景记录只导出受控测试图案/视频经实际 shader 处理后的最终结果，不保存 WGC 输入纹理。导出代码仅在 PERFORMANCE_PROBE 构建中存在，其额外开销不计入普通构建资源结论。

Windows 11 与实体多显示器环境未实测：此前已按用户要求取消 Win11 验证，本机仅有一块显示器。不得将这些环境标成通过。系统采集权限/限制始终优先，不请求无边框采集或绕过系统拒绝。

## 官方接口参考

- [HostBackdrop 的能力边界](https://learn.microsoft.com/en-us/uwp/api/windows.ui.composition.compositor.createhostbackdropbrush)
- [系统屏幕采集及提示](https://learn.microsoft.com/en-us/windows/apps/develop/media-authoring-processing/screen-capture)
- [窗口采集排除的版本要求](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setwindowdisplayaffinity)
- [Win2D 原生互操作](https://learn.microsoft.com/en-us/windows/apps/develop/win2d/interop)
- [D3D context state 恢复](https://learn.microsoft.com/en-us/windows/win32/api/d3d11_1/nf-d3d11_1-id3d11devicecontext1-swapdevicecontextstate)
