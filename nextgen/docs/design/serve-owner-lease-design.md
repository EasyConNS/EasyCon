# easycon serve — Rust 接口租约设计

> 状态：**租约层与 owner 资源域已落地，完整 `/api/v1` 路由已接通（部分能力仍为占位）**（2026-12-31）。本文记录 NEXTGEN Rust 项目对现有
> `easycon serve` owner 租约设计的同步：参考 .NET `LeaseTable` / `ApiAuthGate` /
> `OwnerLeaseArchitecture.md` 的**架构与数据对象契约**，但类型、并发边界和装配方式
> 按 Rust 习惯重新设计，不逐行移植 C# 代码。
> 当前与 .NET `serve` 的完整接口差异和补齐优先级见 [serve-parity-gap.md](serve-parity-gap.md)。

## 1. 目标与范围

- 一个前端（工作台 GUI）实例持有一份**内存 owner 租约**；服务端由租约 id 推导
  请求者身份，而不是让客户端传任意 `ownerId` 参数。
- 租约默认 30 分钟无活动过期，可由 `serve --owner-ttl` 调整；不落盘，服务端重启
  后全部失效。
- 租约释放/过期时，宿主必须能回收**仅属于该 owner** 的资源；最后一个 owner
  退出后，服务端进入“不再签发租约”的关闭门。
- 兼容现有 Rust `serve` 的旧 `/api/*` Flow/IR 路由：旧路由不动；`/api/v1` 在原有
  health/leases 基础上补齐 snapshot、SSE、设备、采集、识别、run、pad、告警、音频与
  shutdown 路由。

**当前已实现**：`OwnerId` / `LeasePolicy` / `LeaseHooks` / `LeaseTable` 核心；
`V1Runtime` + `OwnerScope` per-owner 资源域；`LeaseTable<RuntimeHooks>` 装配；
`/api/v1` 完整路由面（其中 `recognize` 仅 crop 可用、`eval` 与音频识别为占位）；
Bearer 鉴权、`required_owner`/`optional_owner` 校验、周期清扫任务、`--owner-ttl`。

**尚未完成**：释放 owner 时等待运行清理完成（当前只取消）；
同端口 `/mcp`；DTO/SSE/WS 逐字对齐（含 chunked 超限信封）；OCR/模板匹配/
音频识别与 ECS eval 能力。详见 [serve-parity-gap.md](serve-parity-gap.md)。
（`--exit-when-idle`、`GET /` 状态页、4MB 请求限制与未知路由 fallback、`serviceVersion`
产品版本、`localhost`/IPv6 loopback 绑定与 Host 接受已于 2027-01-02 接入。）

## 2. 架构

```text
FlowState (Clone, Arc<FlowInner>)
├── ServerInfo: server_id / started_at
├── LeaseTable<H = RuntimeHooks>            ← 共享租约表（Clone 廉价）
│   └── Arc<TableInner<H>>
│       ├── LeasePolicy { ttl, sweep_interval }
│       ├── Clock: Fn() -> OffsetDateTime
│       ├── H: LeaseHooks
│       └── Mutex<State> { entries: BTreeMap<OwnerId, Entry>, closing, releasing }
├── v1: Arc<V1Runtime>                      ← owner 资源域 + 事件总线 + 音频/告警
│   └── owners: HashMap<OwnerId, Arc<OwnerScope>>
│       └── mcu / capture / pad / run / alertsStream
├── Hardware（旧 `/api/*` 的全局预览/设备与 IR 状态；与 v1 隔离）
```

设计原则：

1. **能力凭证**：`OwnerId` 是 `#[derive(Clone, PartialEq, Eq, Hash, Ord)]` 的
   新类型（`Arc<str>`），只能由表生成或从请求头解析；不是裸 `String` 到处传。
2. **泛型钩子而非事件订阅**：C# 的 `Created`/`Released`/`BecameIdle` 事件在 Rust 中
   改为 `LeaseHooks` trait 的默认方法，`LeaseTable<H>` 在编译期绑定宿主实现；
   没有监听器时用 `NoHooks`，不引入动态回调表。
3. **锁只护账本**：Entry 的增删改查在短临界区完成；所有钩子都在释放锁之后调用。
4. **失败隔离**：钩子 panic 用 `catch_unwind` 隔离，`releasing` 计数仍会归零，避免
   一次坏回调把关闭门永久卡住。
5. **运行时无关**：`LeaseTable` 不创建线程/定时器；清扫由宿主（`serve_flow`）的
   tokio 任务按 `policy.sweep_interval` 调用，纯同步测试可直接注入时钟。
6. **依赖克制**：不为生成 32 位十六进制 id 引入 UUID/PRNG crate；使用
   `SystemTime + pid + AtomicU64 + DefaultHasher` 生成进程内唯一 id。时间使用已有
   `time` crate 的 `OffsetDateTime` + RFC 3339 serde。

## 3. 数据对象

所有线上 JSON 为 camelCase；错误信封为 `{"error":{"code","message"}}`。

| Rust 类型 | 线上字段/形状 | 说明 |
|---|---|---|
| `OwnerId(Arc<str>)` | 字符串，`easycon-owner-<32hex>` | 生成值固定前缀；解析允许任意非空字符串用于查表（不伪造身份）。空白、非 UTF-8 头按缺失处理。 |
| `LeasePolicy` | 内部配置 | `ttl` 默认 30 分钟（零值回退默认）；`sweep_interval` 默认 30 秒。 |
| `Holdings` | 内部值 | `devices: Vec<String>`、`pad_sessions: Vec<String>`，由 `LeaseHooks::holdings` 提供。 |
| `LeaseView` | `ownerId, createdAt, lastSeenAt, ttlMs, heldDevices?, heldPadSessions?` | 时间 RFC 3339；`ttlMs` 为**剩余**毫秒（非负）；没有 hooks/持有信息时省略两个 `held*` 字段。 |
| `LeaseList` | `{"active": LeaseView[]}` | 按 `createdAt` 升序，id 作为次序 tie-break。 |
| `LeaseAcquireRequest` | `{"reuse": OwnerId?}` | 空 body/纯空白等价 `{}`；`reuse` 空白字符串反序列化失败。 |
| `AcquireError` | `Closing` / `Expired` | HTTP 分别映射 503 `not-connected`、409 `owner-expired`。 |

`Entry`（私有）保存 `owner / created_at / last_seen_at / expires_at`；过期判断统一用
`expires_at <= now`，`acquire`/`touch`/续租会把 `expires_at` 重置为 `now + ttl`。

## 4. 生命周期与并发契约

```text
POST /leases {}             POST /leases {reuse:id} / HTTP/WS 活动
      │                              │
      ▼                              ▼
 [Active lease] ──release/expire──▶ [released 回调] ──最后一个回收──▶ [idle 回调]
      │                              │
      │ try_begin_shutdown: entries 为空且 releasing == 0
      ▼
 [Closing]  ── acquire/reuse 返回 Closing；新请求不再签发
```

`LeaseTable<H>` 的公开操作（`web-host/src/lease.rs`）：

- `acquire(reuse: Option<&OwnerId>) -> Result<LeaseView, AcquireError>`
  - 先清扫过期项（会触发对应 `released` 回调）；
  - 无 `reuse`：生成新 id，插入 Entry，锁外调用 `created`；
  - 有 `reuse`：只续期已存在且未过期的 owner，否则 `Expired`；
  - 关闭门已关时先返回 `Closing`（与 `try_begin_shutdown` 共享同一把状态锁，
    因此“检查无租约 → closing”和“并发 acquire”不会同时成功）。
- `touch(&OwnerId) -> bool`：有效则更新 `last_seen_at`/`expires_at`；已过期则移除、
  触发 `released` 并返回 `false`。
- `release(&OwnerId) -> bool`：幂等；仅首次移除返回 `true` 并触发 `released`。
- `sweep_expired() -> usize`：批量移除全部过期项，逐个锁外通知，返回移除数量。
- `get` / `is_active` / `active`：先清扫再读（返回视图时 `holdings` 在锁外调用）。
- `try_begin_shutdown() -> bool`：只有 `!closing && entries.is_empty() && releasing == 0`
  时置 `closing = true`。

钩子与计数：

- `created(owner)`、`released(owner)`、`holdings(owner)`、`idle()` 全部为默认空实现；
  宿主只需实现 `released`。
- 每个 `release`/过期先 `releasing += count`，通知结束后 `releasing -= count`；
  归零且 `entries` 为空时调用一次 `idle()`。释放回调执行期间表不会被误判为空闲。
- `holdings` 返回 `None` 表示宿主不跟踪，DTO 省略字段；返回 `Some(Holdings)` 即使
  两个列表为空也会显式输出空数组。
- 钩子内再次调用 `LeaseTable` 的只读/写操作不会死锁（账本锁已释放）；钩子内自行调用
  `release` 等递归操作属于宿主实现责任，`releasing` 计数仍保持平衡。

## 5. HTTP 接口

所有 `/api/v1/*` 路由经过 `v1::router()` 内的 Bearer 中间件；旧 `/api/*` 仍只走
loopback 同源防护（`local_only`），不要求 Bearer。

鉴权：

```http
Authorization: Bearer easycon-token-test
```

token 与 .NET `ApiAuth.DefaultToken` 保持一致，仅本地联调用途；Bearer scheme
大小写不敏感，前后空白会被裁剪，token 为空或 scheme 不匹配均 401。

| 方法 | 路径 | 鉴权 / owner | 成功响应 | 主要错误 |
|---|---|---|---|---|
| GET | `/api/v1/health` | Bearer；无 owner | `HealthResponse`：`ok/service/serviceVersion/apiVersion/serverId/startedAt/supportsOwner:true` | 401 `unauthorized` |
| GET | `/api/v1/leases` | Bearer；无 owner | `LeaseList` | 401 `unauthorized` |
| POST | `/api/v1/leases` | Bearer；body `{reuse?}` | 200 `LeaseView` | 400 `invalid-request`；409 `owner-expired`；503 `not-connected` |
| DELETE | `/api/v1/leases/current` | Bearer + `X-EasyCon-Owner` | 200 `{"ok":true}` | 409 `owner-missing` / `owner-expired`；401 `unauthorized` |

其余 `/api/v1` 路由及逐项实现状态见 [serve-parity-gap.md](serve-parity-gap.md) §2：
所有路由共用 Bearer 中间件；owner 必选路由统一走 `required_owner`，可选路由走
`optional_owner`（带有效 owner 时 `touch`）。

错误码表（`/api/v1` 统一使用错误信封，区别于旧 `/api/*` 的 `{error:"..."}`）：

| HTTP | code | message |
|---|---|---|
| 401 | `unauthorized` | `缺少或无效的鉴权头`（并带 `WWW-Authenticate: Bearer`） |
| 400 | `invalid-request` | `请求 JSON 无效` |
| 409 | `owner-missing` | `缺少 X-EasyCon-Owner 请求头，请先获取 owner 租约` |
| 409 | `owner-expired` | `owner 租约不存在或已过期，请重新获取租约`（删除当前租约）；`指定的 owner 租约不存在或已过期`（POST reuse） |
| 503 | `not-connected` | `后台服务正在退出，请重新连接` |

owner 提取规则：`X-EasyCon-Owner` 缺失、非 UTF-8 或 trim 后为空 → `owner-missing`；
找不到/已过期 → `owner-expired`。`GET/POST /api/v1/leases` 不消费 owner 头；
DELETE 必须先 `is_active` 再 `release`。

## 6. Rust 模块与装配

| 文件 | 内容 |
|---|---|
| `nextgen/web-host/src/lease.rs` | 纯同步租约核心：`OwnerId`、`LeasePolicy`、`LeaseHooks`、`NoHooks`、`LeaseTable<H>`、DTO；9 个核心单测。 |
| `nextgen/web-host/src/v1.rs` | `/api/v1` 路由入口（委托 `v1_api`）、`API_TOKEN` 与 8 个 HTTP/协议测试。 |
| `nextgen/web-host/src/v1_api.rs` | 完整 `/api/v1` handler、Bearer 中间件、`required_owner`/`optional_owner`、错误信封、SSE、capture/pad/audio WS。 |
| `nextgen/web-host/src/v1_runtime.rs` | `V1Runtime`、`OwnerScope`、`RuntimeHooks`、事件总线、run/采集/音频/告警状态与主要操作。 |
| `nextgen/web-host/src/v1_runtime_services.rs` | `AudioRuntime`、`AlertsRuntime`、pad 变更等拆出的服务实现。 |
| `nextgen/web-host/src/flow.rs` | `FlowState` 持有 `LeaseTable<RuntimeHooks>` 与 `Arc<V1Runtime>`；`serve_router` 合并 v1 路由；旧的 `/api/*` 路由保持原样。 |
| `nextgen/web-host/src/lib.rs` | `serve_flow` 启动周期 `sweep_expired` 任务；退出时取消并 join，支持 Ctrl+C 或 `/api/v1/shutdown`，释放 owner 后关闭硬件。 |
| `nextgen/cli/src/cli.rs` | `ServeArgs.owner_ttl: Option<String>`。 |
| `nextgen/cli/src/commands/serve.rs` | `--owner-ttl` 解析（正分钟数或 `hh:mm:ss` / `d.hh:mm:ss`，支持小数秒）；用 `FlowState::with_lease_policy` 装配；启动横幅加入 v1 租约端点与鉴权提示。 |

`FlowState` 新增 API：

```rust
FlowState::new(hardware, app_dir)                 // 默认 LeasePolicy
FlowState::with_lease_policy(hardware, app_dir, policy)
FlowState::leases() -> &LeaseTable<RuntimeHooks>
FlowState::v1() -> &Arc<V1Runtime>
```

`serve_flow` 现已使用 `LeaseTable<RuntimeHooks>`；`RuntimeHooks` 持 `Weak<V1Runtime>`
避免 Arc 环。`released(owner)` 调用 `V1Runtime::release_owner`：移除并清理该 owner 的
`OwnerScope`（取消当前运行、断 MCU、停采集、清 pad 与告警流），同时 `holdings(owner)`
返回 `heldDevices`（`mcu`/`capture`）与 `heldPadSessions`。钩子仍在账本锁外执行。

```rust
pub struct RuntimeHooks { runtime: Weak<V1Runtime> }
impl LeaseHooks for RuntimeHooks {
    fn released(&self, owner: &OwnerId) { /* runtime.release_owner(owner) */ }
    fn holdings(&self, owner: &OwnerId) -> Option<Holdings> { /* mcu/capture/pad 快照 */ }
    fn idle(&self) { /* 唤醒 idle_exit；--exit-when-idle 由 serve_flow 据此退出 */ }
}
```

## 7. owner 资源域现状与剩余项

1. **已落地**：`OwnerScope { mcu, capture, pad, run, alerts_stream }` 放在
   `V1Runtime::owners`；`get_or_create_scope` 懒创建；`release_owner` 清理资源。
2. **已落地**：同一 owner 仅一个当前脚本（重复 409 `run-busy`）；物理 MCU/采集源被
   其他 owner 占用时 409 `device-busy`（details 带 `heldBy`）；mock MCU 每 owner 独立；
   全局音频不随租约回收。
3. **已落地端点**：`/api/v1/snapshot`、`/api/v1/events`、`/api/v1/runs*`、MCU、
   capture（含 raw WS）、pad（含 WS）、alerts 与 alerts stream、audio（含 PCM stream）、
   `/options`、`/recognize`（crop）、`/eval`、`shutdown`。`recognize` 的
   OCR/template-match、`eval`、`audio/recognize` 仍需实现能力，不是路由缺失。
4. **旧路由策略**：`/api/*`（Rust IR Flow/WebRTC/MJPEG）保留为 legacy 扩展，不接入
   owner 作用域；新客户端使用 `/api/v1`。
5. **剩余生命周期项**：`RuntimeHooks::released` 当前同步取消运行后即返回，不等待运行
   清理完成。`--exit-when-idle` 已接入：`serve_flow` 在启用时 spawn `idle_exit` 任务
   （首租约 30 秒未获得则退出、最后租约释放后 500ms 复查、`has_active_runs` 时延后），
   经 `request_shutdown` 触发优雅停机；`idle` 钩子负责唤醒。`POST /api/v1/shutdown`
   已使用 `try_begin_shutdown()` 原子门并在成功后触发 `serve_flow` 优雅停机。

## 8. 验证

```text
cd nextgen
cargo test -p easycon-web --offline --lib lease::    # 9 passed
cargo test -p easycon-web --offline --lib v1::       # 8 passed
cargo test -p easycon-web --offline --lib -- --skip flow::tests::video_connect_bad_index_is_400 --skip flow::tests::video_info_starts_disconnected
                                                      # 其余流测试；本机视频枚举用例慢/挂起，与租约改动无关
cargo test -p easycon-cli --offline                  # 全部通过
```

覆盖点：生成 id 形状、acquire/reuse/touch/release 幂等、TTL 剩余与过期清扫、
active 排序与 holdings、关闭门原子性、钩子 panic 后 releasing 归零、wire JSON
字段形状、Bearer 401、空 body、无效 JSON、缺少/未知 owner 头、过期租约、
closing 503、TTL 解析合法/非法值。
