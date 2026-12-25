# OmniCore V2 API 与兼容性规范

Windows 核心服务默认绑定本地回环地址（`127.0.0.1`），写操作受本地会话校验保护（`require_local_session_action`）。所有既有 V1 接口完整保留，V2 接口作为增量能力层提供。

---

## 1. 新旧接口映射表

| 业务领域 | V1 保留接口 | V2 新增接口 | 兼容说明 |
|---|---|---|---|
| 核心信息与能力发现 | `GET /api/core/info` | `GET /api/v2/capabilities` | 新版 WinUI 优先探测 `/api/v2/capabilities`，遇旧版核心（404）自动降级至 V1 |
| 扩展列表与治理 | `GET /api/plugins`、`POST /api/plugins`、`PATCH /api/plugins/{id}`、`DELETE /api/plugins/{id}` | `GET /api/v2/extensions`、`POST /api/v2/extensions/install`、`GET /api/v2/extensions/{id}/versions`、`POST /api/v2/extensions/{id}/rollback`、`POST /api/v2/extensions/{id}/trust` | V1 写操作继续可用；V2 额外提供事务安装、版本快照、原子回滚与封禁/撤销 |
| 官方组件仓库归一化 | WinUI 本地解析 V1 `registry.json` | `POST /api/v2/extensions/registry/normalize` | 将 `OmniDownloader-Components` V1 `registry.json` 无损映射为 V2 扩展清单 |
| 运行状态与按需诊断 | `GET /api/core/info` | `GET /api/v2/runtime/status`、`GET /api/v2/extensions/diagnostics` | 默认按需调用，不开启后台轮询 |
| 统一操作提交与取消 | `POST /api/analyze`、`POST /api/media/analyze`、`POST /api/download` | `POST /api/v2/operations`、`GET /api/v2/operations`、`GET /api/v2/operations/{id}`、`POST /api/v2/operations/{id}/cancel` | 支持幂等键（`idempotencyKey`）、同步/异步模式、期限预算（`deadlineMs`）与终态不可逆取消 |
| 实时事件流 | `GET /api/tasks/stream` | `GET /api/v2/events?since=<seq>` | 支持断线重连按序号回放；有界缓冲满载时优先淘汰旧进度，永久保留终态事件 |

---

## 2. V2 核心接口说明

### `GET /api/v2/capabilities`
返回协议版本、支持的 API 版本列表（`[1, 2]`）、插件 Schema 列表（`["omni-plugin/v1", "omni-plugin/v2"]`）、14 项标准能力元数据、当前 JS 引擎与 Worker 池状态。

### `POST /api/v2/operations`
请求体（`V2OperationCreateRequest`）：
```json
{
  "capability": "normalizeUrl | beforeAnalyze | detectPlatform | extractVideo | extractAudio | extractImages | extractProfile | transformFormats | planDownload | beforeDownload | postProcess | testPlugin | getCapabilities",
  "url": "https://example.com/video/1",
  "platform": "",
  "pluginId": "",
  "deadlineMs": 15000,
  "idempotencyKey": "optional-client-key",
  "asyncMode": false,
  "extra": {}
}
```
响应体返回标准 `OperationRecord`（含 `operationId`、`state`、`legacyTaskStatus`、`result`、`errorCode`、`numericCode`、`pluginVersionSnapshot`）。

### `POST /api/v2/extensions/install`
事务性安装或更新扩展：执行协议版本/目标平台/`minCoreVersion` 检查 → 依赖版本冲突检查 → SHA-256 与 HMAC 签名校验 → 暂存落盘与健康检查 → 保留用户 `config` 与不可变历史快照 → 原子目录切换 → 返回 `{ activeVersion, sha256, trustLevel, signatureVerified, plugin }`。
- 完整性/签名失败返回 HTTP `400`（`[INTEGRITY_FAILED]`），不破坏当前活动版本。
- 兼容性失败返回 HTTP `400`（`[INCOMPATIBLE_EXTENSION]`），依赖冲突返回 HTTP `400`（`[DEPENDENCY_CONFLICT]`）。

### `POST /api/v2/extensions/{plugin_id}/rollback`
请求体：`{ "targetVersion": "1.0.0" }`（留空则回滚至上一个有效快照）。
- 回滚前重新校验快照文件存在性（缺失返回 HTTP `400 [ROLLBACK_UNAVAILABLE]`，绝不 500）、入口路径防穿越及 SHA-256 完整性（篡改返回 HTTP `400 [INTEGRITY_FAILED]`），并保留既有 `blocked` 封禁状态。

### `POST /api/v2/extensions/{plugin_id}/trust`
请求体：`{ "trustLevel": "blocked | unverified_local", "revokeActive": true }`。
- 禁止通过普通治理接口手动提权为 `trusted_builtin` / `verified_official` / `verified_third_party`，违规请求返回 HTTP `403 [ACCESS_DENIED]`。
- 当 `trustLevel == "blocked"` 且 `revokeActive == true` 时，立即取消正在使用该插件的在途操作。

### `GET /api/v2/events`
SSE 流式事件接口，查询参数 `since`（默认 `0`）用于断线重连后从最后已接收序号无重复补发。单连接内部使用 `_V2EventStreamBuffer`（容量 256，满载淘汰非终态事件，保障终态事件可靠送达）。
