# OmniDownloader 三端统一核心底层服务与插件架构说明

## 1. 架构总览

为在不破坏现有解析能力与各端系统原生优势的前提下，统一 Windows、Android、iOS 三端底层核心服务并大幅提升扩展性与可编辑性，本项目收敛出单一真源目录 `shared/omni_core/`：

```text
shared/omni_core/
├── specs/                        # 三端 100% 共享、可在线编辑/覆写/热重载的 JSON 核心规范
│   ├── core_manifest.json        # 核心协议版本 (Spec v1) 与三端运行时能力矩阵
│   ├── platforms.json            # 22 平台单一真源（顺序、域名/短链、Cookie 标识、图文/主页模式）
│   ├── error_catalog.json        # 统一字符串错误码、四位数字码 (1xxx-5xxx) 与不可回退错误边界
│   ├── policies.json             # 熔断窗口/阈值、缓存时长、图集/批量上限、插件超时与安全策略
│   └── plugin_schema.json        # OmniPlugin v1 (omni-plugin/v1) 清单校验规范
├── scripts/
│   └── omni_bridge_bootstrap.js  # 三端跨平台 JS 插件统一桥接引导层 (JSC / QuickJS / Node / Deno)
├── builtin_plugins/              # 内置跨端可编辑示例插件（默认关闭，保留 100% 原有解析行为）
│   ├── omni-direct-media/        # declarative 声明式直链解析示例
│   └── omni-og-media-sample/     # js 跨端 OpenGraph 媒体探测脚本示例
└── python/omni_shared_core/      # Windows 与 Android 共享 Python 核心包（零平台强耦合，避免与 windows/omni_core.py 重名冲突）
    ├── host_bridge.py            # SecretBox (DPAPI/跨平台)、BinaryResolver、PlatformHost 宿主抽象
    ├── specs.py                  # 核心规范加载、强校验、原子覆写与热重载
    ├── registry.py               # PlatformRegistry 单一平台注册表
    ├── errors.py                 # 脱敏 sanitize()、错误归类 code() 与数字码 numeric_code()
    ├── plugin_models.py          # OmniPlugin v1 强校验与可移植序列化
    ├── plugin_store.py           # 内置/用户插件与内置解析器开关/优先级管理
    ├── declarative_runner.py     # 声明式 JSON/HTML/直链提取器（含 SSRF 防护）
    ├── js_runtime.py             # 跨端 JS 沙盒运行时（兼容 QuickJS / Node / Deno，stdio JSON-RPC）
    ├── ytdlp_plugin_bridge.py    # yt-dlp 插件目录热同步与 Python 插件执行桥接
    ├── router.py                 # 统一熔断器与错误边界路由
    ├── service.py                # OmniCoreService 统一服务门面
    └── media_resolver.py         # 合并 Windows 与 Android 的 14 平台图文/直链/主页共享解析核心
```

## 2. 三层插件兼容矩阵

三端均采用同一套可移植 `.omniplugin.json` (`schema: "omni-plugin/v1"`) 导出/导入格式，按宿主平台能力优雅分级：

| 插件类型 (`kind`) | Windows | Android | iOS | 说明 |
| :--- | :---: | :---: | :---: | :--- |
| `declarative`（JSON 声明式） | ✅ | ✅ | ✅ | 零代码配置 `direct_url` / `http_json` / `http_html`，内置 SSRF 拦截与正则/路径校验 |
| `js`（跨端脚本插件） | ✅ (Node/Deno/QuickJS) | ✅ (QuickJS `libqjs.so`) | ✅ (系统内置 `JavaScriptCore`) | 统一 `omni.http` / `omni.html` / `omni.url` / `omni.crypto` / `omni.log` 宿主桥接 |
| `webview_capture`（网页抓包） | ✅ | ✅ | ✅ | 与三端内置 WebView 抓包脚本兼容 |
| `ytdlp`（官方 yt-dlp 插件） | ✅ | ✅ | 跳过提示 | 自动热同步到 `yt_dlp_plugins/extractor/`，启停即生效，兼容社区 extractor/PO Token 插件 |
| `python`（Python 钩子插件） | ✅ | ✅ | 跳过提示 | 动态加载 `extract_video` / `extract_images` / `before_analyze` 等钩子函数 |

## 3. 安全与隔离原则

- **零回归默认行为**：内置示例插件默认 `enabled: false`，现有全平台视频/图文/主页/规则/Cookie 解析链路保持 100% 完整。
- **故障熔断隔离**：插件连续 3 次失败自动短时熔断，绝不中断内置原生提取器或 `yt-dlp`。
- **SSRF 与凭据边界**：声明式与 JS 插件默认阻断私网/回环地址请求；仅在对应平台 Cookie 开关启用时按域名作用域注入会话，所有异常与日志均经过脱敏处理。

## 4. 三端同步与管理入口

- **资产同步脚本**：修改 `shared/omni_core/` 后执行 `python tools/package_python_extras.py`（或 `python tools/sync_shared_core.py`）即可一键同步至 Android `assets/omni_core`、`python-extras.zip` 与 iOS `Resources/OmniCore`。
- **Windows**：REST/SSE 接口 `/api/core/*`、`/api/plugins/*`；WinUI 3 设置 → **组件与更新 → 统一核心服务与插件**。
- **Android**：设置 → **核心服务与插件**（支持新建/粘贴/文件导入、在线编辑 JSON/脚本、沙盒测试与核心规范覆写）。
- **iOS**：设置 → **核心服务与插件**（基于系统 `JavaScriptCore` 执行跨端 JS 与声明式插件，支持编辑、测试、导出互通 JSON 与核心规范热覆写）。
