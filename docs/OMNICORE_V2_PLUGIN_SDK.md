# OmniCore V2 跨端插件开发指南（Plugin SDK）

一份 `.omniplugin.json` 插件清单可在 Windows、Android、iOS 支持范围内直接导入、编辑、测试、导出与共享，四端模型（Python / Kotlin / Swift / C#）完整无损保留全部 V1 与 V2 字段。

---

## 1. 清单字段规范（`omni-plugin/v2`，完全兼容 `omni-plugin/v1`）

```json
{
  "schema": "omni-plugin/v2",
  "apiVersion": 2,
  "minCoreVersion": "2.0.0",
  "id": "com.example.demo-site",
  "name": "示例站点跨端扩展",
  "version": "1.0.0",
  "author": "OmniCommunity",
  "description": "支持 Windows / Android / iOS 的声明式媒体提取扩展",
  "kind": "declarative",
  "enabled": true,
  "priority": 220,
  "platforms": ["*"],
  "targets": ["windows", "android", "ios"],
  "architectures": ["any"],
  "capabilities": ["extractVideo"],
  "permissions": ["network.domain"],
  "allowedDomains": ["api.example.com"],
  "dependencies": [],
  "resourceProfile": "low",
  "config": {
    "defaultTitlePrefix": "示例"
  },
  "urlPatterns": ["^https://example\\.com/video/[0-9]+"],
  "declarative": {
    "mode": "http_json",
    "method": "GET",
    "requestUrl": "https://api.example.com/v1/item?url={encodedUrl}",
    "titlePath": "data.title",
    "authorPath": "data.author",
    "mediaUrlPath": "data.playUrl",
    "defaultExt": "mp4"
  }
}
```

### 支持的插件类型（`kind`）与平台兼容矩阵

| `kind` | Windows | Android | iOS | 说明 |
|---|---|---|---|---|
| `declarative` | 支持 | 支持 | 支持 | 纯 JSON 声明式（`direct_url` / `http_json` / `http_html`），最轻量、最安全、三端全互通 |
| `js` | 支持（Node/QuickJS） | 支持（内置 `libqjs.so`） | 仅受信任（内置/官方签名） | iOS 无法强制中断 JavaScriptCore 死循环，默认拒绝未验证本地 JS 脚本 |
| `webview_capture` | 支持 | 支持 | 支持 | 网页捕获类扩展 |
| `python` | 支持（Job Object 隔离 Worker） | 支持（受控桥接） | 不支持（安全跳过） | 标注高权限扩展，导入默认禁用 |
| `ytdlp` | 支持（自动同步 `yt_dlp_plugins`） | 支持（自动同步） | 不支持（安全跳过） | 标注高权限扩展，导入默认禁用 |

---

## 2. 标准能力钩子（14 项）

插件可在 `capabilities` 中声明以下标准能力（JS 使用驼峰函数名，Python 同时兼容蛇形与驼峰命名）：

| 能力名 | Python 蛇形入口 | 典型返回结构 | 安全与回退约束 |
|---|---|---|---|
| `normalizeUrl`（兼容 `beforeAnalyze`） | `normalize_url(ctx)` | `{"url": "https://..."}` | 改写后 URL 必须通过三端公网 SSRF 校验，否则拒绝改写并保留原链接 |
| `detectPlatform` | `detect_platform(ctx)` | `{"platform": "SiteName"}` | 仅当内置平台表未识别（`"网络视频"`/`"其他"`）时生效，绝不覆盖内置站点 |
| `extractVideo` | `extract_video(ctx)` | `{"title": "...", "formats": [{"formatId": "1080p", "url": "https://...", "ext": "mp4", "hasVideo": true, "hasAudio": true}]}` | 宿主托管直链至 `SourceRefStore`，`formatId` 禁止使用 URL |
| `extractAudio` | `extract_audio(ctx)` | 同上（`hasVideo: false, hasAudio: true`） | 声明式 `direct_url`/`http_json`/`http_html` 均已自动标记音频轨 |
| `extractImages` | `extract_images(ctx)` | `{"title": "...", "resources": [{"id": "p1", "url": "https://..."}]}` | 逐条校验公网 HTTP(S) URL，拦截内网/回环地址 |
| `extractProfile` | `extract_profile(ctx)` | `{"title": "...", "author": "...", "images": [...]}` | 图文/主页解析链路自动回退接入 |
| `transformFormats` | `transform_formats(ctx)` | `{"formats": [...]}`（接收 `ctx.formats`） | 禁止注入 URL 作为 `formatId`、自动去重、结果为空时回退原列表 |
| `planDownload`（兼容 `beforeDownload`） | `plan_download(ctx)` | `{"title": "...", "container": "mp4", "headers": {"Referer": "..."}}` | 仅合入白名单安全字段；剥离 `Cookie`/`Authorization`/`Proxy-Authorization`/`Host` 并拦截 CRLF 注入 |
| `postProcess` | `post_process(ctx)` | 只读元数据通知字典 | 严格异常/取消隔离，绝不影响已验证成品的 `COMPLETED` 状态 |

---

## 3. 跨端 JS 插件示例（使用统一 Host Bridge）

```json
{
  "schema": "omni-plugin/v2",
  "id": "demo-js-bridge",
  "name": "跨端 JS 示例插件",
  "version": "1.0.0",
  "kind": "js",
  "enabled": false,
  "priority": 200,
  "targets": ["windows", "android"],
  "capabilities": ["extractVideo"],
  "permissions": ["network.domain"],
  "allowedDomains": ["cdn.example.com"],
  "urlPatterns": ["^https://cdn\\.example\\.com/watch/"],
  "script": "globalThis.OmniPlugin = { extractVideo: function(ctx) { var resp = Omni.http.get('https://cdn.example.com/api?url=' + encodeURIComponent(ctx.url)); if (resp.status !== 200) return null; var data = JSON.parse(resp.body); return { title: data.title, formats: [{ formatId: 'hd-1080', qualityLabel: '1080P', ext: 'mp4', url: data.streamUrl, hasVideo: true, hasAudio: true }] }; } };"
}
```

---

## 4. 安全约束与签名要求

- **最小权限**：未声明 `network` 或 `network.domain` 时，Host HTTP Broker 拒绝一切外网请求；未声明 `session.request` 时绝不注入任何 Cookie。
- **防 ReDoS**：所有正则表达式（`urlPatterns`、声明式正则）限制最大长度 256 字符、禁止嵌套量词与量词内反向引用，扫描窗口限制 512 KB。
- **信任等级与签名**：未验证本地代码插件导入后默认禁用（`enabled: false, authorized: false`）；官方/三方已验证等级仅能由合法签名校验授予（HMAC-SHA256 验证通过且持久化绑定载荷 SHA-256），磁盘篡改后自动降级为 `unverified_local`。
