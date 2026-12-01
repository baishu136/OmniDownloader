# 无色玻璃边缘与亮度半调

基于 `7ff9042`，仅调整 Aero 边缘与半调 shader / 参数过渡，复用既有共享采集、GPU 比较、缓存、自适应背景频率及安全生命周期。其他材质参数、主 / 小窗交互、开屏与下载逻辑不变。正式客户端交付仍按 AGENTS.md 备份替换；不创建 Release 或标签。

## 实施

- [x] 检查蓝 / 暖色边缘与深色主题反向半径的来源。
- [x] Aero 使用 RGB 等值的无色高光与内反光，保留薄边层次；根与卡片维持零色罩。修正相同主题下 Aero / 半调互切未重新应用边缘模式的问题。
- [x] 重新评估弱模糊原生能力，保留明确的无采集纯透明回退。
- [x] 半径统一由实际输入的 Rec.709 感知明度决定，明亮处小、阴暗处大，不受应用深浅主题影响；白色完全退点、黑色覆盖网格角落。
- [x] 保留固定网点中心、实际颜色、全分辨率抗锯齿与变化检测；删除已无作用的主题半调参数动画，只保留黑白 / 彩色模式过渡。
- [x] 黑白 / 彩色渐变深浅色同位置实拍、处理后 GPU 画面量测、动态视频和真实桌面检查。
- [x] 普通构建资源对照、窗口交互 / 生命周期回归、备份替换和数据核对。

## 弱模糊重新评估

本机前轮独立原型已实拍 HostBackdrop + Gaussian 0 / 2 DIP 均有固定强模糊；普通 Backdrop 不能采到外部桌面。本轮复核公开 API：

- [CreateBackdropBrush](https://learn.microsoft.com/en-us/uwp/api/windows.ui.composition.compositor.createbackdropbrush) 用于合成树后方内容，不构成任意外部桌面纹理入口。
- [CreateHostBackdropBrush](https://learn.microsoft.com/en-us/uwp/api/windows.ui.composition.compositor.createhostbackdropbrush) 提供 host 背景，未提供去除内置模糊的半径参数。继续叠加 Gaussian 只能增加模糊，不能恢复细节。
- [DwmEnableBlurBehindWindow](https://learn.microsoft.com/en-us/windows/win32/api/dwmapi/nf-dwmapi-dwmenableblurbehindwindow) 从 Windows 8 起不再产生模糊，不能实现目标半径。
- [DirectComposition HWND surface](https://learn.microsoft.com/en-us/windows/win32/api/dcomp/nf-dcomp-idcompositiondesktopdevice-createsurfacefromhwnd) 包装特定 layered window 的栅格内容；这不是当前窗口后方桌面场景的无采集采样接口。
- [DesktopAcrylicController](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.composition.systembackdrops.desktopacryliccontroller?view=windows-app-sdk-1.6) 暴露 tint / luminosity，没有外部背景弱模糊半径。不用低着色 Acrylic 冒充弱模糊。

因此本机仍采用透明合成 + 无色静态边缘，不新增桌面采集、未公开 DWM 修改或强模糊。Windows 11 及实体多屏未实测，不作已验证承诺。

## 半调曲线

在现有 sRGB 采样空间使用 Rec.709 权重计算感知明度，避免新增逐像素颜色空间转换或额外纹理采样。暗度 d = 1 - 明度；半径主体使用 d 的 3/4 次方，两次平方根实现，使亮部退点、暗部衔接更明显。最大半径达到方形网格角落，并仅在接近黑色时增加一个抗锯齿宽度，避免黑色中的白色针孔。零半径额外连续衰减，防止纯白中心留下灰点。

黑白材质为白底黑点；彩色材质以同一半径、同一白底采真实背景颜色。两者均不随软件主题反相；主题只影响前景控件及既有表面 / 边缘。没有新增背景纹理读取次数、源实例或空闲渲染循环。
