# 多前端 GUI · 租约身份 接口契约（v3.1 落地稿）

> 状态：**设计契约（未实施）**。本稿是跨会话/跨模型实施依据，代码改动前先对照本文件。
> 关联实现：`src/EasyCon.Protocol/ApiAuth.cs:19`、`src/EasyCon.Server/ApiAuthGate.cs`、`src/EasyCon.Server/ApiHost.cs:131`、`src/EasyCon.Server/PadSessionManager.cs:42-49`。

## 0. 总约束（来自用户确认，优先级最高）

1. `/api/v1` 路由与端点集合**保持不变**（路径名不变）；`apiVersion` 保持 1。owner 只在接口层表达，**任何 GUI 界面不显示 owner/租约信息**。
2. **零兼容**：无旧客户端升级路径、无"无 owner 模式"降级分支；未携带合法 owner 的 owner 端点直接 `409 owner-missing`。
3. 音频、图像识别是**全局共享单例**，不按 owner 分片（与 v2 稿不同，见 §3）；音频识别在 **server 端**执行，GUI 只读。
4. 音频、识别、`/runs` 读接口、`/alerts/*`、`/eval`、`/mcp` 使用**空 owner 表头**（即不传 `X-EasyCon-Owner`）= 系统态/全局态；不引入保留 owner 名（不用 `__server__` 之类）。
5. 视频帧流（capture/stream）按 owner 租约走：每个 GUI 持有自己的采集卡连接与自己的视频流通道；资金流（`/alerts/*`）走新增 stream 通道后旧接口即弃，不保留双份。

## 1. 身份模型

### 1.1 owner token 与租约

- 租约 = 一个 GUI 实例持有的 owner token，形态 `easycon-owner-<32hex>`（`Guid.NewGuid().ToString("N")`，客户端只透传不解析）。
- 端点：
  - `POST /api/v1/leases`：申请/续签。body `{ reuse?: "<ownerId>" }`。无 `reuse` = 新申请；带 `reuse` = 旧 owner 仍有效则续签，否则 409 `owner-expired`。响应 `LeaseDto { ownerId, createdAt, lastSeenAt, ttlMs }`。
  - `DELETE /api/v1/leases/{owner}`：GUI 关闭时显式释放；server 断开该 owner 持有的 MCU/采集/音频/pad 会话，**不杀运行中脚本**（与现状"UI 关闭不停脚本"一致，见 §6）。
  - `GET /api/v1/leases`：审计列表（owner 段端点，GUI 默认不调用）。
- 失联回收：server 30s 周期 sweep，`LastSeenAt` 超 `LeaseTtlMs`（默认 30min，`serve --owner-ttl` 可改）→ 租约 released + 该 owner 外设释放；运行中脚本不受影响。
- server 重启 = 全部 owner 失效（v1 不持久化），GUI 重新申请。

### 1.2 鉴权双因子

```
Authorization: Bearer <apiToken>          // 现有，验证"合法客户端"
X-EasyCon-Owner: <ownerId>               // 新增，验证"哪个 GUI"；缺省 = 空 owner（系统态）
```

- `ApiAuthGate` 新增 `RequiresOwner(path)` 白名单（与现有 `DefaultProtectedPathPrefixes` 同位置集中管理，`src/EasyCon.Server/ApiAuthGate.cs:17`）。
- 校验顺序：`RequiresAuth` → Bearer token → `RequiresOwner` 时检查 owner 是否在 `LeaseTable` 活跃表：缺失且端点要求 owner → `409 owner-missing`；owner 过期 → `409 owner-expired`。
- `HealthResponse` 增加 `supportsOwner: true` 字段；客户端启动比对，不等则"服务版本不兼容"（沿用现有 `Incompatible` 状态机，不做降级）。

## 2. 端点 owner 矩阵（路由与 v1 完全一致，仅标注 owner 要求）

| 端点 | owner 要求 | 说明 |
|---|---|---|
| `GET /health` | ❌ | 探测 |
| `POST/GET/DELETE /leases` | ❌ / owner 自身 | 租约生命周期 |
| `GET /snapshot` | ❌ | 快照含 `leases` 段与设备 `heldBy` 字段（§2.1） |
| `GET /events` (SSE) | ✅ | 事件按 owner 过滤：设备/运行事件推 owner 相关者，全局脚本状态/log 全推；事件 data 加可空 `ownerId` |
| `GET /devices/mcu/ports` | ✅ | 枚举 |
| `POST /devices/mcu/connect` | ✅ | 成功 → 该 owner 持有 `mcu`；另一 owner 已持有 → `409 device-busy` + `details.heldBy` |
| `POST /devices/mcu/disconnect` | ✅ | 仅持有者可断 |
| `POST /devices/mcu/command` | ✅ | 仅保留 op：`get-version`、`unpair`、`change-amiibo-index`、`change-controller-mode`、`change-controller-color`、`save-amiibo`、`record`（单次往返）；**高精度逐键/烧录/远程启停移入 pad WS 命令帧（§5.1），op 不再经此端点** |
| `GET /capture/sources` | ✅ | 枚举 |
| `POST /capture/connect` | ✅ | owner 独占该 owner 的采集卡；另一 owner 已持有其设备 → `409 device-busy` + `details.heldBy` |
| `POST /capture/disconnect` | ✅ | 持有者断开 |
| `GET /capture/stream` (WS) | ✅ | **owner 级帧流**：每个 owner 自己的 `CaptureSession`；未持有该 owner 的采集连接 → `409 not-connected`。旧全局 MJPEG/WS 单例形态取消（§0.5） |
| `POST /recognize` | ❌（空 owner = 系统态） | 全局共享：读 server 全局 `FrameHub` 最新帧或 `imageBase64` 提交；语义与现状一致（无帧 `409 capture-not-found`）。**不按 owner 分片** |
| `POST /eval` | ❌ | 同上，帧取自全局 FrameHub |
| `POST /runs` | ✅ | 脚本 owner 化，见 §6 |
| `POST /runs/{id}/stop` | ✅（发起 owner == 运行 owner；空 owner 系统态亦可停，MCP/CLI 走此路径） | |
| `GET /runs`、`GET /runs/current`、`GET /runs/{id}` | ❌ | 读 |
| `GET/PATCH /options` | ❌ | 全局 |
| `GET/PUT /alerts/config`、`POST /alerts/test`、`POST /alerts/qq/*` | ❌ | 全局（资金流，§5.3） |
| `POST /pad/sessions`、`DELETE /pad/sessions/{id}`、`GET /pad/sessions/{id}/ws` | ✅ | owner 级 pad 会话，见 §5 |
| `POST /shutdown` | ❌ | 系统态；GUI 关闭自启 server 时调用 |
| `/mcp` | ❌ | 现状不鉴权，保留；MCP 工具视角 = 空 owner 系统态 |

### 2.1 快照扩展

```json
{
  "server": { …, "supportsOwner": true },
  "leases": { "active": [ { "ownerId":"…", "createdAt":"…", "lastSeenAt":"…", "heldDevices":["mcu","capture"], "heldPadSessions":["p1"] , "ttlMs":1800000 } ] },
  "mcu":     { "connected": true, "endpoint": "COM22", "heldBy": "abc…", "perOwner": { "abc…": { "connected": true, "endpoint": "COM23" } }, … },
  "capture": { "connected": true, "sourceId": "…", "heldBy": "abc…", "perOwner": { "abc…": { "sourceId":"…", "sourceName":"…", "normalization":{…}, "sourceEpoch":1 } }, … },
  "audio":   { "connected": true, "sourceId": "…", "level": 0.42 },
  "pad":     { "connected": true, "clients": 2, "perOwner": { "abc…": { "sessions": ["p1"] } } },
  "script":  { "state": "running", "runId": "…", "ownerId": "abc…", … }
}
```

- 全局段保留现状字段（`FrameHub`/全局帧供 recognize/eval 用）；`perOwner` 是新增段。
- GUI **不展示** `heldBy`/`leases` 段（§0.1），仅用于冲突提示（409 详情）与内部逻辑。

## 3. 全局共享能力（音频 + 图像识别）

- **图像识别**：全局单例 `RecognitionService`（现状），读全局 `FrameHub` 最新帧；`/recognize` 不要求 owner。
- **音频**：server 端全局单例（现状 `ServerRuntime._audio`，`ServerRuntime.cs:62`，Windows `WasapiAudioCapture`）。新增 owner 无关端点：

| 端点 | 说明 |
|---|---|
| `GET /api/v1/audio/devices` | 枚举音频输入设备 `{devices:[{deviceId,name}]}` |
| `POST /api/v1/audio/connect` | `{deviceId, sampleRate?}`；全局连接；失败 `409 audio-busy`（另一设备已连）或 `422 not-connected` |
| `POST /api/v1/audio/disconnect` | 幂等 → 快照 |
| `GET /api/v1/audio/stream` | **WS 升级 = 原始 PCM16 LE 流**（每帧 64 字节头：时间戳 ns + 采样数 + payload；参考 `RawFrameCodec` 形态另加 `AudioFrameCodec`），否则回退 200 + 说明 |
| `POST /api/v1/audio/recognize` | **识别只在 server 端执行**：body `{ mode: "live" | "template", labelName?, sampleSeconds? }`；`live` = 对当前音频源持续匹配（复用 `AudioRecognition`/`AudioMatchMonitor`，`src/EasyCon.Audio/AudioRecognition.cs`），返回 `{ score, labelName, frameCount, sampleSeconds }`；`template` = 指定标签模板匹配。无音频源 → `409 audio-not-found` |
| `GET /api/v1/audio/labels` | 列出 `audiolabel` 目录标签（复用 `AudioLabelStore`） |

- 脚本中 `AUDIO_LOAD`/`AUDIO_SCORE`/`AUDIO_UNLOAD`：数据经通道送 **server 端**识别（§4 ECS 桥），GUI 侧 `App.axaml.cs:60` 的本地 `new WasapiAudioCapture()` 与 `AudioHistoryBuffer` 本地识别路径**删除**（GUI 只读 §3 端点）。
- 快照加 `audio: { connected, sourceId, level }`（level 由 `AudioLevelCalculator` 计算，经 SSE `state` 推送）。

## 4. 脚本运行 owner 化（路由不变）

- `POST /runs` 带合法 owner：`ScriptRunService.StartRun(request, owner)`；`runId` 与 owner 绑定，快照 `script.ownerId`。
- `run-busy` → `409` + `details: { currentRunId, heldBy }`。
- 运行 owner 关闭/失联：脚本继续跑（孤儿 owner，仅审计）；脚本自动连接 MCU 依赖被释放 → 运行结果 `Busy`（现状语义）。
- ECS 音频动作（`AUDIO_SCORE` 等）：在 server 进程内执行，读全局音频源 + 识别结果；**不跨进程发数据**（脚本识别数据流 = Core 内部端口调用，非 HTTP）。
- `POST /runs/{id}/stop`：仅运行 owner 自身或空 owner 系统态（MCP/CLI）可停；其他 owner → `403 owner-mismatch`。

## 5. 实时通道（三个 owner 级 WebSocket，统一通道设计）

### 5.1 输入 WS（owner 化 pad 会话）

- `POST /pad/sessions` body 可带 `{ sourceId? }`；创建即绑定调用者 owner；`PadSessionState` 加 `OwnerId`。
- `GET /pad/sessions/{id}/ws` 握手校验 `X-EasyCon-Owner` 与会话 owner 一致，否则 `403 owner-mismatch`。
- 帧 JSON 加可空 `ownerId`（与握手 owner 同值冗余校验，不匹配丢弃 + `device-busy` 信封，沿用 Busy 回压策略 `PadSessionManager.cs:115`）：

```json
{ "type":"key", "keyCode":3, "down":true, "ownerId":"abc…", "report":{…} }
```

- **新增命令帧**（原 HTTP `/devices/mcu/command` 的高精度 op 移入此处）：

```json
{ "type":"cmd", "ownerId":"abc…", "cmd":"flash", "chunkSeq":0, "bytes":"<base64, 4096B 块>" }
{ "type":"cmd", "cmd":"remote-start" } | { "cmd":"remote-stop" }
{ "type":"cmd", "cmd":"input-begin" , "sessionId":"<32hex>" }
{ "type":"cmd", "cmd":"input-press" , "key":"A", "sessionId":"…" }
{ "type":"cmd", "cmd":"input-end"   , "sessionId":"…" }
{ "type":"keepalive", "ownerId":"abc…" }
```

- 服务端：`flash` 按 `chunkSeq` 顺序校验 + 逐 4096B 写串口 FIFO（避免 256KB 一次性阻塞 64 条槽位）；进度经 SSE `state`（`mcu.flashProgress: { owner, percent, lastError }`）；失败推 `state` + 该 owner 的 pad WS 回 `{ "type":"error","cmd":"flash","message":"…" }` 帧，同 `sessionId` 可重试一次。
- 录制（`record`）同款命令帧 `cmd:"record" , duration`，长时操作无 HTTP body 上限问题。
- `input-keepalive`/`keepalive` 帧刷新该 owner `LastSeenAt`，owner 租约不因 pad 保活被误杀；15s 无帧/无保活 → pad 会话自动取消 + 释放该 owner 的输入槽位（现状语义保留）。
- 同 owner 脚本运行中：手动输入 `Busy`（现状）；不同 owner 的 `cmd`/`input-begin` → `409 device-busy` + `details.heldBy`。

### 5.2 帧流 WS（owner 级视频）

- `GET /capture/stream` owner 升级：该 owner 自己的 `CaptureSession` 分片（`ConcurrentDictionary<string, CaptureSession>`，`ServerRuntime` 改造）；线格式沿用 `RawFrameCodec`（BGR3，30fps 节流，按帧去重）。
- 未持有该 owner 采集连接 → 升级前 `409 not-connected`。
- **取消**全局单例 MJPEG 回退形态（§0.5）：`/capture/stream` 只服务 owner 连接。
- `POST /capture/connect` 的 `normalization` 归一化结果写进该 owner 快照段；`/recognize` 的全局 FrameHub 语义不变（全局帧供系统态识别用）。

### 5.3 资金流 WS（alerts 走新增 stream，旧接口弃用）

- `POST /api/v1/alerts/stream` → 响应 `{ wsUrl: "ws://127.0.0.1:19391/api/v1/alerts/stream/{streamId}/ws" }`（owner 级：GUI 以自己的 owner 申请；`PUT /alerts/config` 等管理端点保持空 owner 系统态不变）。
- `GET /api/v1/alerts/stream/{streamId}/ws` WS 升级：帧形态 = 现有 SSE `alert` 事件信封 `{ kind:"alert", channel, name, provider, message, ok, detail, occurredAt }`；server `ServerAlertService` 分发时同时写 SSE 缓冲（兼容 `GET /events`）与该 owner 的 alerts WS。
- 资金流（充值/扣款/结算事件）后续以同通道扩展 `kind:"funds"` 帧；**旧的逐事件 HTTP 端点（`/alerts/test` 保留为管理端点）不保留双份推送路径**。
- owner 释放时 server 关闭其 alerts WS（不中断分发本身）。

## 6. GUI 客户端改造（EasyCon.Client / EasyCon2.Avalonia）

- `ServerConnectionOptions` 加 `OwnerId`（`EasyCon.Configuration` 的 `config.json` 持久化）；`ConnectedServer` 启动时：`health.supportsOwner == true` → `POST /leases`（带 `reuse` 复用本地 owner）→ 拿到/续签 owner → 所有 owner 端点请求头加 `X-EasyCon-Owner`（含 SSE 与三个 WS 握手的 `SetRequestHeader`）。
- 新增 `IFundClient`（alerts stream）与三 WS 的客户端封装：`PadConnection`（已有，加 `ownerId` 帧字段 + cmd 帧）、`FrameStreamClient`（读 owner 帧流）、`FundClient`（读 alerts/funds 帧流）；三者并行长连。
- `RemoteDeviceService`/`RemoteCaptureService`/`RemoteScriptService`：
  - 冲突处理只读 409 `details.heldBy` 做内部决策（如自动 connect 重试），**界面不显示 owner 字样**（§0.1）；用户可见提示只说"设备被占用"。
  - 画板逐键/烧录/远程启停改走 §5.1 命令帧；`RemoteDrawingRunner` 不再逐条发 HTTP。
  - GUI 关闭：`DELETE /leases/{owner}`（释放外设，脚本不杀）→ 自启 server 走 `POST /shutdown`（现状不变）。
- `ServerLauncher` 自启 server 不带 owner（owner 由 GUI 申请）。

## 7. 实施阶段（每阶段独立可合并，规范先改）

| 阶段 | 内容 |
|---|---|
| **A** | `LeaseTable` + `POST/GET/DELETE /leases` + `ApiAuthGate` 双因子 + `HealthResponse.supportsOwner` + 快照 `leases`/`heldBy` 段。纯新增。 |
| **B** | MCU 命令通道 owner 化：`McuSession` 按 owner 分片（`ConcurrentDictionary<string, McuSession>`）；`/devices/mcu/command` 仅保留 §2 列出的 op；高精度 op 删除。 |
| **C** | pad WS owner 化 + 帧 `ownerId` + cmd 帧（flash chunk 流 / remote-start / remote-stop / record / input-*）+ SSE `mcu.flashProgress`；`PadSessionManager` 按 owner 索引。 |
| **D** | 采集按 owner 分片 + owner 帧流 WS；全局 MJPEG 单例取消；`/recognize`/`/eval` 保持空 owner 全局语义（FrameHub 全局帧保留）。 |
| **E** | 音频全局端点（§3，含 `audio/recognize` server 端识别 + GUI 本地音频路径删除）；资金流 WS（§5.3）；`/runs` owner 化（§4）；SSE owner 过滤。 |

`docs/ServerArchitecture.md` 在 A 阶段前完成对应章节改写（规范先行）。

## 8. 契约测试断言（RepoContractTests 增补）

- `LeaseTable`/`X-EasyCon-Owner` 头名/owner 白名单集中在 `EasyCon.Server`/`ApiAuthGate`，不出现在 Protocol 之外的 UI 工程。
- `McuSession`/`CaptureSession` 按 owner 分片；**无**全局 `__server__` 单例（空 owner = 系统态，仅用于 `/recognize`/`/eval`/`/mcp`/`/runs` 读与 stop）。
- GUI 工程（`EasyCon2.Avalonia`）不得引用 `LeaseTable`、不得在 ViewModel 中出现 owner 展示字段（界面零 owner 字样）。
- `src/EasyCon.Audio/AudioRecognition.cs` 的调用方仅存在于 `EasyCon.Server`（GUI 侧零引用）。

## 9. 开放项（实施时需定值）

- `LeaseTtlMs` 默认 30min，`serve --owner-ttl` 是否暴露（建议暴露）。
- flash chunk 4096B 是否按 `McuCommandQueue` FIFO 容量调（先 4096B，联调后定）。
- 资金流帧的完整 schema（`funds` kind 的字段）在阶段 E 细化；先落地 `alert` 形态。
