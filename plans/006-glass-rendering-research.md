# 玻璃渲染能力与参考项目

2026-12-01 核查源码；下载的完整审查副本及 tree/SHA 记录在 `.local/windows006/references/`。本轮自写 HLSL，不复制参考项目代码或引入其运行时。

| 项目与固定版本 | 实际输入与算法 | 许可证与采用判断 |
| --- | --- | --- |
| [nordify/css-liquid-glass](https://github.com/nordify/css-liquid-glass/tree/00cfe6f9b15b72211853f190206bec6493907454) | CSS backdrop-filter 与 SVG 位移；边缘法线、九宫格位移、Fresnel 反射；输入是网页内部背景 | LICENSE 为 MIT。参考几何/缓存思路，不引入 DOM、CSS 或截图 |
| [sohumsuthar/liquid-glass](https://github.com/sohumsuthar/liquid-glass/tree/fb0e2dd45c1c76f2385dabffbb448c1099cd19cc) | SVG 光线追踪位移图，Snell/玻璃厚度、边缘反射及色散；输入是网页 backdrop | LICENSE 为 MIT。其全局亮度补偿和可读性遮罩与本轮要求不符，不采用 |
| [ybouane/liquidglass](https://github.com/ybouane/liquidglass/tree/59af227103795f06421a96e2c7d3dceb081decd2) | html-to-image 栅格化应用 DOM，WebGL 采样纹理并进行 SDF/折射/色散；动态节点可能逐帧重采样 | README 声称 MIT，但固定版本树没有独立 LICENSE。仅研究算法，不复制源码，不采用捕获及 WebGL 运行时 |
| [JetComX/WindowsLiquidGlass](https://github.com/JetComX/WindowsLiquidGlass/tree/e6d9885d4ff4e7b9fdf5814c6f9762efacf090a7) | D3D11 应用自绘背景/背景图 → 双向高斯模糊 → SDF 法线与 RGB 采样；不是桌面捕获或系统桌面折射接口 | LICENSE 为 Apache-2.0。参考 GPU 管线与按需缓存；不移入其逐帧循环和每实例设备 |

## Windows 能力边界

- [系统 Composition effect 支持列表](https://learn.microsoft.com/en-us/windows/apps/develop/composition/composition-effects)允许仿射变换等固定效果，不提供任意 HLSL 位移节点。
- [HostBackdropBrush](https://learn.microsoft.com/en-us/uwp/api/windows.ui.composition.compositor.createhostbackdropbrush)由系统提供窗口背后的采样源；它不允许应用读回原始桌面像素，因此不能直接拿给独立 D3D/Win2D 任意像素着色器。
- [Win2D PixelShaderEffect](https://microsoft.github.io/Win2D/WinUI3/html/T_Microsoft_Graphics_Canvas_Effects_PixelShaderEffect.htm)允许自定义 HLSL，但标注不受 Composition effect graph 支持。可以先对应用自有纹理在 GPU 渲染，再交给 CompositionDrawingSurface 显示。
- [Microsoft.Graphics.Win2D 1.2.0](https://www.nuget.org/packages/Microsoft.Graphics.Win2D/1.2.0)依赖 WindowsAppSDK >=1.5，与本项目 1.6 兼容；不提升现有平台最低版本。

因此区分两条路径：半调使用应用拥有的程序化场景，能做真实纹理采样、边缘折射及色散；Aero 保留原生透明桌面，在未开放桌面非线性折射的系统上明确使用轻量边缘近似。近似不宣称真实桌面折射。不得通过 WGC/Desktop Duplication、桌面图片、私有 ABI 或 WebView 偷换实现。

## 当前实现与验收重点

- HLSL 在构建时由 Windows SDK fxc 编译，保留源码与可复现编译脚本。
- 黑白和彩色共用生成器、光学着色器、设备和生命周期；按窗口缓存场景，圆点网格固定在窗口坐标。
- 场景变更/尺寸/可见卡片位置改变才提交绘制，空闲不循环；隐藏和最小化不提交绘制。
- GPU 采样输入只含应用程序化几何，不含文字、桌面或其他窗口。窗口边缘近似和应用内部真实光学采样分别记录。
- 未通过实际截图、滚动、DPI、资源释放和性能 A/B 前，不视为完成。
