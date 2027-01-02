# ezcon serve 接口差异与无感替换补齐清单

> 盘点日期：2026-12-31
> 盘点基准：当前工作树（上一提交 `90afabc2`）。
> 目标端：.NET `src/EasyCon.Server` + `src/EasyCon2.CLI`（`ezcon serve`）。
> Rust 端：`nextgen`（`ezcon serve` 及同仓库 CLI）。
> 方法：按源码逐路由/逐 DTO/逐选项静态核对；**尚未**启动 .NET 服务做实时抓包，本文中的字段与错误文案以当前 DTO、`ApiHost`、`ServerRuntime` 定义为准。

## 0. 结论

**Rust 已覆盖完整 `/api/v1` 路由面（约 40+ 个 method/path 组合），但“无感替换”仍未完成。**

本轮已落地：

- 完整 `/api/v1` 路由：health / leases / snapshot / events(SSE) / options /
  devices/mcu / capture / recognize(crop) / eval / runs / alerts / audio / pad /
  shutdown；所有路由共用 Bearer 中间件，owner 路由走统一的
  `required_owner`（缺失 409 `owner-missing`，失效 409 `owner-expired`），
  可选 owner 路由走 `optional_owner` 并 `touch` 租约。
- `LeaseTable<RuntimeHooks>`：`FlowState` 装配了真实 `V1Runtime`，`OwnerScope`
  按 owner 懒创建并持有 mcu / capture / pad / run / alertsStream 状态；
  `leased` 视图通过 `holdings` 返回 `heldDevices/heldPadSessions`；
  释放回调 `RuntimeHooks::released` 取消运行并清理 MCU/采集/pad/告警流。
- 进程内 ECS 运行服务（启动/停止/当前状态/历史）、采集原始帧、音频 PCM
  流、pad WebSocket、告警与 QQ 绑定端点、SSE 事件回放均有 Rust 实现。
- 旧 `/api/*`（IR Flow、MJPEG、WebRTC、files/workflow 等）保留为 Rust 扩展，
  不冒充 `/api/v1`。

仍需补齐的关键项（详见 §4）：

- `recognize` 仅 `crop` 真正可用；`ocr`/`template-match` 返回 422
  `capability-missing`，`eval` 返回 `{ok:false}` 占位，`audio/recognize` 返回 422 占位。
- 释放 owner 时运行只是请求取消，未等待清理完成（`.NET` 最多等待 5 秒）；
  `--exit-when-idle`、`GET /` 状态页、`/mcp`、同端口 `/mcp` 工具、
  请求体 4MB 限制与未知路由统一错误 fallback 仍未实现。
- `serve --port` 仍只绑定 `127.0.0.1`，未覆盖 `localhost`/IPv6 Host；
  `serviceVersion` 仍是 crate `0.1.0`（产品版本 `1.7.0-rc1`）。
- 采集枚举/打开使用阻塞调用，缺少与 `.NET` 逐字对齐的归一化参数和关闭原因；
  pad 的 flash 分片/命令回复细节、告警/音频 provider 语义仍需逐项核对。
- 完整替换（Python、告警/音频识别、MCP 和全部 CLI 子命令）仍未完成。

**粗量级**：路由壳与 owner 资源域已具备基础；剩余工作集中在识别/音频/告警能力、
运行清理与 idle 退出、协议逐字对齐、MCP 与 CLI 面。

> 优先级标记：**P0** = `ezcon serve` 无感替换必需；**P1** = 完整前端/客户端能力必需；**P2** = 可按产品范围延期，但需显式声明不兼容。

## 1. 判定“无感替换”的标准

满足以下条件才算替换成功，而不是“Rust 能启动”：

1. **调用方式一致**：同一可执行名/参数（`ezcon serve --port ...`）可启动；旧客户端/前端无需改代码、无需改配置。
2. **接口契约一致**：method、path、HTTP 状态码、`Content-Type`、JSON 字段名/大小写/null 省略规则、分页/排序、错误码与错误消息均一致。
3. **鉴权一致**：`/api/v1`（含 SSE 与 WebSocket 握手）要求 `Authorization: Bearer`；owner 头缺失/失效分别返回 `owner-missing`/`owner-expired`；不要求 owner 的接口只记录有 owner 头时的活动。
4. **生命周期一致**：租约续期/过期/释放触发资源回收；最后一个 owner 退出后的 idle 复查、`--exit-when-idle`、`POST /api/v1/shutdown` 行为一致。
5. **实时协议一致**：SSE 的 `Last-Event-ID` 续传、事件类型与顺序；cap/pad/alert/audio WebSocket 的 JSON/二进制帧、关闭原因一致。
6. **CLI 面一致**：命令名、选项名/短名、默认值、帮助文本、启动横幅、stdout/stderr 文案、退出码一致。

> 说明：`nextgen/docs/design/rust-ezcon-design.md` 中“14 端点对齐”是早期旧文档的口径，和当前 .NET `ApiHost` 实际接口不一致；本文及 `serve-owner-lease-design.md` 以当前源码为准。

## 2. 接口面盘点：路由已覆盖，能力/语义仍有缺口

### 2.1 基础与租约

| 接口 | .NET 行为 | Rust 当前 | 差距 |
|---|---|---|---|
| `GET /` | 返回中文状态首页 HTML（“伊机控运行中”） | 已实现（`root_page`，与 .NET `RootPageHtml` 逐字一致，`text/html; charset=utf-8`） | 已对齐（2027-01-02） |
| `GET /api/v1/health` | Bearer；`{ok,service:"easycon",serviceVersion,apiVersion:1,serverId,startedAt,supportsOwner:true}` | 已实现 | `serviceVersion` 已改用产品版本 `PRODUCT_VERSION`（CLI 契约测试防漂移）；`serverId` 为 32 位 hex |
| `GET /api/v1/leases` | Bearer；`{active:[LeaseView]}`，按创建时间升序 | 已实现 | `RuntimeHooks::holdings` 已按 owner 填 `heldDevices/heldPadSessions`；需核对与 .NET 的字段细节 |
| `POST /api/v1/leases` | Bearer；空 body/`{}` 新建，`{reuse}` 续租；失效/关闭错误见 §4 | 已实现 | 行为已覆盖；补“续租时 touch/活动”与真实资源状态 |
| `DELETE /api/v1/leases/current` | Bearer + owner；释放当前 owner；返回 `{ok:true}` | 已实现 | `RuntimeHooks::released` 会取消运行并清理 MCU/采集/pad/告警流；尚未等待运行清理完成 |
| `GET /api/v1/snapshot` | optional owner；返回 `ServerSnapshotDto(server,mcu,capture,pad,script,options,leases?,audio?)` | 已实现 | 形状来自 `V1Runtime::snapshot`；需逐字段对照 .NET DTO（含 null 省略规则） |
| `GET /api/v1/events` | owner 必需；SSE；首帧 `state`，支持 `Last-Event-ID`/query 续传；`log/run/alert` 事件 | 已实现 | 已有事件总线/回放与首帧 state；owner 释放时结束 SSE、事件字段逐项核对仍待补 |

### 2.2 设备控制、采集、视觉、选项

| 接口组 | .NET 路径（均在 `/api/v1`） | Rust 当前 | 差距 |
|---|---|---|---|
| MCU | `GET devices/mcu/ports`、`POST connect`、`POST disconnect`、`POST command`、`PUT debug` | 已实现（owner scope） | `endpoint="mock"`、`auto`/串口连接与 command/debug 已接通；flash/reset 命令细节、错误码与 .NET 逐项对照仍需补 |
| 采集 | `GET capture/sources`、`POST capture/connect`、`POST capture/disconnect`、`capture/stream` | 已实现基础（owner scope + raw WS） | 枚举/打开仍是阻塞调用；backend/归一化参数、源错误文案、关闭原因与 .NET 逐项对照仍需补 |
| 识别 | `POST recognize`（`template-match`/`ocr`/`crop`，空图用当前帧，ROI/ROI PNG 字段） | `crop` 已实现；`template-match` 接 OpenCV 原生匹配（前置 `template_label` 转换层），`ocr` 接 `create_ocr`；无原生库时 422 `capability-missing` | 接口已对齐；原生库实测、OCR 配置 plumbing、template-match 的 roiPng/route 仍待补 |
| 试算 | `POST eval` `{code}`，空 code 返回 `invalid-request` | 已实现：复用 `easycon-ecs-run` 求值，返回 `{ok,text}`（编译失败/运行错误/15s 超时/200 行截断） | 诊断文案为 Rust 原生（决策 D）；逐字 golden 仍待补 |
| 选项 | `GET /options`、`PATCH /options`（只允许 `ocrProfile`，未知字段报错） | 已实现 GET/PATCH（未知字段 400）；旧 `/api/options` GET/POST 仍保留 | 需核对 `ServerOptionsDto` 字段与错误文案；旧 alias 可保留 |

### 2.3 脚本运行（与旧 Rust Flow 本质不同）

| 接口 | .NET 行为 | Rust 当前 | 差距 |
|---|---|---|---|
| `POST /api/v1/runs` | 202 `{runId,state:"running"}`；`sourceKind=file|content`、项目路径/入口/内容/args；owner 失效 409；空白/未知 sourceKind 400；文件不存在 400；占用 409 `run-busy` | 已实现（owner 级 ECS 运行） | 接入 `easycon-ecs-run`；需逐项核对 sourceKind/args、错误文案、清理等待与 .NET 差异 |
| `GET /api/v1/runs/current` | 当前 owner 的运行状态（快照中的 `script`） | 已实现 | 需核对字段与状态机 |
| `POST /api/v1/runs/current/stop` | 按 owner 头停当前运行，返回快照中的 script | 已实现（按 owner 取消） | 需核对取消后清理完成语义 |
| `GET /api/v1/runs?limit=20` | 最近运行记录，默认 20、上限 200、新→旧 | 已实现 | 需核对分页/上限错误与记录字段 |
| `GET /api/v1/runs/{runId}` | 单条 `RunRecordDto`，未知 404 `找不到运行: {id}` | 已实现 | 需核对记录字段 |
| 运行语义 | `ScriptStateDto(state,runId,name,startedAt,stopRequested,lastResult,ownerId?)`；状态含 running/完成/错误/清理/诊断路径 | 已在 serve 进程内建立 owner 级 Runner（`easycon-ecs-run`） | 需核对成功/取消/错误/清理状态与 .NET 逐字语义；`log` 事件与诊断路径仍有缺口 |

### 2.4 pad、告警、音频

| 接口组 | .NET 路径 | Rust 当前 | 差距 |
|---|---|---|---|
| pad 会话 | `POST pad/current`、`DELETE pad/current`、WebSocket `GET pad/current/ws` | 已实现 owner 级会话 + WebSocket | JSON 控制帧已接通；命令结果帧/flash 分片、keepalive 与错误文案需逐项核对 |
| 告警配置/测试/QQ | `GET/PUT alerts/config`、`POST alerts/test`、`POST alerts/qq/verify`、`POST alerts/qq/bind`、`GET alerts/qq/bind/{id}`、`POST alerts/qq/bind/{id}/cancel` | 已实现路由与内存操作 | 真实告警通道/QQ 绑定与 `schema_version/app_id/load_error` 等混合字段仍需对齐/验证 |
| 告警流 | `POST alerts/stream`→`{wsUrl}`；`GET alerts/stream/{id}/ws`（owner 校验/告警流归属/错误码） | 已实现（owner 归属校验 + WebSocket 文本事件） | 真实告警事件来源需接入 |
| 音频 | `GET audio/devices`、`POST audio/connect`、`POST audio/disconnect`、`GET audio/labels`、`POST audio/recognize`、WebSocket `audio/stream`（原始 PCM16LE，64 字节头） | 已实现设备/连接/标签/PCM 流；`audio/recognize` 返回 422 占位 | P2：需补真实音频识别；核对 64 字节头与有界 channel 语义 |

### 2.5 生命周期、MCP 与 Rust 自有扩展

| 项目 | .NET | Rust 当前 | 结论 |
|---|---|---|---|
| `POST /api/v1/shutdown` | 配置了 shutdown 回调时先 `TryBeginShutdown()`；有租约/回收中→409 `device-busy` `仍有运行实例，不能关闭后台服务`；成功 200 后请求停机 | 已实现：调用 `try_begin_shutdown()` 并请求 `serve_flow` 优雅停机 | 需核对“有租约/回收中”错误文案；`--exit-when-idle` 尚未接入 |
| `--exit-when-idle` | 首租约 30 秒内未获得则退出；最后租约释放后约 500ms 复查，脚本 running 时延后 | 仍未接入；`RuntimeHooks::idle` 仅唤醒等待者，`serve_flow` 未据此退出 | P0 |
| `--mcp-allow-dangerous` | 接收；同端口 `/mcp`（Streamable HTTP，默认不校验 Bearer） | CLI 无此选项；`--mcp` 直接报未实现 | P1/P2：即使 MCP 延迟实现，**为不破坏调用也应先接受选项**并明确提示/降级 |
| `/mcp` | 同 API 端口，默认无鉴权；工具依赖 ServerRuntime | 无 | 若要完整替换需要实现；若产品决定冻结 MCP，须在验收范围中明确排除 |
| 旧 `/api/*` | .NET 没有这些 v1 之外的旧路径 | `/api/state`、`/api/devices/{kind}`、`/api/connections/{kind}`、`/api/video/frame|stream`、`/api/files`、`/api/workflow`、`/api/health`、`/api/options`、`/api/device/*`、`/api/flow/*`、`/api/node/run`、`/api/webrtc/*` | 保留作 Rust 扩展即可，但不能冒充 v1；注意 `/api/health` 与 `/api/v1/health` 服务名/形状不同 |
| WebRTC | .NET serve 无 WHIP `/api/webrtc/offer`（这是 Rust 现有扩展） | 有 | 可保留为附加能力，不属于补齐 .NET 兼容的必需项 |

## 3. 行为/协议差异（比路由数量更容易造成“看似通了但客户端不认”）

### 3.1 鉴权与 owner 推导

.NET [ApiAuthGate.cs](../../../src/EasyCon.Server/ApiAuthGate.cs) 的规则是统一中间件：

- 默认保护前缀 `["/api/v1"]`；`/mcp` 默认不保护。Bearer scheme 大小写不敏感，token 比较为常量时间；失败 401 `unauthorized` + `WWW-Authenticate: Bearer`。
- `RequiresOwner(path, method)`：`events`、`runs*`、`devices/mcu/*`、`capture/*`、`pad/current|current/ws`、alert stream 等要求 owner；`leases` 列表/创建不需要；`leases/current` 仅 `DELETE` 需要 owner；其余接口“可带 owner 头，带了就 touch 租约”，但不强制。
- 缺失 owner 统一 409 `owner-missing` `缺少 X-EasyCon-Owner 请求头，请先获取 owner 租约`；失效统一 409 `owner-expired` `owner 租约不存在或已过期，请重新获取租约`。WebSocket/SSE 在握手或建流前校验，不能先升级再报错。
- .NET `ApiHost` 同时注册 `127.0.0.1` 与 `localhost` 前缀并支持 IPv6 loopback；Rust 现已同时绑定 `127.0.0.1` 与 `[::1]` 同端口（IPv6 不可用时降级单栈），`allowed` 接受 `127.0.0.1`/`localhost`/`[::1]` 同端口 Host/Origin。客户端使用 `http://localhost:19391` 或 `http://[::1]:19391` 均可（已纳入测试）。

Rust 现已实现全局 Bearer 中间件，以及统一的 `required_owner` / `optional_owner`
提取函数（`v1_api.rs`），owner 路由在进入 handler 前校验并 `touch`；`DELETE
leases/current`、lease list/acquire 仍按各自规则消费 owner 头。`localhost`/IPv6 Host
接受与 404 fallback 已补齐。

### 3.2 DTO、错误信封与请求约束

- .NET DTO 定义在 [Dtos.cs](../../../src/EasyCon.Protocol/Dtos.cs)：camelCase；可空字段 `WhenWritingNull` 省略；输入大小写不敏感；告警配置有 `JsonPropertyName` 指定的 `snake_case` 字段（如 `schema_version/app_id/load_error`）。
- `.NET` 错误统一 `{"error":{"code","message","details?"}}`，常用 code 见 [ApiRoutes.cs](../../../src/EasyCon.Protocol/ApiRoutes.cs)：`invalid-request/invalid-source/source-both/run-busy/run-not-found/session-not-found/device-busy/not-connected/capability-missing/capture-busy/capture-not-found/audio-busy/audio-not-found/owner-missing/owner-expired/owner-mismatch/unsupported/unauthorized/internal`。Rust 旧 `/api/*` 使用 `{error:"..."}`，不可混用；`/api/v1` 必须统一信封。
- 请求体：>4MB → 413 `invalid-request` `请求体过大`；空 JSON body 默认 400 `invalid-request` `请求体不能为空`；错误 JSON 类型 400 `请求体必须是 JSON 对象`；普通非法 JSON 为 `请求 JSON 无效`。例外：`POST leases` 空白 body 视为 `{}`；`POST alerts/test` 空白 body 允许。Rust 当前 `acquire_lease` 已兼容空白 body，但其他路由务必按 .NET 各自例外处理，不要套一个全局 JSON extractor 导致错误文案/状态码偏差。
- `POST /api/v1/runs` 的 `sourceKind` 归一化：trim+lowercase，必须 `file` 或 `content`；空白/未知/文件不存在/目录不存在/IO 错误对应不同的 400 文案；`file` 不能同时带 `content`。`PATCH /options` 要拒绝未知字段（`未知字段: {name}`）。
- 未知路由统一 404 `unknown` 语义为 `invalid-request` + `未知路由: {method} {path}`；Rust axum 默认 404 无 .NET 错误信封，需自定义 fallback。

### 3.3 SSE

.NET `GET /api/v1/events`：

- owner 必须有效，且连接建立前租约已释放会返回 409 `owner-expired` `owner 租约已释放`。
- `text/event-stream; charset=utf-8`、no-cache、keep-alive/chunked；第一帧为 `state`（携带当前 `snapshot`），之后 replay 再转 live；支持 `Last-Event-ID` 头和 `lastEventId` query。
- 事件 envelope：`kind` = `state|log|run|alert`，按类型带 `snapshot/lines/run/message/alertKind/channel/name/provider/ok/detail/occurredAt/ownerId`。
- 租约释放/通道关闭时结束流。Rust 已实现内存事件总线、有界回放和 SSE 首帧/续传；
  目前释放 owner 时不会主动结束已建立的 SSE 流，且事件字段需逐项对照 .NET。旧
  `/api/events`（若有）是另一套结构，不能直接复用格式。

### 3.4 WebSocket 二进制/JSON 协议

| 流 | .NET 协议要点 | Rust 现状/影响 |
|---|---|---|
| `capture/stream` | owner 校验；非 WS 返回 200 `{ok:true,message:"capture/stream 仅通过 WebSocket 升级提供当前 owner 的原始帧流。"}`；WS 二进制 `RawFrameCodec`，BGR3（灰度转 BGR3），按 `SourceEpoch*1_000_000+FrameId` 去重，约 30fps（33ms write / 10ms idle），结束 `capture-stream-end`；未连接 409 `当前 owner 未连接采集设备，无法拉取视频流` | 已实现 raw WS（40 字节头、BGR3、epoch/sequence 去重、33ms/10ms）；未实现 `capture-stream-end` 文本帧（仅发 Close）；需核对灰度转换/错误顺序 |
| `pad/current/ws` | owner 校验；无会话 404 `session-not-found`；非 WS 400 `pad 会话需要 WebSocket 升级请求`；JSON 帧 `key/direction/hat/report/reset/cmd/keepalive`；回复 `{type,cmd,message,ok,sessionId}`；含 flash 分片与命令错误帧 | 已实现 owner 会话 + WS JSON 控制/回复；flash/命令错误帧细节需核对 |
| `alerts/stream/{id}/ws` | owner 校验；未知流 404 `找不到告警流: {id}`；非本人 403 `owner-mismatch` `告警流属于其他 owner`；非 WS 400 `告警流需要 WebSocket 升级请求`；文本事件 | 已实现归属检查与 WebSocket 转发；真实告警事件源需接入 |
| `audio/stream` | `/api/v1` Bearer 但无 owner 强制；非 WS 200 `{ok:true,message:"Use WebSocket upgrade for raw PCM16 LE stream (AudioFrameCodec 64-byte header)."}`；二进制 64 字节头+PCM16LE；有界 channel 64 DropOldest；结束 `audio-stream-end` | 已实现 64 字节头 + PCM16LE 流与非 WS 提示；未实现 `audio-stream-end`/DropOldest 细节，需核对 |

> 注意：`ServeCommand` 启动横幅把 `capture/stream` 描述成“MJPEG 实时帧”，但当前 `ApiHost` 实际实现是 WebSocket 原始帧流；实现与验收应以 `ApiHost` 为准，并顺手修正旧文案，避免误导客户端。

### 3.5 生命周期、资源回收和退出

- .NET 以 owner 为资源隔离单位：每 owner 独立 MCU 会话、采集会话、pad 单例、运行实例与事件订阅；告警流和音频另有自己的规则（音频为全局，不随租约回收）。
- Rust 已用 `V1Runtime`/`OwnerScope` 做 per-owner 隔离，并装配 `LeaseTable<RuntimeHooks>`：
  释放时取消运行、断 MCU、停采集、清 pad 与告警流。仍未等待运行清理完成，
  `serve_flow` 只监听 Ctrl+C 与 `/api/v1/shutdown`，未连接 idle/`--exit-when-idle`。
- 租约过期/释放必须：取消该 owner 当前运行（等待清理、产生诊断/记录）→ 释放 MCU/采集/pad/告警订阅 → 再 `idle` 判定。释放回调要幂等，重复 DELETE、并发过期、关闭中请求不能双释放/泄漏。
- 运行中的脚本要能阻止 idle 退出（.NET 会重新排 500ms 检查）；`POST /api/v1/shutdown` 遇到 active lease/releasing 返回 409，而不是强杀。关闭期间新租约 503 `not-connected`，新 owner 端点同样不能漏接。

## 4. 依赖的能力缺口（不是接口层能补出来的）

| 能力 | 当前 Rust | 对替换的影响 | 归属 |
|---|---|---|---|
| ECS 项目/脚本运行服务 | serve 已接入进程内 ECS Runner（`easycon-ecs-run`），支持启动/停止/当前/历史 | 需逐项核对 .NET 状态/错误/清理/诊断与日志事件 | P0（收尾） |
| owner 资源域 | `V1Runtime` + `OwnerScope` + `LeaseTable<RuntimeHooks>` 已落地 | 基础隔离与回收已具备；清理等待、idle 退出待补 | P0（收尾） |
| MCU 串口/flash/维护命令 | v1 已接 mock/串口 connect/debug/command | flash/reset 与命令队列逐项对齐待补 | P0（收尾） |
| 采集源/归一化/原始帧 | v1 已有 sources/connect/disconnect/raw WS 与 crop | 阻塞枚举、归一化/关闭原因需对齐 | P0（收尾） |
| OCR / 模板匹配 / eval | `recognize` 仅 crop，ocr/template-match 返回 422；`eval` 占位 | 需接 Rust 视觉/ECS 求值能力 | P1 |
| 告警（QQ 等） | 路由/配置/流已有内存实现 | 真实通道与 QQ 绑定细节需补 | P1/P2 |
| 音频采集/识别/标签 | 设备/连接/标签/PCM 流已实现；识别为占位 | 真实音频识别与流细节需补 | P2 |
| Python 脚本 | CLI 无 `py/pyi/initpy`；serve 无 `--python-dll` | .NET serve 可用 .py 运行脚本，Rust 不能 | P2（若产品不承诺 Python，需明确排除） |
| MCP | `--mcp` 直接未实现；serve 无 `/mcp` | 依赖 MCP 的客户端不能替换 | P2（按既有决策可延后，但需处理选项兼容） |
| 版本/构建信息 | web-host crate 版本 0.1.0；CLI product 1.7.0-rc1 | health/snapshot 的 `serviceVersion` 与客户端校验可能不一致 | P0（小改动） |

补充：Rust 的 `labels` 已按先前决策去掉 Maa 转换、`init` 模板仍提示 `ezcon initpy`，这说明 CLI 层也存在“同名命令、不同能力”的情况；若要求整个 `ezcon` 无感替换，这不能忽略。

## 5. CLI 全命令面差异（替换整个 `ezcon` 时需要）

### 5.1 全局行为

| 项 | .NET `Program.cs` | Rust 当前 | 差异 |
|---|---|---|---|
| 版本 | `--version` 单独输出 `1.7.0-rc1`；与其他参数组合报错退出 1 | 已对齐 | 通过（但 serve 的 `serviceVersion` 仍是 crate 版本，见 §0） |
| 无参数 | 帮助 + stderr `Required command was not provided.` 退出 1 | 已对齐 | 通过（帮助文本由 clap 生成，不能保证逐字一致，若做快照测试需对比） |
| 横幅 | 4 行固定横幅；`format/lsp/--mcp/labels/maa/init/initpy/py/pyi` 抑制 | 已对齐前一组；但 Rust 没有后三个命令 | 新增 Python 命令时必须同步抑制规则 |
| `--mcp [--allow-dangerous]` | 启动 stdio MCP | 直接 stderr “延后里程碑”退出 1 | 未实现 |

### 5.2 子命令差异

| 命令 | .NET | Rust 当前 | 差距/建议 |
|---|---|---|---|
| `run` | `file`、`--device/-d`、`--videotype/-vt`、`--verbose`（无短名）、`--port/-p`、`--profiles`、`--compatibility`、`--ocr-profile`；`.py` 自动转 `py`；完整设备/采集/按键/OCR/告警流程、Ctrl+C 130、日志文件 | `file`、`-d/--device`、`-p/--port`、`--videotype`、`-v/--verbose`、`--profiles`；只有 port/source 两项 profile；无 Python 跳转、无 compatibility/OCR profile、无 Ctrl+C 取消、无完整告警/OCR | 统一选项与短名（`-vt` 额外兼容、`-v` 是否保留需决定）、运行行为和输出/退出码逐项对齐；至少要把 serve 与 run 共用 Runner |
| `compile` | 支持 labels、`--out/-o`、`--no-strip`、`--diagnostic-format`；诊断输出含位置/notes；成功文案一致 | 无 labels、无 `--no-strip`；JSON 诊断只输出 `{severity,message}` 到 **stdout**，stderr 打印 `错误:`；默认输出 `.vmn` | 补 `--no-strip` 的语义（ECX（VMN1）是否真的需要 strip 要对齐）、labels 预处理、诊断结构/stdout-stderr；保持字节码交叉测试 |
| `format` | 引擎格式化/诊断；`-o` 输出文件；stdout 与错误由引擎决定 | 自研 `format_source` 仅缩进/`not` 补空格，parse 错误到 stderr，成功无尾换行 | 若要逐字替换，需统一格式化规则、诊断行号/文案、尾换行；否则保留为已知差异并让用户决定 |
| `port` | `--list/-l` 列全部设备 | 有 `--list/-l`，另有 Rust-only `--all`；默认过滤 valid 端口 | 默认输出集合与 `--all` 语义不同；完全兼容要按 .NET 打印全部或把 `--all` 做成显式扩展（注意帮助/快照） |
| `video` | `--list/-l`，`[{index}] {DisplayKey} (id={id}, temporary={bool})` | 实现基本一致；`temporary` 恒 true（ccap id 非持久），`--videotype` 后端映射 | 接受差异先确认客户端是否依赖 `temporary=false`/持久 id；否则需稳定设备标识层 |
| `labels` | `convert` 生成 Maa 资源（含 `--compatibility/--ocr-profile`） | 原生命名校验/`catalog.json`，无 Maa 转换；只有 `convert` + `--output` + `--recursive` | 已有产品决策 D（去 Maa）；若要替换 .NET 需确认是否有下游依赖 Maa 产物，不能仅靠 API 补齐 |
| `init` | 脚手架全套，含 `initpy` | 主要已对齐；模板提示 `ezcon initpy`，但该命令不存在 | 补 `initpy` 或调整模板/功能承诺；验证冲突消息/退出码逐字一致 |
| `py`/`pyi`/`initpy` | Python 脚本运行/存根生成/初始化 | **无** | P2，依赖 Python 嵌入和运行时包 |
| `ir` | IR 编译/执行子命令 | **无** | P1/P2，若保留 IR 工具需补 |
| `modules` | 模块缓存/清单命令 | **无** | P2 |
| `lsp`、`agent`、`maa` | .NET 提供对应子命令 | 均无（`agent` 仅待实现占位；`lsp`/`maa` 无） | 若替换整个 CLI 需按范围补齐；至少不支持的命令应给明确错误而非 clap “unrecognized subcommand”（当前只有 `agent` 有占位） |

> CLI 面“完全无感”要求非常苛刻：System.CommandLine 与 clap 生成的帮助文本、错误优先级、未知参数提示天然不同。建议把“脚本/前端可观察契约”（选项、默认值、stdout 关键行、stderr 错误、退出码）作为兼容验收，而不是要求 `--help` 逐字符相同；若要求逐字符，则需为 help/version/banner 输出做快照对齐或自定义 renderer。

## 6. 补齐路线（按依赖排序）

> **当前落地进度（2026-12-31）**：Phase 1 的路由壳层、Bearer/owner 提取与统一错误信封已落地；
> Phase 2 的 `OwnerScope`、`LeaseTable<RuntimeHooks>` 与 release 清理主体已接线（等待运行清理、
> `--exit-when-idle`、`GET /`、4MB 限制、统一 404 fallback 仍待补）；Phase 3 的 runs/events/snapshot
> 主链路已接通；Phase 4 的 MCU/capture/pad/audio 路由已有真实实现或明确占位，OCR/template-match
> 识别与 `eval` 仍为占位。以下路线保留为验收与剩余项顺序，未勾选的 §7 项尚未证明逐字等价。

### Phase 0：冻结兼容契约与黄金样本（先做，避免边写边猜）

- 从 .NET `ApiRoutes.cs`/`Dtos.cs` 生成路由-DTO-错误码清单；为本任务建立黑盒 golden：
  - 每个 `/api/v1` method/path 的正常/400/401/404/409/413/422/500 响应；
  - SSE 首帧、`Last-Event-ID` 续传、租约释放关闭；
  - 四类 WS 的握手、文本/二进制帧、关闭原因；
  - `serve` 的启动 stdout、选项解析错误、退出码、`--port 0` 输出。
- 建立双端可复用的 contract 测试集（对 .NET 录制 fixture，Rust 以同一请求回放）。这一步不需要先写业务。

### Phase 1：`/api/v1` 壳层、DTO、鉴权、错误（P0）

- 全局 Bearer + owner 中间件/提取器；所有 `/api/v1` 路由（先返回明确的 501/占位也要通过鉴权/owner 规则）；统一错误信封、404 fallback、请求体限制、空白 body 例外、`Content-Type`。
- 对齐 `HealthResponse`（`serviceVersion` 等）、`LeaseView` 可选 holdings；保留现有 4 个接口的测试并扩到全路由 meta 测试。
- 补 `GET /` 状态页；对齐 `127.0.0.1` 与 `localhost` 的绑定/接受 Host。
- 新增 `FlowState` 的 per-owner registry 骨架（即使先空实现，也要让所有接口拿到同一个 `OwnerScope` 解析入口）。

**出口标准**：静态路由清单 100% 有 handler；任何未完成能力返回结构化错误而不是框架默认 404/405；鉴权/owner 矩阵测试通过。

### Phase 2：owner 资源域与生命周期（P0，最优先的非壳工作）

- `OwnerScope { mcu, capture, pad, runs, alerts }`，按 owner 懒创建；`LeaseHooks` 切到真实实现（注意 `Weak` 防 Arc 环，回调不可在账本锁内阻塞）。
- MCU 每 owner 会话/命令队列/flash 状态；采集每 owner 会话（source/backend/epoch/frameId/normalization）；pad 每 owner 单例；运行每 owner 当前 run + 历史；告警流 owner 归属。
- 释放顺序：停运行并等待清理 → 断 MCU/采集/pad/告警订阅 → `released` 返回 → 最后一个 owner `idle`；实现 500ms 复查、首租约 30 秒、`--exit-when-idle`、`POST /api/v1/shutdown`（409 `device-busy`）。
- 快照 `GET /snapshot` 从各 owner 状态组装，确保 `script/mcu/capture/pad/options/leases?/audio?` 与 .NET DTO 一致。

**出口标准**：两个 owner 同时连接不同/相同设备互不串；TTL 过期、DELETE、并发过期、最后一个租约释放均无泄漏；`--exit-when-idle` 行为与 .NET 一致；告警/音频全局例外规则正确。

### Phase 3：运行与事件主链路（P0）

- 将 CLI `run` 的 ECS 编译/执行能力抽成 serve 可用的 `ScriptRunner`（不要复制逻辑）：支持 `sourceKind=file|content`、项目路径/入口/args、状态机、stop/Cancel、清理结果、诊断路径、运行记录上限/分页。
- 建立 owner 事件总线 + 有界回放缓存；`GET /api/v1/events` 先 `state` 快照，再按 `Last-Event-ID`/query 回放，再 live；日志/运行/告警事件统一 envelope。
- `POST/GET /runs*` 全量接通；`run-busy`、`owner-expired`、`run-not-found` 等错误与 .NET 一致；旧 `/api/flow/*` 如需保留则与 owner 运行器隔离，不能共享可变全局 run 状态。

**出口标准**：前端可只用 `/api/v1` 完成“连接设备/采集 → 运行脚本 → 看快照/事件 → 停止 → 释放 owner → 自动退出”全流程。

### Phase 4：设备、识别、选项、媒体（P0/P1）

- 填满 MCU/capture/recognize/eval/options 路由；补齐 OCR profile、`RecognizeRequestDto` 三种 type、ROI 校验与 `roiPng`、`frameId/sourceEpoch` 返回；选项持久化/错误语义与 .NET 对齐。
- 二进制协议：`RawFrameCodec`、capture WS 去重/帧率/关闭原因；pad WS JSON/分片/keepalive；alerts WS；audio WS `AudioFrameCodec`。
- 旧 `/api/*` 的 MJPEG/WebRTC 保留但明确不参与 v1；`capture/stream` 必须是独立协议的 WebSocket，不要用 MJPEG 代替。

### Phase 5：告警、音频、Python、MCP（P1/P2，按产品范围裁剪）

- 告警配置/QQ verify/bind/stream（诚实区分本地/外部服务失败；QQ 绑定是长流程，接口契约复杂）。
- 音频设备/采集/识别/标签（PCM16LE 流、模板匹配/录音参数）。
- Python 运行（`--python-dll`、`sourceKind` 对 `.py` 的分发、运行时包/存根 `pyi`/`initpy`），或宣布 Rust 版不承诺 Python 并让调用方显式失败。
- MCP（`/mcp` 同端口 + stdio `--mcp`）；若继续延后，至少让 `serve` 接受 `--mcp-allow-dangerous` 并在启动时提示/禁用，避免现有 GUI 传入该参数导致 clap 直接报错。

### Phase 6：CLI 其余命令与打包（P1/P2）

- 先做“启动不失败”：补齐 `serve` 的 `--mcp-allow-dangerous/--exit-when-idle/--ocr-profile/--python-dll` 选项解析（即便功能分阶段落地）；`run` 补 `--compatibility/--ocr-profile/--videotype` 短名兼容与 Ctrl+C；`compile` 补 `--no-strip`/labels/诊断；`format`/`port`/`video` 做输出对齐。
- 再补 `py/pyi/initpy/ir/modules`；`lsp/agent/maa` 按既定范围决定。
- 统一 `ezcon` 二进制的名称、版本、横幅、帮助/错误/退出码；建立 CLI golden 测试。

## 7. 验收清单（“无感替换”签收表）

### 7.1 API/协议

- [ ] `/api/v1` 所有 method/path 的正常响应字段与 `.NET Dtos.cs` 双向校验（含 null 省略、camelCase、告警 snake_case）。
- [ ] 所有错误码/HTTP 状态/错误文案；未知路由 404；请求体 >4MB 413；空 body/错误 JSON 类型/未知 options 字段。
- [ ] 无 token / 错 token / 缺 owner / 过期 owner / 非本人告警流；SSE/WS 握手同样生效。
- [ ] `GET /` 状态页、`/api/v1/health` 版本字段、`localhost` 与 `127.0.0.1` 访问。
- [ ] `GET /events`：首帧 state、事件顺序、`Last-Event-ID` 头/query 续传、释放后关闭；四个 WS 的帧格式/关闭原因。
- [ ] `GET /snapshot` 在无设备、已连接、运行中、已停止、租约关闭等状态下的字段完整/省略规则。

### 7.2 多 owner 与生命周期

- [ ] owner A/B 各自 MCU、采集、pad、run 隔离；同设备冲突 `device-busy`、同 owner 运行 `run-busy`。
- [ ] lease TTL 到期自动释放并调用真实清理；重复 DELETE 幂等；释放回调 panic 不破坏账本（已有单元测试保持）。
- [ ] `--owner-ttl` 合法/非法值；租约 0 秒/负数边界；`--port 0` 自动端口输出。
- [ ] 最后一个租约释放后 500ms idle；脚本仍 running 时延后；首租约 30 秒超时退出（`--exit-when-idle`）；`POST /shutdown` 在活跃租约/回收中返回 409 `device-busy`。
- [ ] Ctrl+C/退出码/资源释放；关闭中 acquire 返回 503 `not-connected`。

### 7.3 CLI 与功能

- [ ] `serve` 全部选项被接受（即使有功能分阶段不可用，行为要明确、退出码可预期）。
- [ ] `run`/`compile`/`format`/`port`/`video` 的关键 stdout/stderr/退出码与 .NET golden 对比；`run` 的 `.py` 跳转、Ctrl+C 130、profiles/profile 优先级、坐标/标签兼容。
- [ ] `init`/`labels` 的产物、错误消息、退出码；`init` 模板中的 `initpy` 与实际命令一致。
- [ ] `py/pyi/initpy/ir/modules/lsp/agent/maa/--mcp` 要么实现，要么按范围明确列出不兼容并让调用方显式失败；不能静默/模糊失败。

## 8. 开放决策（需要先定，否则“补齐”没有终点）

> **审批决策（2027-01-02，用户批准）**：
> - **替换范围＝完整替换（含 P1/P2）**，方向为 Rust `ezcon serve` 逐步无感替换 .NET serve；按 §6 路线分阶段执行。
> - **MCP 与 Python 均延后，但保留 CLI 选项兼容**：`serve` 必须接受 `--mcp-allow-dangerous`/`--python-dll` 不报错，启动时诚实提示能力不可用，并写入验收例外（§7.3）。`runs` 的 `.py` 须返回明确 `unsupported`，不能静默。
> - **Maa OCR/label**：沿用决策 D（去 Maa），采用「接口兼容、识别行为为 Rust 原生」路线，不重建 Maa 兼容层；OCR/模板匹配能力按 P1 补齐。
> - 已落地切片 1（P0「serve 启动兼容」）：`ServeArgs` 接受全部 .NET serve 选项、横幅修正（capture/stream 实为 WS 原始帧）、MCP/Python/OCR-profile 诚实降级提示、`--exit-when-idle` 接线（首租约 30s、末租约 500ms 复查、running 延后）。
> - 已落地切片 2（P0「协议壳对齐」）：`serviceVersion` 改用产品版本 `PRODUCT_VERSION`（CLI 契约测试防漂移）、`GET /` 状态页（与 .NET `RootPageHtml` 逐字一致）、未知路由按路径区分 fallback（`/api/v1/*`→`未知路由` 信封，legacy→空 404）、4MB 请求体限制（Content-Length 预检 413 `请求体过大` + `DefaultBodyLimit`，鉴权在最外层）。
> - 已落地切片 3（P0「loopback 绑定对齐」）：`serve_flow` 同时绑定 `127.0.0.1` 与 `[::1]` 同端口（IPv6 不可用时降级单栈），共享停机驱动优雅关闭；`allowed` 放宽为接受 `127.0.0.1`/`localhost`/`[::1]` 同端口 Host/Origin，仍拒绝外部 host/异端口/跨站（防 DNS rebinding）。
> - 已落地切片 4（P1「识别/试算能力」）：`eval` 复用 `easycon-ecs-run` 真实求值（编译失败/运行错误/15s 超时/200 行截断，PRINT+ALERT 按执行序）；`recognize` 的 `template-match` 接 OpenCV 原生匹配、`ocr` 接 `create_ocr`（env 配置 `EASYCON_TESSERACT_LIBRARY`/`EASYCON_TESSDATA`），未配置时诚实返回 422 `capability-missing`。**架构决策（用户）**：模板匹配后端保持通用（源图 + 模板图 + 搜索 ROI + 模式），原版 ImgLabel `labelJson` 的解析隔离到前置薄转换层 `web-host/src/template_label.rs`（`adapt_label_json`），核心匹配不背 legacy 格式。**真实模型验证已通过**（见 §10）：代理下载可信 eng.traineddata + 自建 OpenCV ABI bridge + ImageMagick 生成测试图，OCR 与模板匹配均返回真实结果。
> - 已落地切片 5（绿色便携分发 + Windows）：原生运行时随程序分发，不依赖系统级安装。`web-host/src/native.rs` 便携解析（`EASYCON_NATIVE_DIR`/exe 旁 `native/<rid>/`，tesseract 与 OpenCV 共用）；跨平台 bridge [CMake](../../opencv-runtime/bridge/CMakeLists.txt)；macOS 打包 [package-green-macos.sh](../../tools/package-green-macos.sh)（递归收集 dylib + 重写 install_name 为 `@loader_path` + ad-hoc 重签名）、Windows 打包 [package-green-windows.ps1](../../tools/package-green-windows.ps1)（CMake/MSVC + DLL 收集）。已用绿色包（无系统 env）实测 OCR 与模板匹配通过。
> - 已落地切片 6（P0 收尾 + P1 协议对齐）：**P0 全部完成**——释放 owner 等待运行清理（`ActiveRun.done` 完成信号 + `wait_run_done` 限时 5s，多线程运行时阻塞等待、current-thread 安全降级）。P1 协议项：未知 `/api/v1` 路由**先鉴权**（无 token→401，再 404 信封）；请求体 4MiB 上限对 **chunked**（无 Content-Length）也返回 413 信封（按限额缓冲）；template-match 支持 `includeRoiPng`→`roiPng`（真实 OpenCV 实测）。
> - 仍待补：DTO/SSE/WS 逐字 golden 对齐（字段/null 省略/事件顺序/WS 关闭原因等系统性核对，需 .NET fixture）、template-match 的 `route`（Maa 特有，原生无对应）、音频识别/告警发送（P2）；Windows 绿色包由用户在 Windows + SDK 环境自测。

1. **MCP 是否在替换范围**：.NET serve 支持同端口 `/mcp` 且默认不鉴权；Rust 已选择延后。若前端/agent 依赖 MCP，必须排 P2 实现；若不依赖，至少保留 CLI 选项兼容并写入验收例外。**（已决：延后＋选项兼容）**
2. **Python 是否在替换范围**：.NET serve 可通过 `--python-dll` 运行 `.py`；Rust 当前没有 Python 嵌入。产品若不需要，需明确 `runs` 的 `.py` 返回 `unsupported`/明确错误，而不是无响应。**（已决：延后＋选项兼容）**
3. **Maa OCR/label 兼容**：Rust 已按决策 D 去 Maa，`labels` 和 OCR profile 不可能与 .NET 完全一致；需要决定是“保留差异但接口兼容（识别行为不同）”还是“重新实现兼容层”。**（已决：接口兼容＋Rust 原生识别）**
4. **旧 `/api/*` 与 WebRTC 的保留策略**：建议保留为 Rust 扩展（不与 v1 冲突），但需要文档标注、鉴权/同源边界与测试；不要把它们当成 v1 等价物。
5. **帮助文本/版本输出是否要逐字一致**：clap 与 System.CommandLine 的帮助不同。若只要求脚本可观察行为，按 §7.3 的 golden 验收；若要求逐字符，需为 `--help` 自定义 renderer 或接受额外维护成本。

## 9. 相关源码索引

**目标（.NET）**

- 路由与调度：[ApiHost.cs](../../../src/EasyCon.Server/ApiHost.cs)
- 鉴权/owner 规则：[ApiAuthGate.cs](../../../src/EasyCon.Server/ApiAuthGate.cs)
- 路由常量/错误码：[ApiRoutes.cs](../../../src/EasyCon.Protocol/ApiRoutes.cs)
- DTO：[Dtos.cs](../../../src/EasyCon.Protocol/Dtos.cs)
- 运行/资源/租约组合根：[ServerRuntime.cs](../../../src/EasyCon.Server/ServerRuntime.cs)
- CLI `serve` 选项与启动文案：[ServeCommand.cs](../../../src/EasyCon2.CLI/ServeCommand.cs)
- CLI 全局命令：[Program.cs](../../../src/EasyCon2.CLI/Program.cs)

**当前（Rust）**

- 租约核心：[lease.rs](../../web-host/src/lease.rs)
- 已实现 v1：[v1.rs](../../web-host/src/v1.rs)
- serve 装配/旧路由：[flow.rs](../../web-host/src/flow.rs)
- HTTP/WebRTC 扩展：[lib.rs](../../web-host/src/lib.rs)、[webrtc.rs](../../web-host/src/webrtc.rs)
- serve CLI/选项：[serve.rs](../../cli/src/commands/serve.rs)、[cli.rs](../../cli/src/cli.rs)
- CLI 框架/命令分发：[framework.rs](../../cli/src/framework.rs)、[commands/mod.rs](../../cli/src/commands/mod.rs)
- 与本次对照相关的命令实现：[run.rs](../../cli/src/commands/run.rs)、[compile.rs](../../cli/src/commands/compile.rs)、[format.rs](../../cli/src/commands/format.rs)、[port.rs](../../cli/src/commands/port.rs)、[labels.rs](../../cli/src/commands/labels.rs)、[init.rs](../../cli/src/commands/init.rs)

**配套设计**

- [serve-owner-lease-design.md](serve-owner-lease-design.md)：租约核心/HTTP 契约/owner 资源域目标模型
- [rust-ezcon-design.md](rust-ezcon-design.md)：NEXTGEN 总体设计（部分旧章节已过时，以本文和租约设计为准）

## 10. 真实模型验证（可复现）

`recognize` 的 OCR/模板匹配已对接真实原生能力，并用真实模型 + 生成测试图验证通过。
验证测试为 `#[ignore]`（`web-host/src/v1.rs` 的 `real_vision` 模块），需原生环境后以 `--ignored` 运行。

**OCR（真实 tesseract 模型）**

1. 可信模型经代理下载（官方 `tesseract-ocr/tessdata_fast`）：
   ```bash
   mkdir -p nextgen/target/tessdata
   curl -L --fail -o nextgen/target/tessdata/eng.traineddata \
     "https://gh-proxy.com/https://github.com/tesseract-ocr/tessdata_fast/raw/main/eng.traineddata"
   ```
2. 原生库：`brew install tesseract`（提供 `libtesseract.5.dylib`，Tesseract 5 C ABI）。
3. 生成测试图（ImageMagick）：
   ```bash
   magick -size 420x110 xc:white -fill black -pointsize 52 \
     -font /System/Library/Fonts/Supplemental/Arial.ttf -annotate +25+75 "EasyCon 456" ocr-gen.png
   ```
4. 运行（fixture `hello.png`→`HELLO123`；或生成图 + 期望文本）：
   ```bash
   EASYCON_TESSERACT_LIBRARY=/opt/homebrew/lib/libtesseract.dylib \
   EASYCON_TESSDATA=$PWD/nextgen/target/tessdata \
   EASYCON_TEST_OCR_IMAGE=$PWD/ocr-gen.png EASYCON_TEST_OCR_TEXT="EasyCon 456" \
   cargo test --manifest-path nextgen/Cargo.toml -p easycon-web --lib real_ocr -- --ignored
   ```

**模板匹配（真实 OpenCV）**

1. 构建 ABI-v1 bridge（源码与脚本在 [opencv-runtime/bridge](../../opencv-runtime/bridge/build.sh)，需 OpenCV ≥ 5）：
   ```bash
   brew install opencv
   nextgen/opencv-runtime/bridge/build.sh   # 产出 libeasycon_opencv.dylib
   ```
2. 运行（测试程序化生成 30×30 模板嵌入 160×120 场景 @(50,40)，断言精确 box 与高分）：
   ```bash
   EASYCON_OPENCV_DIR=$PWD/nextgen/opencv-runtime/bridge/out \
   cargo test --manifest-path nextgen/Cargo.toml -p easycon-web --lib real_template -- --ignored
   ```

**已验证结果（2027-01-02，macOS arm64 / OpenCV 5.1.0 / Tesseract 5）**：OCR fixture 识别
`HELLO123`、生成图识别 `EasyCon 456`；模板匹配返回 `box=[50,40,30,30]`、`match>0.9`。
未配置原生环境时，`recognize` 诚实返回 422 `capability-missing`（常规测试覆盖该降级路径）。

## 11. 绿色便携包分发（不依赖系统级，含 Windows）

原生运行时（OpenCV ≥ 5 bridge + OpenCV 库 + Tesseract 5 库 + tessdata 模型）随程序分发，
目标机器**无需安装 Homebrew / 系统 OpenCV / Tesseract**。

**目录约定**（`<rid>` 与 `easycon_sense::vision` 一致：`osx-arm64`/`osx-x64`/`win-x64`/`linux-x64`…）：

```text
<exe_dir>/native/<rid>/
  libeasycon_opencv.dylib | easycon_opencv.dll | libeasycon_opencv.so   # ABI bridge
  libopencv_* / opencv_*                                                # OpenCV >= 5
  libtesseract.dylib | tesseract5.dll | libtesseract.so                 # Tesseract 5
  tessdata/eng.traineddata ...                                          # 可信模型
```

**解析顺序**：OpenCV 走 `EASYCON_OPENCV_DIR` → exe 旁 `native/<rid>/` → 工作区资产；
Tesseract 走 `EASYCON_TESSERACT_LIBRARY`/`EASYCON_TESSDATA` → `EASYCON_NATIVE_DIR`/exe 旁
`native/<rid>/`（[native.rs](../../web-host/src/native.rs)）。把整个目录放到 exe 旁即自动生效，无需 env。

**macOS 打包**（[package-green-macos.sh](../../tools/package-green-macos.sh)）：
构建 bridge（rpath `@loader_path`）→ 递归收集 OpenCV/Tesseract dylib 及传递依赖（含 `@rpath/` 引用解析）
→ 重写 install_name 为 `@loader_path` → **ad-hoc 重签名**（arm64 上 `install_name_tool` 会使签名失效，
不重签名加载会被内核 SIGKILL）→ 拷贝 tessdata。产物全部为 `@loader_path`/系统库引用，脱离 `/opt/homebrew`。

**Windows 打包**（[package-green-windows.ps1](../../tools/package-green-windows.ps1)，需 VS 开发者环境 + OpenCV/Tesseract SDK）：
CMake/MSVC 构建 `easycon_opencv.dll` → 收集 OpenCV/Tesseract DLL（Windows 按 exe 旁目录解析 DLL，
`LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR`，无需重写）→ 拷贝 tessdata。bridge 源码跨平台
（[CMakeLists.txt](../../opencv-runtime/bridge/CMakeLists.txt)），`opencv-runtime` 的 Windows 加载分支已就绪。

**验证**：macOS 绿色包（35 个 dylib，无系统引用）以 `EASYCON_NATIVE_DIR`/`EASYCON_OPENCV_DIR` 指向打包目录、
**不设任何系统库 env** 实测：OCR 生成图识别 `EasyCon 456`、模板匹配返回 `box=[50,40,30,30]`，均通过。
Windows 绿色包脚本已就绪，需在 Windows + SDK 环境实跑签收。
