# 多前端 GUI · 租约身份 接口契约（v3.1 落地稿）

> 状态：**实施契约（已随代码落地，与测试同步维护）**。跨会话/跨模型改动前先对照本文件。
> 关联实现：`src/EasyCon.Protocol/ApiAuth.cs`、`src/EasyCon.Server/ApiAuthGate.cs`、`src/EasyCon.Server/ApiHost.cs`、`src/EasyCon.Server/PadSessionManager.cs`。

## 0. 总约束（来自用户确认，优先级最高）

1. `/api/v1` **既有路径名全部保持不变**，`apiVersion` 保持 1；按本契约新增 `/leases*`、`/audio/*`、`/alerts/stream` 端点（既有 `/capture/stream` 升级为 owner WS 流，取消 MJPEG 回退）。owner 只在接口层表达，**任何 GUI 界面不显示 owner/租约信息**。
2. **零兼容**：无旧客户端升级路径、无"无 owner 模式"降级分支；未携带合法 owner 的 owner 端点直接 `409 owner-missing`。
3. 音频、图像识别是**全局共享单例**，不按 owner 分片（与 v2 稿不同，见 §3）；音频识别在 **server 端**执行，GUI 只读。
4. `/runs` 读写都要求 `X-EasyCon-Owner`。系统态（如 MCP）不借用 GUI 的运行槽与日志。**MCU 与连接状态（MCU/采集/pad 连接）完全没有全局态**：每个 owner 各自拥有自己的 `McuSession`（含独立 `IControllerSession` 与 `McuCommandQueue`）、`CaptureSession`（含独立 `FrameHub`）和 pad 连接状态；不带有效 owner 头的 `/snapshot` 中 `mcu`/`capture`/`pad` 均为未连接空态。
5. 视频帧流（capture/stream）按 owner 租约走：每个 GUI 持有自己的采集卡连接与自己的视频流通道；资金流（`/alerts/*`）走新增 stream 通道后旧接口即弃，不保留双份。

## 1. 身份模型

### 1.1 owner token 与租约

- 一份租约对应一个 GUI 运行实例，不另设实例 ID。即使没有运行脚本，已连接的 GUI 仍持有实例。owner token 形态 `easycon-owner-<32hex>`（`Guid.NewGuid().ToString("N")`，客户端只透传不解析）。
- 端点：
  - `POST /api/v1/leases`：申请/续签。body `{ reuse?: "<ownerId>" }`。无 `reuse` = 新申请；带 `reuse` = 旧 owner 仍有效则续签，否则 409 `owner-expired`。响应 `LeaseDto { ownerId, createdAt, lastSeenAt, ttlMs, heldDevices?, heldPadSessions? }`（`ttlMs` 为当前剩余 TTL）。
  - `DELETE /api/v1/leases/current`：GUI 关闭时显式释放，**按 `X-EasyCon-Owner` 头推导目标租约**（无路径 owner；无头 → `409 owner-missing`，不存在跨 owner 释放路径）。server **先终止该租约名下运行中的脚本**，再断开该 owner 持有的 MCU（若是属主持有者）、采集、pad 会话与 alerts WS；音频为全局共享资源，不随租约释放断开（见 §4）。
  - `GET /api/v1/leases`：审计列表 `{ active: LeaseDto[] }`（无需 owner 头，GUI 默认不调用）。
- 失联回收：server 30s 周期 sweep，`LastSeenAt` 超 `LeaseTtlMs`（默认 30min，`serve --owner-ttl` 可改）→ 租约 released + **该 owner 名下运行中脚本一并终止** + 该 owner 外设释放。客户端在线期间通过 `LeaseRenewalLoopAsync`（带 `reuse` 续签）及带 owner 头的 HTTP/WS 活动持续刷新 `LastSeenAt`。
- 最后一个实例释放或过期、清理完成后，server 等待 500ms 再检查。若此时已有新实例则继续服务；否则在租约表锁内停止签发并自行退出。系统脚本仍在运行时推迟退出。已进入退出阶段的新申请返回 `503 not-connected`，GUI 将重连。
- server 重启 = 全部 owner 失效（v1 不持久化），GUI 重新申请。

### 1.2 鉴权双因子

```
Authorization: Bearer <apiToken>          // 现有，验证"合法客户端"
X-EasyCon-Owner: <ownerId>               // 新增，验证"哪个 GUI"；缺省 = 空 owner（系统态）
```

- `ApiAuthGate` 新增 `RequiresOwner(path)` 白名单（与现有 `DefaultProtectedPathPrefixes` 同位置集中管理，位于 `src/EasyCon.Server/ApiAuthGate.cs`）。
- 校验顺序：`RequiresAuth` → Bearer token → `RequiresOwner` 时检查 owner 是否在 `LeaseTable` 活跃表：缺失且端点要求 owner → `409 owner-missing`；owner 过期 → `409 owner-expired`。
- `HealthResponse` 增加 `supportsOwner: true` 字段；客户端启动比对，不等则"服务版本不兼容"（沿用现有 `Incompatible` 状态机，不做降级）。

## 2. 端点 owner 矩阵（stop/lease/pad 改为 `current` 头推导路径，其余路由不变）

| 端点 | owner 要求 | 说明 |
|---|---|---|
| `GET /health` | ❌ | 探测 |
| `POST/GET /leases`、`DELETE /leases/current` | ❌ / owner 自身（DELETE 按头推导） | 租约生命周期 |
| `GET /snapshot` | ❌（携带有效 owner 头时按该 owner 返回） | 快照含 `leases` 段；`mcu`/`capture`/`pad` 仅反映该 owner 自己的连接状态（无 `heldBy`/`perOwner` 全局段） |
| `GET /events` (SSE) | ✅ | `state`、`log`、`run`、`alert` 仅向对应 owner 推送；实时与 `Last-Event-ID` 回放使用同一过滤规则；租约回收时关闭对应连接 |
| `GET /devices/mcu/ports` | ✅ | 枚举 |
| `POST /devices/mcu/connect` | ✅ | 成功 → 连接该 owner 自己的 `McuSession`（mock 各 owner 互不冲突）；物理串口已被另一 owner 占用 → `409 device-busy` + `details.heldBy` |
| `POST /devices/mcu/disconnect` | ✅ | 只断开该 owner 自己的 `McuSession`，绝不影响其他 owner |
| `POST /devices/mcu/command` | ✅ | 仅保留 op：`get-version`、`unpair`、`change-amiibo-index`、`change-controller-mode`、`change-controller-color`、`save-amiibo`、`record`（单次往返）；**高精度逐键/烧录/远程启停移入 pad WS 命令帧（§5.1），op 不再经此端点** |
| `GET /capture/sources` | ✅ | 枚举 |
| `POST /capture/connect` | ✅ | owner 独占该 owner 的采集卡；另一 owner 已持有其设备 → `409 device-busy` + `details.heldBy` |
| `POST /capture/disconnect` | ✅ | 持有者断开 |
| `GET /capture/stream` (WS) | ✅ | **owner 级帧流**：每个 owner 自己的 `CaptureSession`；未持有该 owner 的采集连接 → `409 not-connected`。旧全局 MJPEG/WS 单例形态取消（§0.5） |
| `POST /recognize` | ❌（携带 owner 头时读该 owner 采集帧） | 帧取自请求者自己 owner 的 `FrameHub`（或显式 `imageBase64`），不读全局共享帧；无帧 `409 capture-not-found` |
| `POST /eval` | ❌（携带 owner 头时读该 owner 采集帧） | 同上，帧源取自该 owner 自己的采集会话，无 owner 连接时为空 |
| `POST /runs` | ✅ | 每个实例同时运行一个脚本，见 §4 |
| `POST /runs/current/stop` | ✅（按 owner 头推导当前运行；仅停自己名下运行，他 owner 调用为幂等空操作；无头 `409`） | |
| `GET /runs`、`GET /runs/current`、`GET /runs/{id}` | ✅ | 只读本实例的运行记录和状态，其他实例的 ID 返回 `404 run-not-found` |
| `GET/PATCH /options` | ❌ | 全局 |
| `GET/PUT /alerts/config`、`POST /alerts/test`、`POST /alerts/qq/*` | 可选 | 配置共享；GUI 保存配置和测试发送携带 owner，日志和回执只发给发起方 |
| `POST/DELETE /pad/current`、`GET /pad/current/ws` | ✅ | 每租约单例 pad 会话（get-or-create），按 owner 头推导，见 §5 |
| `POST /shutdown` | ❌ | 仅用于管理；还有实例时返回 `409 device-busy`。GUI 不调用 |
| `/mcp` | ❌ | 现状不鉴权，保留；MCP 工具视角 = 空 owner 系统态 |

### 2.1 快照扩展

```json
{
  "server": { …, "supportsOwner": true },
  "leases": { "active": [ { "ownerId":"…", "createdAt":"…", "lastSeenAt":"…", "heldDevices":["mcu","capture"], "heldPadSessions":["p1"] , "ttlMs":1800000 } ] },
  "mcu":     { "connected": true, "endpoint": "COM22", … },
  "capture": { "connected": true, "sourceId": "…", "sourceName": "…", "normalization": {…}, "sourceEpoch": 1, … },
  "pad":     { "connected": true, "sourceId": "ui", "clients": 1 },
  "script":  { "state": "idle", … },
  "options": { "ocrProfile": null },
  "leases":  { "active": [ { "ownerId": "abc…", "heldDevices": ["mcu"], "heldPadSessions": ["p1"] } ] },
  "audio":   { … }
}
```

- `mcu`/`capture`/`pad` 只包含**请求者本人 owner** 的连接状态（每次请求现算 `Snapshot(ownerId)`，不缓存全局快照）；已删除 `heldBy`/`perOwner` 字段，其他 owner 的 MCU/采集连接信息不会出现在响应或 SSE 中。`leases` 段仅列出各租约的 `heldDevices` 标识，供租约管理与冲突诊断。
- GUI **不展示** `leases`/`heldBy`（§0.1），409 冲突响应中的 `details.heldBy` 仅供内部冲突提示使用。

## 3. 全局共享能力（音频 + 图像识别）

- **图像识别**：`RecognitionService` 为无状态识别入口，帧取自当前请求 owner 自己的 `FrameHub`（`GetOwnerCaptureHub(ownerId)`）；无有效 owner 帧连接时返回 `409 capture-not-found`，不保留全局共享 `FrameHub`。
- **音频**：server 端全局单例（`ServerRuntime` 持有的全局音频服务，Windows `WasapiAudioCapture`）。新增 owner 无关端点：

| 端点 | 说明 |
|---|---|
| `GET /api/v1/audio/devices` | 枚举音频输入设备 `{devices:[{deviceId,name}]}` |
| `POST /api/v1/audio/connect` | `{deviceId, sampleRate?}`；全局连接；失败 `409 audio-busy`（另一设备已连）或 `422 not-connected` |
| `POST /api/v1/audio/disconnect` | 幂等 → 快照 |
| `GET /api/v1/audio/stream` | **WS 升级 = 原始 PCM16 LE 流**（每帧 64 字节头：时间戳 ns + 采样数 + payload；参考 `RawFrameCodec` 形态另加 `AudioFrameCodec`），否则回退 200 + 说明 |
| `POST /api/v1/audio/recognize` | **识别只在 server 端执行**：body `{ mode: "live" | "template", labelName?, sampleSeconds? }`；`live` = 对当前音频源持续匹配（复用 `AudioRecognition`/`AudioMatchMonitor`，`src/EasyCon.Audio/AudioRecognition.cs`），返回 `{ score, labelName, frameCount, sampleSeconds }`；`template` = 指定标签模板匹配。无音频源 → `409 audio-not-found` |
| `GET /api/v1/audio/labels` | 列出 `audiolabel` 目录标签（复用 `AudioLabelStore`） |

- 脚本中 `AUDIO_LOAD`/`AUDIO_SCORE`/`AUDIO_UNLOAD`：在 **server 进程内**由脚本内部端口服务执行（§4），GUI 侧 `src/EasyCon2.Avalonia/App.axaml.cs` 的本地 `WasapiAudioCapture` 本地采集与本地 `AudioRecognition` 识别路径**删除**（GUI 只读 §3 端点）。
- 快照加 `audio: { connected, sourceId, level }`（level 由 `AudioLevelCalculator` 计算，经 SSE `state` 推送）。

## 4. 脚本运行 owner 化（stop 改 `current` 头推导）

- `POST /runs` 通过 `ServerRuntime.StartRun(request, owner)` 找到该租约的 `RunInstance`，启动前校验租约仍在 `LeaseTable` 中有效，否则 `409 owner-expired`。每个实例独立持有 `ScriptRunService`、最近 64 条运行记录与日志缓冲；不同实例可并行，同一实例重复启动返回 `409 run-busy` + `details: { currentRunId, heldBy }`。
- 脚本、MCU、采集、手柄、告警回执的日志按实例分开。即使脚本已经结束，其结束事件及异步告警仍归原实例；没有 owner 的系统输出不会推给 GUI。
- **脚本严格归属启动租约**：显式 `DELETE` 或 TTL 过期时，`OnLeaseReleased` 关闭该实例，取消并等待其脚本退出（最长 5s），再回收该实例的外设和事件流；被取消脚本的运行结果记为 `cancelled`（`errorCode=cancelled`）。
- **脚本取帧绑定所属租约采集卡**：脚本运行时通过 `ResolveScriptFrameHub(ownerId)` 取得该 owner 自己 `CaptureSession.Frames`（每个 owner 独立创建 `FrameHub` 与 `CaptureSession`），经 `HostRunCoordinator.RunWithFrames` 传给 `HostRunScope`；`AcquireFrame`、`MaaVisionService` 与 `CaptureUsageLease` 均只作用于该 `FrameHub`。若该 owner 未连接采集源，需要图像识别的脚本直接以 `failed` / `capture-not-connected` 失败，**不存在可回退的全局主采集源，也绝不借用其他 owner 的相机**。释放某 owner 租约只断开并销毁该 owner 的采集会话与 `FrameHub`，不影响其他 owner 的采集会话。
- **脚本按键绑定所属租约 MCU**：`ServerRuntime` 不存在全局共享 `Mcu` 或全局 `_mcuOwnerId` 指针。每个 owner 经 `GetOrCreateOwnerMcu(ownerId)` 获得独立 `McuSession`（内部各自持有独立的 `MaaControllerSession`/`IControllerSession` 与 `McuCommandQueue`）。脚本经 `controllerForOwner(ownerId)` 解析到该 owner 自己的 `IControllerSession` 创建 `HostRunCoordinator`，输入预留也只用该 owner 的 `ReserveScriptInput()`。非 mock 下脚本仅在**该 owner 自己的**控制器 `InputConnected` 时执行按键（`IsMcuConnectedForScriptOwner`）；mock 下判断该 owner 自己的 `IsMockConnected`（不同 owner 的 mock MCU 可同时在线、互不影响）。未连接时 `AutoConnectForScriptOwner` 只在该 owner 自己的会话上自动连接，连接前后复核租约活跃；租约释放仅断开并释放该 owner 的 `McuSession` 与控制器。
- ECS 音频动作（`AUDIO_SCORE` 等）：在 server 进程内执行，读全局音频源 + 识别结果；**不跨进程发数据**（脚本识别数据流 = Core 内部端口调用，非 HTTP）。
- `POST /runs/current/stop`：按 owner 头推导当前运行，仅当当前运行归属该 owner 才停止；他 owner 调用为幂等空操作（`200`，不触及他人运行）；无 owner 头 → `409 owner-missing`。

## 5. 实时通道（三个 owner 级 WebSocket，统一通道设计）

### 5.1 输入 WS（owner 化 pad 会话）

- `POST /pad/current` body 可带 `{ sourceId? }`；**每租约单例 get-or-create**（同 owner 重复创建返回同一会话），绑定调用者 owner；`PadSessionState` 加 `OwnerId`；响应 `{sessionId, wsUrl}`，`wsUrl` 恒为 `/api/v1/pad/current/ws`。
- `GET /pad/current/ws` 按 `X-EasyCon-Owner` 头解析该 owner 的 pad 会话（无会话 → `404 session-not-found`）；会话天然归属握手 owner，不存在跨 owner 访问路径。
- 帧 JSON 加可空 `ownerId`（与握手 owner 同值冗余校验，不匹配丢弃 + `device-busy` 信封，Busy 回压策略见 `src/EasyCon.Server/PadSessionManager.cs`）：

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
- 同 owner 脚本运行中：手动输入 `Busy`（现状）；不同 owner 或脚本占用时的 `cmd`/`input-begin` 在 WS 上返回 `{ "type":"error", "cmd":"…", "ok":false, "message":"device-busy: …" }` 帧（对应 HTTP 冲突语义为 `409 device-busy` + `details.heldBy`）。回执规则：`input-begin` 与所有非 `input-*` 命令（`flash`/`reset`/`clear-flash`/`remote-start`/`remote-stop`/录制控制等）返回 `result`/`error` 回执；其余 `input-*` 仅非 Busy 失败时发 `error` 帧。

### 5.2 帧流 WS（owner 级视频）

- `GET /capture/stream` owner 升级：该 owner 自己的 `CaptureSession` 分片（`ConcurrentDictionary<string, CaptureSession>`，`ServerRuntime` 改造）；线格式沿用 `RawFrameCodec`（BGR3，30fps 节流，按帧去重）。
- 未持有该 owner 采集连接 → 升级前 `409 not-connected`。
- **取消**全局单例 MJPEG 回退形态（§0.5）：`/capture/stream` 只服务 owner 连接。
- `POST /capture/connect` 的 `normalization` 归一化结果写进该 owner 自己的 `CaptureSession.State()`；`/recognize` 只读该 owner 的采集帧。

### 5.3 资金流 WS（alerts 走新增 stream，旧接口弃用）

- `POST /api/v1/alerts/stream` → 响应 `{ wsUrl: "ws://127.0.0.1:19391/api/v1/alerts/stream/{streamId}/ws" }`（GUI 以自己的 owner 申请）。
- `GET /api/v1/alerts/stream/{streamId}/ws` WS 升级：帧形态 = 现有 SSE `alert` 事件信封 `{ kind:"alert", channel, name, provider, message, ok, detail, occurredAt }`；server `ServerAlertService` 分发时同时写 SSE 缓冲（兼容 `GET /events`）与该 owner 的 alerts WS。
- 资金流（充值/扣款/结算事件）后续以同通道扩展 `kind:"funds"` 帧；**旧的逐事件 HTTP 端点（`/alerts/test` 保留为管理端点）不保留双份推送路径**。
- owner 释放时 server 关闭其 alerts WS（不中断分发本身）。

## 6. GUI 客户端改造（EasyCon.Client / EasyCon2.Avalonia）

- owner token 只是**每次 GUI 实例启动时申请的临时租约**：仅保存在 `ConnectedServer` 进程内存中，**绝不写入 `config.json` 或 `ConfigState`**。`ServerConnectionOptions` 不持久化 owner（首次申请强制 `reuse=null` 申请全新 token）；`ConnectedServer` 启动时：`health.supportsOwner == true` → `POST /leases` → 拿到 owner 存入内存 `_ownerId` → 所有 owner 端点请求头加 `X-EasyCon-Owner`（含 SSE 与三个 WS 握手的 `SetRequestHeader`）。仅在本进程生命周期内的续签/断线重连复用内存 `_ownerId`（`reuse` 失效遇 `owner-expired` 时再以 `reuse=null` 申请新 token 并更新内存值）。
- 新增 `IFundClient`（alerts stream）与三 WS 的客户端封装：`PadConnection`（已有，加 `ownerId` 帧字段 + cmd 帧）、`FrameStreamClient`（读 owner 帧流）、`FundClient`（读 alerts/funds 帧流）；三者并行长连。
- `RemoteDeviceService`/`RemoteCaptureService`/`RemoteScriptService`：
  - 冲突处理只读 409 `details.heldBy` 做内部决策（如自动 connect 重试），**界面不显示 owner 字样**（§0.1）；用户可见提示只说"设备被占用"。
  - 画板逐键/烧录/远程启停改走 §5.1 命令帧；`RemoteDrawingRunner` 不再逐条发 HTTP。
  - GUI 关闭或停止：取消事件流与续签，再 `DELETE /leases/current`；重启仅重建自己的实例。无论谁启动了服务，GUI 都不关服或杀进程。
- 启动时先探测健康服务；仅在服务不可用时由 `ServerLauncher` 运行 `ezcon serve --port N --exit-when-idle`。该参数为自启服务增加首次连接超时：30 秒仍未拿到首份租约则退出。手动启动的服务会等待首个实例；最后一个实例离开后的退出规则相同。

## 7. 实施阶段（规范先行，本次已整体落地）

| 阶段 | 内容 |
|---|---|
| **A** | `LeaseTable` + `POST/GET/DELETE /leases` + `ApiAuthGate` 双因子 + `HealthResponse.supportsOwner` + 按 owner 隔离的 `Snapshot(ownerId)` 与 `leases` 段。 |
| **B** | MCU 命令通道 owner 化：`McuSession` 按 owner 独立实例化（`ConcurrentDictionary<string, McuSession>`，各自独立控制器与命令队列，无全局 `Mcu`）；`/devices/mcu/command` 仅保留 §2 列出的 op；高精度 op 删除。 |
| **C** | pad WS owner 化 + 帧 `ownerId` + cmd 帧（flash chunk 流 / remote-start / remote-stop / record / input-*）+ SSE `mcu.flashProgress`；`PadSessionManager` 按 owner 索引。 |
| **D** | 采集按 owner 独立 `CaptureSession`/`FrameHub` 分片 + owner 帧流 WS；全局 MJPEG 与全局 `FrameHub` 取消；`/recognize`/`/eval` 只读请求 owner 的采集帧。 |
| **E** | 音频全局端点（§3，含 `audio/recognize` server 端识别 + GUI 本地音频路径删除）；资金流 WS（§5.3）；`/runs` owner 化（§4）；SSE owner 过滤。 |

`docs/ServerArchitecture.md` 已同步改写租约/音频/pad/帧流相关章节。

## 8. 契约测试断言（RepoContractTests 增补）

- `LeaseTable` 类型与 `"X-EasyCon-Owner"` 字面量只出现在 `EasyCon.Protocol`/`EasyCon.Server`（及测试）；UI 工程 `src/EasyCon2.Avalonia` 零引用，客户端统一经 `ApiAuth.OwnerHeaderName` 读取头名。
- `McuSession`/`CaptureSession` 在 `src/EasyCon.Server/ServerRuntime.cs` 按 owner 分片（`ConcurrentDictionary<string, McuSession>` / `ConcurrentDictionary<string, CaptureSession>`）；空 owner 表示系统态，不引入保留 owner 名。
- GUI 工程 `src/EasyCon2.Avalonia` 不得引用 `LeaseTable`、不得出现 `WasapiAudioCapture` / `AudioRecognition` / `AudioMatchMonitor`（音频识别全部在 server），ViewModel 不得出现 `Owner*`/`Lease*` 公开展示属性（界面零 owner 字样）；`ConfigState` 不含 `OwnerId`（临时租约不落盘）。
- `src/EasyCon.Audio/AudioRecognition.cs` 的音频识别端点调用方位于 `src/EasyCon.Server/ServerAudioService.cs`（`EasyCon.Client` 与 GUI 侧零引用 `AudioRecognition`）；`src/EasyCon.Core/Capabilities/AudioLabelService.cs` 是 §4 约定的脚本 ECS 音频内部端口服务，仅在 server 进程内运行。

## 9. 开放项（实施时需定值）

- `LeaseTtlMs` 默认 30min，`serve --owner-ttl` 是否暴露（建议暴露）。
- flash chunk 4096B 是否按 `McuCommandQueue` FIFO 容量调（先 4096B，联调后定）。
- 资金流帧的完整 schema（`funds` kind 的字段）在阶段 E 细化；先落地 `alert` 形态。
