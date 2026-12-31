# Rust ezcon 重写 — 进度总结与交接

> 本文档是 `ng` 分支 `nextgen/` Rust 项目重写 ezcon CLI 的进度快照与交接指南。
> 设计主文档：`nextgen/docs/design/rust-ezcon-design.md`（§1-§9 完整设计 + §6.1 逐里程碑验证记录）。
> 工作目录：`.agents/worktrees/ng`（git worktree，分支 `ng`）。Rust 工具链 1.96.0，workspace `rust-version 1.88`。

---

## 1. 总体目标与硬约束

用 `nextgen/` 的 Rust 项目**重新实现 ezcon CLI 全部功能**，接口行为完全对齐 .NET（`src/EasyCon2.CLI`）。
- **子命令全实现**（调试部分除外），重点 `serve`/`run`/`mcp`。
- **采集卡预览**：Rust 额外支持 **WebRTC** 方案（MJPEG/frame 保留共存）。
- **不依赖 Maa**：设计基于 **IR 原语**的工作台架构 + 任务流架构。
- 无法完全对齐处**询问用户决定**并附对照（已多次执行，见 §3 决策）。

## 2. 里程碑进度

| 里程碑 | 状态 | 内容 | 测试 |
|---|---|---|---|
| **M0 架构地基** | ✅ | CLI 骨架（clap4 bin `ezcon`，横幅/版本/退出码/dispatch，`cli/src/framework.rs`）+ 工作台装配 | framework 8 |
| **M1 run** | ✅ | ecs-run 注入缝（`HostEffects`+`run_with_host`）+ `Requirements` 静态分析 + `LabelCatalog` + live/mock `PadEffects` 桥 | run 7 |
| **M2 compile/labels/port/video/format** | ✅ | compile（ECL2）+ labels 原生 convert + port 有效串口过滤 + video 枚举 + format 格式化 | compile 6 / port / video 2 / format ecs 21+cli 9 / labels 6 |
| **M3 serve** | ✅（v1 部分占位） | 14 端点对齐 + IR 任务流（纯 IR + post-hoc 事件）+ MJPEG/frame 预览 + owner 租约层与 `/api/v1` 全路由面（`LeaseTable<RuntimeHooks>`、owner 资源域；租约核心 9 + v1 8 测试） | v1 定向 8 / lease 9；全量 lib 有视频枚举慢用例 |
| **M4 WebRTC 预览** | ✅ | str0m 0.26 + openh264 0.9，WHIP 式 offer/answer + 浏览器播放器 | web-host 35（+2 握手） |
| **M5 mcp** | ⏸ 暂缓 | 用户决议 E：整个 MCP 本次不做 | — |
| **M6 init/lsp** | init ✅ / lsp **暂缓** | init 脚手架（dev `1d742f2` 移植）✅；lsp 用户决定不做（m02976），子代理产物已回滚 | init 5 |
| **M7 flow（agent/skills 暂缓）** | **本次不做** | flow CLI 用户决定不做（m02970）；agent/skills 按 E 延后 | — |

**2026-12-31 状态**：`easycon-web` v1 定向测试 8 passed、lease 9 passed；`v1` 路由面已接通，
但 `eval`（占位 200）、`recognize`（仅 crop）、音频识别（422 capability-missing）、
release 等待清理、`--exit-when-idle` 等仍未完成，详见 `serve-parity-gap.md`。全量 web-host lib
测试在本机会阻塞在 `easycon_sense::video::devices()`（`flow::tests::video_connect_bad_index_is_400`、
`flow::tests::video_info_starts_disconnected`），不要把它们当成接口回归。

## 3. 关键决策（用户已批准，附对照）

| 决策 | 选择 | 理由 / 对照 |
|---|---|---|
| **A 执行模型** | ECS 解释器 only（不做 MCU 执行） | .NET run 有 MCU 烧录路径；Rust 仅桌面解释器。compile 仍产 ECL2 供 MCU。 |
| **A2 任务流内核** | **纯 IR**（无 .NET 兼容别名层、无 flow.json 翻译） | .NET flow 是 exec 边节点图（13 节点），Rust IR 是组合子树（18 原语）。用户选纯 IR：`/api/nodes` 返 IR 原语目录，`/api/flow/run` 只收 IR Document，`/api/node/run` 用 IR 原语名。**偏差**：节点词汇/图格式与 .NET 不同（A2 必然）。 |
| **B 运行事件** | **post-hoc**（不改引擎） | IR 引擎 trace 仅结束时返回，无 live sink。用户选 post-hoc：running 时 events 空，完成后一次性转 trace。慢感知 `reused` 恒 0、无 `nodeReuse`。看门狗 maxSteps→`limits.iterations`、timeoutSec→host Timeout。 |
| **E MCP/agent** | MCP 暂缓、agent/skills 延后 | 本次不做 MCP（M5）；agent/skills 按 E 延后（§9）。 |
| **H1 WebRTC 栈** | str0m 0.26 + openh264 0.9 | str0m ice-lite + host 候选（ring-fec + aws-lc-rs DTLS）；openh264 `source` feature（Cisco 预编译，RGB→I420）。WHIP 式 `POST /api/webrtc/offer`（text/plain SDP→answer，无 WS）。 |
| **format 策略** | whitespace + 关键字大写（**不做规范化重写**） | 用户 m01518/m01550/m01688 改向：只归一缩进（每层 4 空格）+ 关键字 token 转大写，其余逐行 verbatim（表达式空格/调用形式/标识符大小写/**全部注释**保留）。`not` 一元需空格（`not $x`）。 |
| **port 过滤** | sysfs 有效串口过滤（用户 m01478） | `PortInfo.valid:bool`；Linux 读 sysfs `of_node`/`firmware_node`/usb 祖先/`type!=0` 判真实可用，过滤 phantom `/dev/ttyS*` 空槽。默认只列 valid，`--all` 列全部。参考 serial_enumerator + Portcall。 |

## 4. 架构要点（IR 原语工作台）

- **工作台装配**：`easycon-workbench`（`ResourceRegistry`/`ResourceLease`/`RunControl`）。资源租约 RAII 清理。
- **IR 引擎**（`nextgen/src/ir/`，crate `easycon-sense`）：`Document{ir_version,entry,definitions}` 组合子树（Seq/Choose/Par/Retry/Timeout/LoopUntil/Fallback/Catch/SubflowCall/Pipe/Bind/Eval/Primitive）。`execute_controlled(bindings,params,&RunControl)` → `Execution{outcome,trace,cleanup}`。**单线程 !Send**，每 run 需专用 current-thread tokio runtime（`project.rs:245` 模式）。
- **18 IR 原语**（`primitives/catalog.rs`）：capture/read_audio/region_statistics/image_difference/match_template/ocr/audio_rms/pad_press/pad_release/pad_set_hat/pad_set_stick/pad_center_stick/pad_apply_report/pad_reset/type_text/sleep/clock_now/log。
- **ecs-run 注入缝**：`HostEffects` trait + `Host::with_effects` + `exec_project`，让 CLI 注入 live/mock pad + capture，不改解释器内核。`Requirements` 静态分析（needs_capture/needs_pad）决定装配哪些资源。
- **web-host**（`nextgen/web-host/`）：`FlowState`（IR run 注册表 + post-hoc trace 转换 + `LeaseTable<RuntimeHooks>`/`Arc<V1Runtime>`）。旧 `/api/*` 保持 legacy；新增 `/api/v1` 全路由面（health/leases/snapshot/events/options/MCU/capture/recognize/eval/runs/pad/alerts/audio/shutdown，Bearer + owner 隔离）。
- **采集栈**：`ccap`（设备 id 名字作用域、非稳定硬件 id → 恒 `temporary=true`）。`hardware.rs` `preview_rgb`/`PreviewFrame`/`encode_jpeg`（MJPEG + WebRTC 同源 RGB）。

## 5. 关键文件地图

| 路径 | 职责 |
|---|---|
| `nextgen/cli/src/framework.rs` | 横幅/版本/退出码/`banner_suppressed`（format/lsp/--mcp/labels/maa/init 抑制） |
| `nextgen/cli/src/commands/{run,compile,port,video,format,labels,serve,init}.rs` | 各子命令 |
| `nextgen/cli/src/cli.rs` | clap 定义（`LspArgs.tcp` 待子代理改 `Option<String>`） |
| `nextgen/ecs-run/src/{requirements.rs,host.rs,lib.rs}` | 注入缝 + 静态分析 |
| `nextgen/ecs/src/format.rs` | `format_source(source,tokens)` whitespace+大写 |
| `nextgen/src/ir/{engine.rs,value.rs,cancellation.rs,expr.rs}` | IR 引擎（crate easycon-sense，**源码在 nextgen/src/ 非 crates/**） |
| `nextgen/src/{project.rs,run.rs,primitives/catalog.rs,vision/worker.rs}` | run 装配 / RunBindings / 原语目录 / native worker |
| `nextgen/web-host/src/{lib.rs,flow.rs,lease.rs,v1.rs,v1_api.rs,v1_runtime.rs,v1_runtime_services.rs,ir_flow.rs,webrtc.rs,hardware.rs}` | serve 路由 / owner 租约表与完整 `/api/v1`（handler、owner 运行时/服务域）/ IR flow / WebRTC / 预览 |
| `nextgen/device/src/transport.rs` | `PortInfo.valid` + `platform_port_valid` |
| `nextgen/lsp/`（已删除，lsp 暂缓） | 原 `easycon-lsp` crate 产物已回滚；规格见设计 §3.7 |
| `nextgen/docs/design/rust-ezcon-design.md` | 设计主文档（§6.1 进度） |
| `nextgen/docs/design/serve-owner-lease-design.md` | `serve` owner 租约：Rust 租约核心、HTTP 契约、装配与后续 owner 资源域迁移 |
| `nextgen/docs/design/serve-parity-gap.md` | 当前 Rust `ezcon`/`serve` 与 .NET `ezcon serve` 的接口差异、CLI 差异与无感替换补齐路线 |

## 6. 交接：剩余工作（均按用户指示暂缓）

### 6.1 M6 lsp — 暂缓（用户 m02976，已回滚）
用户决定不做 lsp。子代理 `lsp-impl` 已停止，其部分产物**已全部回滚**，workspace 恢复绿：
- 删除整个 `nextgen/lsp/` crate。
- 还原 workspace `Cargo.toml` `members`（移除 `"lsp"`）、`cli/Cargo.toml`（移除 `easycon-lsp` 依赖）。
- 还原 `cli/src/commands/mod.rs`：移除 `pub mod lsp;`，dispatch 恢复 `Command::Lsp(_) => pending("lsp","M6")`。
- 还原 `cli/src/cli.rs`：`LspArgs.tcp` 恢复 `Option<u16>`。
- `lsp` 现为待实现里程碑命令（印「命令 'lsp' 尚未实现（里程碑 M6）。」exit1，抑制横幅）。
- `cli/tests/cli.rs` 的 `unimplemented_command_reports_milestone` 用 `lsp` 作待实现样例（仍有效）。
- **若将来重启 lsp**：设计 §3.7 规格仍在（tower-lsp，4 处理器 completion/hover/definition/documentSymbol + textDocument 同步 + stdio/tcp，serverInfo `ecs-lsp 0.1.0`，`[host:]port` host 默认 127.0.0.1 端口 1-65535，错误消息「--stdio 和 --tcp 不能同时指定」/「无效的端口号'{portStr}'，范围 1-65535」）。

### 6.2 M7 flow CLI — 本次不做（用户 m02970）
flow 子命令（IR Document，watchdog/退出码）本次不做。设计 §3.6 / §7 规格保留备将来。agent/skills 按 E 延后。

### 6.3 暂缓项（用户决议 E）
- M5 mcp（整个 MCP 本次不做）。
- agent/skills（§9 延后）。

> **当前收尾状态**：M0–M4 + M6 init 完成；`easycon-web` v1/lease 定向测试绿。`serve` 的 `/api/v1`
> 仍有占位能力与生命周期缺口（见 `serve-parity-gap.md`），全量 web-host lib 有本机视频枚举卡顿，不能宣称全绿。
> 待实现命令：`lsp`（M6）、`flow`（M7）、`agent`（E 延后）——均印「尚未实现」exit1。

## 7. 验证命令

```bash
cd nextgen
cargo build                          # 全 workspace
cargo test -p easycon-cli            # cli ~54 测试
cargo test -p easycon-web --lib v1::tests        # /api/v1 + owner 定向 8 测试
cargo test -p easycon-web --lib lease::tests     # 租约核心 9 测试
cargo test -p easycon-web --lib flow::tests::video_connect_bad_index_is_400  # 本机可能阻塞（视频枚举）
cargo test -p easycon-web --lib flow::tests::video_info_starts_disconnected    # 同上
cargo test -p easycon-ecs            # format 21 测试
cargo test                           # 全 workspace 绿
# init 烟测
cargo run -p easycon-cli -- init /tmp/proj          # exit0 布局
cargo run -p easycon-cli -- init /tmp/proj          # 冲突 exit1
cargo run -p easycon-cli -- init /tmp/proj --force  # 覆盖 exit0
# serve 烟测（14 端点）
cargo run -p easycon-cli -- serve --port 19391
```

## 8. 注意事项 / 已知偏差

- **A2 纯 IR 必然偏差**：serve 的 nodes/flow/node.run 节点词汇=IR 原语（非 .NET 13 节点），图格式=IR Document（非 flow.json），事件 post-hoc（非实时），无慢感知复用。设备/options/health 端点仍逐字对齐。
- **`/api/v1` 占位与缺口**：`eval` 返回 200 `{ok:false,text:"Rust 服务端尚未实现 ECS 片段求值"}`；`recognize` 仅 crop 可用；音频模板识别 422 `capability-missing`；释放 owner 不等待 run 清理，`--exit-when-idle`/`GET /`/4MB 限制/统一 404 fallback 未接线；见 `serve-parity-gap.md`。
- **compile ECL2 偏差**：`--no-strip` 接受但无操作（ECL2 无调试段）；成功消息省略 stripDebug 段；JSON 键序 serde 字典序（.NET 插入序，语义无关）。
- **video 身份偏差**：ccap id 名字作用域 → 恒 `temporary=true`，非 .NET 稳定硬件 id 方案。
- **Value 无 serde**：IR `Value` JSON lowering 手写（Frame/Image→base64 PNG，Record→object，Option→null|value）。
- **Type serde**：adjacently tagged `tag="type" content="of"` snake_case（Unit→`{"type":"unit"}`）。
- **app_dir** = exe 目录（对齐 .NET `BaseDirectory`），`PathBuf::join` 处理绝对路径。
- **横幅抑制**：format/lsp/--mcp/labels/maa/**init** 抑制（.NET `Program.cs:667`）；run/port/video/serve/--help/--version 印横幅。
