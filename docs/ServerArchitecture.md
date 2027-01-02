# 前台 UI + 后台 Server 架构（分层与职责收敛）

> 状态：✅ 已实施。本文件是当前实现的契约，改协议或装配前先改这里。
> 相关：[Framework.md](Framework.md)、[Flow.md](Flow.md)。

## 1. 目标与边界

**目标**

- `ezcon serve` 启动一个无头后台 server，独占 **MCU 连接、采集连接、脚本引擎会话、运行控制、告警分发、运行状态与运行日志**。
- 前台 UI（Avalonia）不再是组合根：只负责编辑器、终端显示、连接面板、本地输入捕获与本地配置维护；运行/停止、设备连接、采集、识别、告警配置与分发全部经协议与 server 通信。
- 运行脚本时，UI 传 **脚本项目路径**（保存的脚本文件）或 **未保存脚本文本**，server 负责编译、标签资源转换、能力装配、HostRunCoordinator 执行。
- 前台 UI 优先复用健康 server，按租约申请和释放运行实例；由 server 在最后一个实例离开后自行退出。
- MCP 端点由 server 同端口提供（`/mcp`，端口 19391），不再由 GUI 另开 19390。
- 同一套协议可服务 CLI、其他客户端与未来 Flow；脚本运行不依赖 UI 进程存活。
- **依赖方向单向**：`Schema → Protocol → Client`，UI 只依赖契约/客户端/纯计算库，不依赖 Core/Capture/Device/Server，也不传递依赖 Maa / FlashCap / Tesseract / OpenCV / 串口 / Serilog 等宿主能力。

**非目标（v1）**

- 不做多用户、远程部署、TLS/公网访问。
- 不重写脚本引擎、设备层、HostRunCoordinator（复用现有 Core 实现，但分层边界重新划分）。
- Flow 画布/执行仍暂停，统一 server 的 Flow 路由留阶段 3。
- 不把编辑器编译/格式化/ECX/SCS 导出拆到 server：它们是纯计算，由 UI 引用的纯脚本库执行；server 运行时的编译才是权威。
- UI 不再保留本地识别/OCR、本地运行栈或本地告警分发回退。

**三条原则**

1. **单所有者**：一台机器只有一个进程拥有 `MaaHostSession`/硬件/告警分发；其他客户端只能发命令、收状态。
2. **UI 不因关闭而杀死后台运行**：运行生命周期属于 server；UI 关闭只释放自己的输入会话。
3. **协议有版本**：`/api/v1`，状态用快照 + 事件，命令有明确错误码；画面帧流与识别结果走明确的 wire 契约，不向 UI 泄露 OpenCV/Maa 类型。

## 2. 目标架构

```text
┌──────────── EasyCon2.Avalonia（前台 UI）────────────┐
│ Editor / Terminal / Connection VMs / 本地配置界面    │
│ ConnectedServer：快照缓存 + 连接状态机 + 命令 API     │
│ EasyCon.Client：HTTP 命令 / SSE / WS 输入 / 帧租约    │
│ 仅引用 Schema / Protocol / Client / Script / Lsp /   │
│ SDLInput / Audio / Ai / Configuration                │
└───────────────┬────────────────────────────────────┘
                │ REST /api/v1 + SSE /api/v1/events + WS + /capture/stream + /mcp
┌───────────────┴────────────────────────────────────┐
│ ezcon serve → EasyCon.Server（后台，无头）          │
│ ApiHost + EventBus + LogHub + PadSessions + Alerts  │
│ ServerRuntime：                                     │
│   McuSession / CaptureSession / RecognitionService  │
│   ScriptRunService / ServerOptions / run-reports    │
│ 底层：EasyCon.Core（组合根）：MaaHostSession、        │
│       HostRunCoordinator、ScriptHostAssembler、     │
│       EasyScriptEngine、AlertDispatcher             │
└───────────────┬────────────────────────────────────┘
                │
        MCU 串口 / TCP 桥、采集卡、QQ/Webhook
```

**工程与依赖（同步登记在 `src/Directory.Build.targets` 与 `RepoContractTests`）**

| 工程 | 依赖 | 内容 |
|---|---|---|
| `EasyCon.Schema` | 无 | 纯模型与端口：帧/尺寸/归一化、标签模型、手柄报告与 ECKey、配置 POCO、能力端口（`IPadInput`/`IOcrService`/`ICaptureSource`/`IAudioService` 等）、输入回调契约。零包、零项目引用 |
| `EasyCon.Protocol` | 无 | DTO、路由常量、错误码、`RawFrameCodec`（纯 wire 契约） |
| `EasyCon.Client` | Schema、Protocol | `IServerClient` 及子客户端接口、连接状态机、快照缓存、SSE、`PadConnection`/`PadSessionHandle`、`IFrameStreamClient`/`FrameLease`、自动拉起与关闭；不含 Avalonia |
| `EasyCon.Configuration` | Schema | 本地 JSON 配置存储（`ConfigManager`/`AppPaths`）：models/mcp/keymapping/UI 偏好；`Options`/`AlertConfig` 的序列化与读写原语供 server 复用，但所有权归 server |
| `EasyCon.Script` | Schema | 脚本解析/编译/格式化/ECX（VMN1）与 SCS（10B ECX）导出/需求分析（纳入原 `ScriptCompileProfiles`、`ScriptHardwareRequirements`） |
| `EasyCon.Lsp` | Script | 语言服务 |
| `EasyCon.SDLInput` | Schema | SDL3 键盘/手柄绑定，仅依赖 Schema 端口与模型 |
| `EasyCon.Device` | Schema | MCU 串口/TCP 实际设备协议与连接（`System.IO.Ports`） |
| `EasyCon.Audio` | Schema、NAudio | 音频采集、标签仓库、匹配模板（原 `EasyCon.Capture/Audio`） |
| `EasyCon.Ai` | Schema、MCP/AI 包 | LLM 消息/工具/Agent/MCP/MCP 配置 POCO 与客户端（原 `EasyCon.Core.LLM.*`） |
| `EasyCon.Capture` | Schema、Audio、EzTesseract、OpenCV/FlashCap | 实机采集、帧存储/归一化执行、识别/OCR 引擎 |
| `EasyCon.Core` | Schema、Configuration、Script、Device、Capture、Audio、Ai | **组合根**：能力装配、脚本执行、Maa 会话、告警分发、run coordinator |
| `EasyCon.Server` | Core、Protocol、Schema | 无头 server 运行时、HTTP/SSE/WS/MJPEG、同端口 MCP、告警配置 API 与分发、父子进程生命周期 |
| `EasyCon2.CLI` | Core、Lsp、Server、Protocol、Schema | 注册 `serve`；`ezcon run` 保持独立本地运行 |
| `EasyCon2.Avalonia` | Schema、Protocol、Client、Script、Lsp、SDLInput、Audio、Ai、Configuration | 本地编辑器编译/格式化/ECX、本地配置界面与 SDL 输入捕获；设备/采集/识别/脚本运行/告警改走 server |

约束：

- `EasyCon.Schema`、`EasyCon.Protocol`、`EzTesseract` 是零项目引用的叶工程（`EasyCon.Script` 与 `EasyCon.Device` 依赖 `EasyCon.Schema` 的纯模型/端口）。
- `EasyCon2.Avalonia` 不得直接依赖 `EasyCon.Core`、`EasyCon.Capture`、`EasyCon.Device`、`EasyCon.Server`、`EasyCon2.UI.Common`；发布产物的 `deps.json`/原生库不得出现 Maa / FlashCap / Tesseract / OpenCV / NAudio 之外的宿主原生依赖，不得出现串口包。
- `MaaHostSession`、`IControllerSession`、`FrameHub`、`MaaLabelConverter` 是 server/Core 内部类型，不出现在协议或 UI 中。

## 3. 脚本运行模型

**项目路径定义**：EasyCon 没有显式项目对象；项目 = 脚本所在目录（标签从父目录发现，`ScriptDirectory` 取脚本目录，缓存根 `MaaLabelConverter.CacheRoot(project)`）。协议中的 `projectPath` 就是这个目录。

`POST /api/v1/runs` 请求体（`sourceKind` 二选一）：

```json
{
  "sourceKind": "file",
  "projectPath": "/abs/path/to/project",
  "scriptPath": "main.ecs",
  "args": ["--foo", "bar"]
}
```

```json
{
  "sourceKind": "content",
  "projectPath": "/abs/path/to/project",
  "entryName": "main.ecs",
  "content": "……未保存文本……",
  "args": []
}
```

规则：

- `file`：`scriptPath` 为绝对路径，或相对 `projectPath` 解析；server 在**接收请求时**从磁盘读取，因此未保存的修改必须走 `content`。
- `content`：`entryName` 是诊断用的逻辑文件名（默认 `unsaved.ecs`），与 `projectPath` 拼成逻辑路径交给 `engine.FromSource(text, logicalPath, …)`；`ScriptDirectory = projectPath`，label 查找从 `projectPath` 起，缓存根为 `projectPath`；不带 `projectPath` 时退回原 GUI 行为（`ScriptDirectory=null`，缓存根 `AppPaths.DataDir`）。
- `args` 即 `#! args` 对话框得到的参数数组，由 UI 解析后传入。
- 兼容档默认 `LegacyGui`；`serve --compatibility` 可改。
- 请求体上限 4 MiB，UTF-8；`content` 与 `scriptPath` 互斥。
- **每租约单运行**：每个 GUI 的运行实例同时只跑一个脚本，同一实例重复提交返回 `409 run-busy`（`details.currentRunId`）。不同租约可并行运行，分别保留状态、日志与运行记录。
- 返回 `202 {runId, state:"running"}`；生命周期 `idle` → `running` → `idle`，带 `stopRequested` 与 `lastResult`（`HostRunCoordinator` 字段：BusinessStatus/ErrorCode/Elapsed/CleanupStatus/DiagnosticPath 等，报告仍落 `run-reports/run-*.json`，保留 128）。
- 停止：`POST /api/v1/runs/current/stop`（按 `X-EasyCon-Owner` 头推导当前运行）幂等；取消令牌传到 ECS 和 Python 的自动连接，包括候选协议握手、中性报告确认与端口间等待；UI 以 SSE `state` 变 `idle` 视为结束。
- 含按键动作的脚本：server 通过 `HostRunScope.RequireInput` 申请 MCU 租约，**脚本内按键由 server 的脚本引擎自己发出**（`scope.CreatePad`），不需要 UI 提供按键；UI 的键盘/手柄/VPad 是**手动输入**（pad 会话），只在没有脚本运行租约时生效（脚本运行中服务端以 `Busy` 拒绝手动输入，与旧 GUI 一致）。
- 标签转换、OCR profile、自动连接 MCU（`hasKeyAction && !McUConnected` 时）在 server 内执行，日志进 SSE；OCR profile 来自 server 选项（`serve --ocr-profile` 或 `PATCH /api/v1/options`）。
- server 重启会丢掉进行中的运行（进程内 CTS 不可恢复）；重启后状态空闲、设备断开，历史以 run-report 为准。
- **脚本归属启动它的 owner 租约**：owner 租约释放（显式 `DELETE /leases/current` 或 TTL 过期）会立即停止该租约名下运行中的脚本（结果 `cancelled`），脚本按键与取帧只使用该租约持有的 MCU 与采集会话；租约仍在线保活的一般连接抖动不停止脚本，需要主动停止时也可由客户端显式调用 stop。

## 4. 通信规范

**传输**：HTTP/1.1，默认 `http://127.0.0.1:19391`（端口由既有 CLI 参数 `serve --port` 决定，默认写死 19391，不读环境变量），前缀 `/api/v1`；MCP 同端口 `/mcp`。JSON camelCase、UTF-8；时间 ISO-8601 UTC；id 为不透明字符串（runId 用 GUID N 风格）。

**安全（v1）**：只绑定 loopback；拒绝非 loopback `Host` 头；`/api/v1` 全部接口（含 SSE 与 WebSocket 握手）统一要求请求头 `Authorization: Bearer <token>`，缺失或 token 不匹配返回 `401`（错误码 `unauthorized`），校验点在请求进入路由之前（`src/EasyCon.Server/ApiHost.cs`:128-136）。token 当前是固定值 `easycon-token-test`（`src/EasyCon.Protocol/ApiAuth.cs`:19，写死在代码里、不读环境变量），属临时方案，鉴权模型后续再研究；`/mcp` 与 API 同端口，本轮不校验。

**错误信封**：

```json
{ "error": { "code": "run-busy", "message": "脚本已在运行中", "details": { "currentRunId": "…" } } }
```

状态码：401 未鉴权（`unauthorized`）；400 校验失败（`invalid-request`、`invalid-source`、`source-both`）；403 跨 owner 越权（`owner-mismatch`）；404 资源不存在（`run-not-found`）；409 状态冲突（`run-busy`、`device-busy`、`not-connected`、`capability-missing`、`capture-busy`、`owner-missing`、`owner-expired`、`audio-busy`、`audio-not-found`）；500 内部错误（`internal`）；501 未实现（`unsupported`）。`message` 保留现有中文提示文案，`code` 稳定供程序判断。

owner 临时租约鉴权（`POST/GET /api/v1/leases`、`DELETE /api/v1/leases/current`、`X-EasyCon-Owner` 头、`owner-missing`/`owner-expired` 白名单、owner 分片设备会话与 `owner-mismatch`）的完整契约见 [OwnerLeaseArchitecture.md](OwnerLeaseArchitecture.md)。owner 为 GUI 每次启动在内存中申请的临时租约（不落盘）。

### 4.1 端点（v1）

| 方法/路径 | 用途 | 说明 |
|---|---|---|
| `GET /api/v1/health` | 存活与版本 | `{ok, service:"easycon", serviceVersion, apiVersion:1, serverId, startedAt, supportsOwner:true}`；不支持租约的旧 server 会被新版客户端拒绝（`Incompatible`） |
| `POST /api/v1/leases` | 申请/续签租约 | `{reuse?}` → `LeaseDto`；不带 `reuse` 发新 token，带有效 `reuse` 续签，过期 `reuse` 返回 `409 owner-expired`；**不需要 owner 头** |
| `GET /api/v1/leases` | 租约审计列表 | `{active:[…]}` |
| `DELETE /api/v1/leases/current` | 释放租约 | 按 `X-EasyCon-Owner` 头推导目标租约（无路径 owner；无头 `409 owner-missing`）；**先终止该 owner 名下运行中的脚本**，再释放该 owner 的 MCU（属主持有者）/采集/pad 会话与 alerts WS（音频为全局共享资源不受影响） |
| `GET /api/v1/snapshot` | 全量状态 | 重连/首次连接获取 |
| `GET /api/v1/events` | SSE 事件流（需 owner） | 首次连接先发 `state` 快照；`state`/`log`/`run`/`alert` 按 `ownerId` 过滤，`Last-Event-ID` 回放同样过滤 |
| `GET /api/v1/devices/mcu/ports` | 枚举串口（需 owner） | `{ports:[…]}` |
| `POST /api/v1/devices/mcu/connect` | 连接 MCU（需 owner） | `{endpoint:"COM22"|"mock"|"auto"}`；按 owner 分片；跨 owner 占用返回 `409 device-busy` + `details.heldBy`；失败 `422` + `not-connected`（state.lastError） |
| `POST /api/v1/devices/mcu/disconnect` | 断开 MCU（需 owner） | 释放本 owner 的 MCU 会话 → 快照 |
| `POST /api/v1/devices/mcu/command` | 有限配置类命令（需 owner） | 仅允许 `get-version`、`unpair`、`change-amiibo-index`、`change-controller-mode`、`change-controller-color`、`save-amiibo`、`record`；烧录/远程启停/输入会话全部走 pad WS cmd 帧（§4.5），经 HTTP 提交一律 400 `invalid-request` |
| `GET /api/v1/capture/sources?backend=` | 枚举视频源（需 owner） | `{sources:[{sourceId,name,backend}]}` |
| `POST /api/v1/capture/connect` | 连接采集（需 owner） | `{sourceId, backend, normalization?}` → 快照；按 owner 分片，跨 owner 冲突 `409 device-busy` + `details.heldBy` |
| `POST /api/v1/capture/disconnect` | 断开采集（需 owner） | 释放本 owner 的采集会话 → 快照 |
| `GET /api/v1/capture/stream` | 采集帧流（需 owner） | 仅原始帧 WebSocket 升级（服务端统一归一化 BGR3，~30fps）；**取消 MJPEG 回退**；owner 未连接采集时升级前返回 `409 not-connected` |
| `GET /api/v1/audio/devices` | 音频设备枚举（空 owner 全局态） | `{devices:[{deviceId,name}]}` |
| `POST /api/v1/audio/connect` | 连接全局音频源（空 owner） | `{deviceId, sampleRate?}`；已连其他源 `409 audio-busy` |
| `POST /api/v1/audio/disconnect` | 断开全局音频源（空 owner） | 幂等 → `{connected, sourceId, level}` |
| `GET /api/v1/audio/stream` | 全局音频 PCM 流（空 owner） | WebSocket 升级推送带 64 字节头的 PCM16 帧；非 WS 请求返回 200 说明 |
| `POST /api/v1/audio/recognize` | server 端音频识别（空 owner） | `{mode:"live"\|"template", labelName?, sampleSeconds?}` → `{score, labelName, frameCount, sampleSeconds}`；无音频源 `409 audio-not-found` |
| `GET /api/v1/audio/labels` | 音频标签列表（空 owner） | 服务端 `audiolabel` 目录标签列表 |
| `POST /api/v1/alerts/stream` | 申请资金流 WS（需 owner） | 返回 `{wsUrl}`，指向 `/api/v1/alerts/stream/{streamId}/ws`（连接需 owner 头） |
| `POST /api/v1/recognize` | 识别（上移） | `{type:"template-match"\|"ocr"\|"crop", …}`；不传 `imageBase64` 时直接取服务端最新帧，返回 `{match, matchInteger, box, route, roiPng, text, confidence, backend, frameId, sourceEpoch}`；无帧 `409 capture-not-found`；客户端经 `ConnectedServer.RecognizeAsync` 调用 |
| `POST /api/v1/runs` | 启动脚本（需 owner） | 见 §3；`202` 或 `409 run-busy`（带 `details.currentRunId`/`details.heldBy`） |
| `POST /api/v1/runs/current/stop` | 停止当前运行 | 按 owner 头推导；仅当当前运行归属该 owner 才停止，他 owner 调用为幂等空操作（`200`）；无头 `409 owner-missing` |
| `GET /api/v1/runs/current` | 当前运行简要（需 owner） | 与本实例快照 `script` 相同 |
| `GET /api/v1/runs/{runId}` | 运行记录（需 owner） | `RunRecordDto`；未知或属于其他实例时 404 |
| `GET /api/v1/runs?limit=20` | 最近运行（需 owner） | `{runs:[…]}`（本实例最多保留 64 条内存记录） |
| `GET /api/v1/options` | 服务端运行选项 | `{ocrProfile}`（来自 server 持久化/Snapshot） |
| `PATCH /api/v1/options` | 修改服务端运行选项 | `{ocrProfile?}`；未知字段 400；服务端持久化 |
| `GET /api/v1/alerts/config` | 读取告警配置 | `AlertConfigDto`（`schema_version`/`timeout`/`alerts:[AlertChannelDto]`）；敏感字段不回传明文 |
| `PUT /api/v1/alerts/config` | 保存告警配置 | 整体替换并写入 server `alert.json`，重建 `AlertDispatcher`；校验失败 400 |
| `POST /api/v1/alerts/test` | 测试发送 | `AlertTestRequest` → `AlertTestResultDto`（逐通道结果摘要，不泄露密钥）；可带 `channelConfig` 草稿配置测试单通道而不落盘 |
| `POST /api/v1/alerts/qq/verify` | 验证 QQ 凭据 | `AlertQqVerifyRequest` → `AlertQqVerifyResult`；不持久化，失败信息隐藏密钥 |
| `POST /api/v1/alerts/qq/bind` | 启动 QQ 绑定 | `AlertQqBindRequest`（`targetKind: user\|group`）→ `AlertQqBindStatusDto`；后台等待绑定验证码 |
| `GET /api/v1/alerts/qq/bind/{operationId}` | 查询 QQ 绑定 | 返回绑定码、剩余秒数、状态与错误摘要 |
| `POST /api/v1/alerts/qq/bind/{operationId}/cancel` | 取消 QQ 绑定 | 幂等取消后台绑定操作 |
| `POST /api/v1/eval` | ECS 片段求值 | 供 `eval_ecs` 工具调用 server 执行栈；空 `code` 400，返回 `EvalResultDto`（`ok`/`text`；无 Pad 能力） |
| `POST /api/v1/pad/current` | 建立输入会话（需 owner） | 见 §4.5；每租约单例 get-or-create，绑定调用者 owner；`{sessionId, wsUrl}`，`wsUrl` 恒为 `/api/v1/pad/current/ws` |
| `DELETE /api/v1/pad/current` | 关闭输入会话（需 owner） | 按 owner 头推导；幂等；触发释放 |
| `GET /api/v1/pad/current/ws` | 输入/命令 WebSocket（需 owner） | 按 owner 头解析该 owner 的 pad 会话（无会话 `404 session-not-found`）；帧见 §4.5 |
| `POST /api/v1/shutdown` | 管理端关闭 server | 有实例时拒绝（`409 device-busy`）；UI 退出不调用 |
| `POST /mcp` | MCP Streamable HTTP | 与 `McpServerHost` 相同逻辑，默认 fail-closed 跳过需确认工具；`serve --mcp-allow-dangerous` 放开 |

### 4.2 快照（`ServerSnapshot`）

```json
{
  "server": { "id": "…", "version": "…", "apiVersion": 1, "startedAt": "2026-…" },
  "mcu": {
    "connected": false, "endpoint": null,
    "firmwareName": null, "firmwareVersion": null,
    "consoleConnected": null, "supportsLegacyCommands": true,
    "connectionEpoch": 0, "lastError": null
  },
  "capture": {
    "connected": false, "sourceId": null, "sourceName": null,
    "backend": "ANY", "width": 1920, "height": 1080,
    "sourceEpoch": 0, "lastError": null,
    "normalization": { "crop": {"x":0,"y":0,"width":1920,"height":1080}, "rotation": 0, "interpolation": "Linear" }
  },
  "pad": { "connected": false, "sourceId": null, "clients": 0 },
  "script": {
    "state": "idle", "runId": null, "name": null, "startedAt": null,
    "stopRequested": false,
    "lastResult": {
      "runId": "…", "outcome": "succeeded",
      "errorCode": null, "elapsedMs": 1234,
      "cleanup": "NotRequired", "diagnosticPath": null
    }
  },
  "options": { "ocrProfile": null }
}
```

状态每次变化全量推送 `state`（快照不大，避免 patch 逻辑）。`connectionEpoch`/`sourceEpoch` 供内部租约检测，UI 只读展示；`capture.normalization` 是服务端归一化结果，UI 只展示不再自行计算裁剪。

### 4.3 SSE 事件

```text
event: state
id: 42
data: { "kind": "state", "ownerId": "…", "snapshot": {……ServerSnapshot……} }

event: log
id: 43
data: { "kind": "log", "ownerId": "…", "runId": "…", "lines": [ { "level": "info", "text": "脚本运行完成", "color": null } ] }

event: alert
id: 44
data: { "kind": "alert", "ownerId": "…", "channel": "qq", "name": "qq bot", "provider": "qq", "message": "…", "ok": true, "detail": null, "occurredAt": "2026-…" }
```

- 所有事件共用一个单调 `seq`（SSE `id`）；server 保留最近 2000 条事件；重连带 `Last-Event-ID` 时在缓冲内补发；缺口超出缓冲则只发新 `snapshot`（客户端也会拉 `GET /snapshot` 校准）。
- 每个实例独立拼接半行、保留历史、按 50ms 合批下发日志。`run`、`log` 和异步 `alert` 回执只投递给所属实例；没有 owner 的系统输出不广播给 GUI。
- 心跳：每 15s 发 SSE 注释；客户端 45s 无数据判定断线，指数退避重连，重连后先拉快照。
- 运行/日志在内存环形缓冲（供快照/MCP），同时由 server 写入用户配置目录 `LocalApplicationData/easycon/logs/easycon-server-*.log`（不写 APP 安装目录）；UI 仅经 SSE 展示，不重复落盘；UI 自身诊断单独由 UI 处理，不接管 server 运行日志。

### 4.4 幂等、冲突与版本

- connect 同端点幂等；disconnect 幂等；stop 幂等；pad session 创建非幂等但客户端负责去重；`PUT /alerts/config` 幂等（同内容结果一致）。
- 客户端启动时比对 `health.apiVersion`，不等则展示「服务版本不兼容」，不发送命令。
- 响应只增字段，不做破坏性变更；需要破坏时升 `/api/v2`。
- `message` 为 UI 展示来源，程序逻辑只用 `code`。

**串口命令**：`McuSession` 持有服务端唯一的 FIFO 命令队列，最多 64 条（含执行中）。命令从入队到完成占用串口，其他命令按序等待。队列满、切换连接、自动连接、脚本占用输入时，冲突操作返回 `409 device-busy`。连接、断开和手动输入不排队；脚本在编译后按需申请输入，冲突时运行结果为 `Busy`。只读快照、枚举端口和调试日志开关不写串口。

- `flash` 的 `bytes` 是非空的 Base64 字节流；`clear-flash` 写空脚本标记 `FF FF`。服务端在同一条命令内查询版本并写入，版本低于 `0x45` 时返回 `{ok:false,value:实际版本}`，不会写入；高于 `0x45` 的固件按向后兼容处理。`remote-start` / `remote-stop` 控制离线脚本。
- 画板算法在 GUI 侧执行，服务端只执行它逐条发来的按键命令：`input-begin`（`sessionId` 为 32 位无连字符 GUID）占住一个队列位置并取得手柄运行租约，之后 `input-press` / `input-release` / `input-click` / `input-stick` / `input-set-stick` 在同一会话内串行执行（`key` 为 `GamePadKey` 名称，`input-click` 与 `input-stick` 的 `duration` 为 1～10000 ms，`x`/`y` 为 0～255，`input-stick`/`input-set-stick` 仅支持 `LS`/`RS`），`input-end` 立即取消当前按键、写出中性报告并等待清理完成；`input-keepalive` 只刷新失联计时，不写串口。会话期间其他命令排队、连接切换/脚本以 `409 device-busy` 拒绝、手动输入以 `Busy` 拒绝。连续 15 秒没有任何会话命令或保活自动取消，防止客户端异常退出后仍占用手柄。

### 4.5 输入会话（pad）

- UI 的本地输入（键盘/SDL 手柄/VPad）通过 `EasyCon.Client` 的 pad 会话接口（`PadSessionHandle` / `IPadInputSink`）经 `POST /api/v1/pad/current`（带 owner 头，可带 `{"sourceId":"keyboard"}`；每租约单例 get-or-create）获得 `{sessionId, wsUrl}`；会话与创建者 owner 绑定。WS 输入帧：

```json
{ "type": "key", "keyCode": 3, "down": true, "ownerId": "easycon-owner-…", "report": {"button": 4, "hat": 8, "lx": 128, "ly": 128, "rx": 128, "ry": 128} }
{ "type": "direction", "side": "left", "direction": "Up", "down": true, "ownerId": "easycon-owner-…" }
{ "type": "hat", "direction": "Up", "down": true, "ownerId": "easycon-owner-…" }
{ "type": "report", "report": {"button": 0, "hat": 8, "lx": 128, "ly": 128, "rx": 128, "ry": 128}, "ownerId": "easycon-owner-…" }
{ "type": "reset", "ownerId": "easycon-owner-…" }
{ "type": "keepalive", "ownerId": "easycon-owner-…" }
```

- 设备操作命令帧（取代旧 HTTP `/devices/mcu/command` 的高精度 op）使用 `type:"cmd"`，服务端以 `PadCommandResultDto`（`type`/`cmd`/`ok`/`message`/`sessionId`）回执，烧录失败另发 `type:"error"`、`cmd:"flash"`、`message` 并可继续重试：

```json
{ "type": "cmd", "cmd": "flash", "chunkSeq": 0, "totalChunks": 12, "bytes": "<base64 4096B 块>", "ownerId": "easycon-owner-…" }
{ "type": "cmd", "cmd": "remote-start", "ownerId": "easycon-owner-…" }
{ "type": "cmd", "cmd": "remote-stop", "ownerId": "easycon-owner-…" }
{ "type": "cmd", "cmd": "input-begin", "sessionId": "<32hex>", "ownerId": "easycon-owner-…" }
{ "type": "cmd", "cmd": "input-stick", "key": "LS", "x": 180, "y": 60, "duration": 500, "sessionId": "<32hex>", "ownerId": "easycon-owner-…" }
{ "type": "cmd", "cmd": "record", "duration": 10000, "ownerId": "easycon-owner-…" }
```

- 服务端按 `keyCode`（0..15 → `SwitchButton(1<<code)`，含 0x10 位 → `HAT`，32/33 → 左/右摇杆 `report.lx/ly/rx/ry`）还原 `ECKey`，转发给 Core 内部 `IControllerSession.Down/Up/LeftDirection/RightDirection/HatDirection/ApplyReport/Reset`。
- WS 握手按请求头 owner 解析该 owner 的 pad 会话（无会话升级前返回 `404 session-not-found`），会话天然归属握手 owner；帧内 `ownerId` 非空且与会话 owner 不符时丢弃并回 `device-busy` 错误信封。连续 15 秒无任何帧或 `keepalive` 自动取消会话并释放输入槽；`keepalive` 同时刷新 owner 租约 `LastSeenAt`。
- WS 断开、会话删除、owner 租约释放、MCU 断开、服务关闭时触发按键释放并真正移除会话（`Reset`；释放不确认沿用 `ControllerOperationException("ReleaseUnconfirmed")` 语义）。
- 串口命令、连接切换或脚本占用输入时，手动帧以 `Busy` 拒绝，WS 返回 `device-busy` 错误信封，不补发。UI 在首次手动输入时建立会话，关闭时删除会话。
- 延迟：WS 单帧直传，不做 HTTP 轮询；快照 `pad` 反映 `clients`。

### 4.6 识别 API（`/api/v1/recognize`）

识别统一在服务端执行，客户端只提交参数并取回结果，不再为模板匹配/OCR 上传全分辨率帧。请求 `type` 三选一：

| `type` | 请求字段 | 响应字段 |
|---|---|---|
| `template-match` | `labelJson`（`ImgLabel` JSON）、`labelName`、`includeRoiPng` | `match`、`matchInteger`、`box`、`route`、`roiPng`、`frameId`、`sourceEpoch` |
| `ocr` | `language`、`roi`、`imageBase64?` | `text`、`confidence`、`backend`、`frameId`、`sourceEpoch` |
| `crop` | `roi`、`imageBase64?` | `roiPng`、`box`、`frameId`、`sourceEpoch` |

`imageBase64` 省略时直接取服务端 `FrameHub` 最新帧（无帧返回 `409 capture-not-found`）；传 `imageBase64` 时按提交图像识别/裁剪，用于工具层传入指定图像。客户端封装：`ConnectedServer.RecognizeAsync(RecognizeRequestDto)`；GUI 侧 `RemoteRecognitionService` 纯远程实现 `IOcrService` 与 `TestLabelAsync`，供 AI 工具层与标签编辑器测试共用；**未连接 server 时不保留本地识别/OCR 回退**。

```json
// 请求（标签测试）
{"type":"template-match","labelJson":"{...}","labelName":"A","includeRoiPng":true}
// 响应
{"type":"template-match","match":100,"matchInteger":100,"box":[10,20,64,64],"route":"best-box-semantics","roiPng":"<base64 PNG>","frameId":123,"sourceEpoch":1,"backend":"maa"}
```

### 4.7 配置所有权

| 配置 | 所有者 | 位置/接口 |
|---|---|---|
| 服务端运行选项（`ocrProfile`） | server | `GET/PATCH /api/v1/options`；server 持久化并在启动时恢复 |
| 告警配置 `alert.json`（QQ/Webhook 通道） | server | `GET/PUT /api/v1/alerts/config`、`POST /api/v1/alerts/test`；server 保存并驱动 `AlertDispatcher` 分发，UI 只编辑/展示 |
| `models.json`、`mcp.json`、`keymapping.json`、UI 偏好（`config.json`） | UI（本地配置） | `EasyCon.Configuration` 读写用户配置目录；不随 server 迁移 |
| 运行报告 `run-reports/`、运行日志 | server | server 独占写入 |

## 5. 服务端内部设计

- `EasyCon.Server` 的 `ServerRuntime` 负责组合根装配，但不持有全局共享的 `MaaHostSession`/`McuSession`/`CaptureSession`：`McuSession` 与 `CaptureSession` 均按 owner 租约独立实例化（各自独立 `IControllerSession`/`McuCommandQueue` 与 `FrameHub`），`ScriptRunService`、`RecognitionService`、`PadSessionManager` 通过 owner 解析器取得该 owner 自己的控制器与帧源；退出或租约释放时各自独立回收。
- `ScriptRunService` 位于 `EasyCon.Core.Scripting`（run-control port，AGENTS backlog），server 与后续 CLI/MCP 共用：保留原 `ScriptService.ExecuteScript` 顺序与日志文案（编译 → 标签转换 → requirements → 自动连接 → 能力装配 → HostRunCoordinator → 结果分类），差异仅：输入按键由脚本自己发出；OCR profile 来自选项；`content+projectPath` 时 `ScriptDirectory` 取 `projectPath`；`runId` 由 API 提供。
- `McuSession`/`CaptureSession` 去掉 `Dispatcher.UIThread`，事件同步/线程池触发，UI 侧统一切回 UI 线程；`McuSession` 保留原失败/成功日志与固件信息。
- `ServerAlertService` 在 server 内持有 `AlertConfig` 与 `AlertDispatcher`：`GET/PUT /alerts/config` 校验并持久化 `alert.json`（QQ 密钥 DPAPI 保护沿用现有逻辑）；`POST /alerts/test` 用当前配置做测试发送；每次分发/失败生成 SSE `alert` 事件与日志；不依赖 UI 存活。
- `ServerOptions` 读写 `GET/PATCH /api/v1/options` 并持久化（用户在 UI 切换高分辨率/OCR profile 后重启 server 仍生效）。
- `CaptureSession` 把归一化结果写入快照 `capture.normalization`；`/capture/stream` 输出的 `RawCaptureFrame` 已按服务端归一化 BGR8 排列。
- `ezcon run` 保持独立本地运行（不要求 server）；`ezcon --mcp` stdio 不受影响。
- `McpServerHost` 新增同端口 HTTP 处理入口（stateless `StreamableHttpServerTransport`），由 `ApiHost` 在 `/mcp` 调用；server 侧 MCP 工具：`run_script`、`stop_script`、`get_device_status`、`get_logs`、`get_frame`、`atomicruntime` 等（通过 server 端口实现）。GUI 不再监听 19390。
- 自动拉起：先探测健康服务；若不可用，UI 查找同级 `ezcon`（或 PATH），以 `serve --port N --exit-when-idle` 启动。此参数让服务在 30 秒内未取得首份租约时退出，不再监视某个 GUI 的 PID。无论谁启动，GUI 都通过 `POST /leases` 申请自己的实例。

## 6. 前台 UI 改造

- `ConnectedServer`（`EasyCon.Client`）按 `Schema → Protocol → Client` 分层：`IServerClient` 暴露子客户端接口（snapshot/device/capture/recognition/scripts/alerts/options/pad/frame-stream）；连接状态机 `Disconnected → Connecting → Connected → Reconnecting`（外加 `Incompatible`）；进入 Connected 拉快照并订阅 SSE；断线保留最后状态但标记陈旧，重连以快照覆盖。`ServerSnapshotDto` 线程安全缓存。
- `RemoteDeviceService`、`RemoteCaptureService`、`RemoteScriptService` 等（Avalonia `Services/`）实现 UI 端口：读取来自快照缓存，写操作转 HTTP；事件随快照/SSE 通知线程触发，连接面板等消费方经 `IUiDispatcher` 切回 UI 线程。`RemoteScriptService` 的选项从快照或 `GET /options` 初始化，只有用户显式修改时才 `PATCH /options`；`MainWindowViewModel.ApplyUserSettings` 的 `IsLoading` 保护期不推送选项。
- **采集帧（无 OpenCV）**：`RemoteCaptureService` 消费 Client 的 `IFrameStreamClient` 帧流与 `FrameLease`（纯像素缓冲 + 元数据），本地仅保留“最新一帧”的紧凑像素存储（BGR8 字节），不出现 `Mat`/OpenCV；Monitor 直接把像素写入 `WriteableBitmap`（BGR→BGRA 转换在 UI 侧用托管代码完成）；TagEditor、AI 工具取帧、截图都走同一像素租约。按需拉流保持：Monitor 可见/脚本运行时保持帧需求，偶发取帧走一次性拉取。
- **识别**：`RemoteRecognitionService` 经 `ConnectedServer.RecognizeAsync` 调用 `/api/v1/recognize`，标签测试只回传匹配度与 ROI 小图，工具层 OCR 复用同一服务；GUI 不再为识别装配本地 Maa/OCR，**未连接服务端时不保留本地识别/OCR 回退**。`TagEditorCoordinator` 的预览/裁剪/测试全部经 server 完成（不再使用 `MaaLabelConverter`/`MaaVisionService`/`Mat`）。
- **输入与设备命令**：手动输入经 pad WS。画板逻辑（扫描、估算、绘制循环与计时）仍在 GUI 侧执行，`RemoteDrawingRunner` 把 `IPadInput` 的按键/摇杆动作经 pad WS `cmd` 帧（`input-begin` / `input-press` / `input-stick` / `input-end` 等）发给服务端独占执行，不再逐条发 HTTP。烧录（`flash` 流）、复位（`reset`）、远程启停（`remote-start`/`remote-stop`）、`clear-flash` 与输入会话均走 pad WS `cmd` 帧；HTTP `/devices/mcu/command` 仅保留有限白名单 op（`get-version`、`unpair`、`change-amiibo-index`、`change-controller-mode`、`change-controller-color`、`save-amiibo`、`record`）。
- **脚本**：`ScriptService` 仅保留本地编译/格式化/ECX/SCS 导出与运行需求分析（依赖 `EasyCon.Script`，不依赖 Core）；`RemoteScriptService` 负责 `Run/RunFromContent/Stop` 与 server 选项同步（`GET/PATCH /options`），不再在本地执行脚本。
- **告警**：`AlertConfigViewModel`/`QQNotificationViewModel` 经 `GET/PUT /api/v1/alerts/config`、`POST /api/v1/alerts/test`（含草稿 `ChannelConfig`）与 QQ verify/bind/cancel 端点操作 server 配置与绑定；UI 本地不再持有分发的 `AlertService`/`AlertDispatcher`，只展示 SSE `alert`。
- **配置**：`models.json`、`mcp.json`、UI 偏好与 `keymapping.json` 由 `EasyCon.Configuration` 本地管理；`AlertConfig` 由 server 管理；UI 仍保留本地 `ConfigState` 读写。UI 删除对 `EasyCon2.UI.Common` 的依赖（资源内联或删除）。
- **日志**：server 独占运行日志落盘；UI 仅消费 SSE `log` 并展示（保留本地终端滚动缓冲），移除 UI 直接 Serilog 落盘；UI 自身诊断单独处理。
- 编辑器仍本地使用 `EasyCon.Script` 编译/格式化/ECX/SCS 导出；「编辑器诊断 ≠ 运行授权」。
- 退出行为：`ConnectedServer.ShutdownAsync` 停止续签和事件流，只发送 `DELETE /leases/current`。服务端回收对应脚本和设备，失联实例由 TTL 兜底。最后一个实例清理完成后等待 500ms，复查无新租约且无系统脚本在运行，再停止签发并退出；仍有实例时继续服务。
- 状态栏显示 server 状态（已连接/连接中/重连中/不可用/版本不兼容/地址），由 `ServerStatusViewModel` 驱动；无法连接时提示运行 `ezcon serve`。

**功能迁移表**

| 功能 | 当前 | 后续 |
|---|---|---|
| 运行/停止、日志、运行状态 | ✅ server | — |
| MCU 连接/断开/自动连接/状态、采集连接/断开/状态 | ✅ server | — |
| 按键输入（键盘/手柄/VPad） | ✅ pad 会话 | — |
| 运行选项（OCR profile） | ✅ `GET/PATCH /options`（server 持久化） | — |
| 图像识别（标签模板匹配/OCR/区域裁剪） | ✅ `/api/v1/recognize`（纯远程，无本地回退） | — |
| 画板、远程运行/停止、烧录与清除、录制、输入会话 | ✅ 经 owner pad WS `cmd` 帧执行（画板算法在 GUI，帧由 server 独占执行） | — |
| 版本查询、UnPair、ESP 配置等有限配置 op | ✅ 经 `/devices/mcu/command` 串行执行（需 owner） | — |
| 音频采集、AudioLabels、音频识别 | ✅ server 全局音频单例 + `/audio/*`（PCM WS 流 + server 端 `/audio/recognize`）；GUI 远端只读，零本地采集/识别 | — |
| Flow 画布/执行 | ❌（暂停） | 阶段 3 接入统一 server |
| 告警通知 | ✅ server：`GET/PUT /alerts/config`、`POST /alerts/test`、`AlertDispatcher` 分发、SSE `alert` | — |
| MCP | ✅ 同端口 `/mcp`（默认 fail-closed） | 阶段 2 工具面扩展 |

## 7. 后续

- **阶段 2**：专用 MCU/音频端点、pad 安全细化、MCP 工具面扩展。
- **阶段 3**：Flow 统一接入 server、MCP 多运行/队列。
