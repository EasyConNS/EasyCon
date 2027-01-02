# Rust `ezcon` 重实现设计方案

> 基线：ng worktree HEAD `2c72ddd`。目标：用 `nextgen/` Rust workspace 重实现 .NET `ezcon`
> （`src/EasyCon2.CLI`）的全部非调试子命令，接口行为完全对齐；重点 `serve` / `run` / `mcp`；
> 采集卡预览额外支持 WebRTC；**不依赖 MAA**；以 **IR 原语**为底座构建「工作台 + 任务流」架构。
>
> 配套取证：`nextgen/docs/design/research-serve-http-spec.md`（serve/MCP/flow 逐字规格）。
> 本文所有 .NET 行为均来自实读源码（行号随文标注）；Rust 现状来自实读 `nextgen/` 源码。
> 凡「无法完全对齐」或「存在更优设计」处，均在 §7 决策点列出对照与选项。
> **用户已于 2026-12-29 拍板，结果见下方「决策结果」；§7 保留原始对照供追溯。**

---

## 决策结果（用户已拍板，2026-12-29）

| # | 决策 | 对设计的影响 |
|---|---|---|
| **A** | **A2：仅 IR，弃 flow.json/画布兼容** | 任务流 canonical=`*.ir.json`；`flow` CLI 执行 IR；serve flow 端点接受 IR；**`/api/nodes` 画布节点目录弃用**（或改为 IR 原语目录）；**不建 flow.json→IR 适配器**。serve 的 flow 相关端点因此与 .NET 偏离（设备/options/health 端点仍对齐）。 |
| **A-IR** | **serve IR 端点细化（m02010）：纯 IR 目录 + post-hoc 事件** | `/api/nodes` 返 IR 18 原语（套 .NET 响应外壳，layer/ports 合成）；`/api/flow/run` 只收 IR Document；`/api/node/run` 用 IR 原语名；`/api/flow/status` 事件 **post-hoc**（running 时空、结束后转 trace，不改引擎）；慢感知 `reused` 恒 0、无 `nodeReuse`；看门狗 `maxSteps`→`limits.iterations`、`timeoutSec`→host Timeout。**不建 .NET 节点别名层、不做 flow.json 翻译、不加引擎 live observer**。 |
| **B** | **暂缓：保留 ECL2**；稍后详细调研对比 ECX1/ECL2 再让用户继续决定，**最终只留一种格式** | compile 暂用 ECL2；ECX1 编码器待格式调研后定。见 §9 待办。 |
| **C** | **C1：改为 Rust 真实阶段 parse/optimize/interp** | run 编译计时报告反映 TreeWalk 真实管线，文案与 .NET 9 阶段 SSA 不同。 |
| **D** | **D3：完全删除 `--ocr-profile`/`--compatibility`** | run 去掉这两个选项；OCR 配置走 profiles/默认；评分默认沿用 .NET 默认 **LegacyCli(向上取整)** 行为。 |
| **E** | **暂缓：整个 MCP 功能先不做；agent/skills 延后** | **`--mcp` 命令本次不实现**；后续若做，基础工具**不含 flow**（用户指定）。agent/skills/LLM 延后。见 §9 待办。 |
| **F** | **F2：用 clap 惯用帮助/错误** | 帮助布局/解析错误文案用 clap 原生；**横幅/版本号/退出码仍对齐 .NET**。 |
| **G** | **G1 修订：init 产出 ECS 布局；不保留 alert/通知** | init=`main.ecs/lib/ImgLabel/models`；**run 不落 alert.json、无 QQ/Bark/PushPlus 推送**；ALERT 仅控制台 `[ALERT] {msg}`。 |
| **H** | **H1：str0m + openh264** | WebRTC 预览用 str0m sans-IO 信令 + openh264 H264 编码。 |

---

## 0. 范围与命令分类

.NET CLI 注册顺序（`src/EasyCon2.CLI/Program.cs:566-622`）：
`run, port, video, format, ir, modules, compile, lsp, agent, flow, maa, labels, serve`；
`--mcp` 是首参特判分支（`:625`），不是子命令。所有命令无别名。

| 命令 | 类别 | 本次范围 | 说明 |
|---|---|---|---|
| `run` | 生产 | ✅ 重点 | 运行 ECS 脚本（真机/mock） |
| `serve` | 生产 | ✅ 重点 | Flow HTTP 服务（画布/外部 agent 后端） |
| `--mcp` | 生产 | ⏸️ 暂缓 | stdio MCP server（**整个 MCP 本次不做**，E 决议） |
| `init` | 生产 | ✅ | 项目脚手架（**仅 dev 分支 `1d742f2`，ng HEAD 缺失，需移植**） |
| `port` | 生产 | ✅ | 串口枚举 `--list` |
| `video` | 生产 | ✅ | 采集设备枚举 `--list` |
| `format` | 生产 | ✅ | 脚本格式化（**非视频格式**） |
| `compile` | 生产 | ✅ | 编译导出 MCU 镜像 |
| `lsp` | 生产 | ✅ | ECS 语言服务端（stdio/tcp） |
| `agent` | 生产 | ✅ | 无头 AI Agent |
| `flow` | 生产 | ✅ | 执行编排图（PC） |
| `labels convert` | 开发/MAA | ⚠️ 待定 | IL→Maa 资源（MAA 专属，见 §5/§7-D） |
| `ir` | **调试** | ❌ 排除 | 打印 SSA IR |
| `modules` | **开发** | ❌ 排除 | 独立编译清单 |
| `maa doctor` | **开发/MAA** | ❌ 排除 | Maa 原生依赖自检 |
| `maa models install` | **开发/MAA** | ❌ 排除 | OCR 试点模型安装 |
| `py`/`pyi`/`initpy` | — | ❌ 不存在 | 全仓库 grep 无注册（AGENTS.md 提及但代码无） |

> 「调试部分除外」按上表执行：`ir`/`modules` 明确排除；`maa doctor`/`maa models install`/
> `labels convert` 既是开发工具又 MAA 专属，与「不依赖 MAA」冲突，默认排除（§7-D 确认）。

---

## 1. 总体架构：IR 原语工作台 + 任务流

### 1.1 设计原则

1. **单一能力底座**：ECS 脚本运行与 IR 任务流运行**共用同一套装配好的资源**（手柄/采集/视觉/OCR/控制台），
   杜绝 .NET 里 `MaaHostSession` + `ScriptHostAssembler` + `FlowServiceState` 三套并行宿主的重复。
2. **原语即词汇**：18 个 `PrimitiveId`（`nextgen/src/primitives/catalog.rs:110`）是唯一原子能力契约；
   上层（ECS Host、任务流节点、MCP 工具、HTTP 端点）都只消费原语，不各自直连原生库。
3. **装配器唯一**：对应 .NET「`CapabilitySet` 只能由 `ScriptHostAssembler` 构造」的铁律——
   Rust 侧资源租约/装配/ teardown 只由**工作台（Workbench）**负责，CLI/serve/mcp 只供「原料」。
4. **不依赖 MAA**：原生能力经 `opencv-runtime`（dlopen OpenCV5）/`tesseract-runtime`（dlopen Tesseract）/
   `ccap-rs`（采集）/`cpal`（音频）/`easycon-device`（串口 HID）直接装配（§5）。

### 1.2 分层图

```
┌─────────────────────────────────────────────────────────────────────┐
│ CLI 层  easycon-cli (bin ezcon, clap4)                                │
│   run serve mcp init port video format compile lsp agent flow labels  │
├─────────────────────────────────────────────────────────────────────┤
│ 服务层  easycon-web (axum)                                            │
│   HTTP /api/*  │  MCP (stdio + loopback /mcp)  │  WebRTC 预览(新增)    │
├─────────────────────────────────────────────────────────────────────┤
│ 任务流层  easycon-flow (新)                                           │
│   IR 组合子引擎(现 src/ir/engine)  │  canonical=*.ir.json(A2 弃画布)  │
│   FlowExecutor 等价：watchdog / timing / stop / slow-sensing          │
├─────────────────────────────────────────────────────────────────────┤
│ ECS 桥  ecs-run Host effects ──► 工作台原语                           │
│   PadSink / ConsoleSink / FrameProvider / VisionPort(EcsVision 现有)  │
├─────────────────────────────────────────────────────────────────────┤
│ 工作台  easycon-workbench (新)  ＝ .NET ScriptHostAssembler+CapabilitySet│
│   装配( profiles/config ) │ 租约(独占手柄/中立复位/worker shutdown)    │
│   RunBindings(IR) │ EcsHostBacking │ RunControl(start/stop/status)    │
├─────────────────────────────────────────────────────────────────────┤
│ 原语层  src/primitives (现)  18 PrimitiveId + ports + Call/Output     │
├─────────────────────────────────────────────────────────────────────┤
│ 原生运行时  opencv-runtime │ tesseract-runtime │ ccap-rs │ cpal │     │
│             easycon-device(串口/HID/三段回退) │ native_work(异步worker)│
└─────────────────────────────────────────────────────────────────────┘
```

### 1.3 工作台（Workbench）—— 新增 crate `easycon-workbench`

对应 .NET `ScriptHostAssembler` + `CapabilitySet` + `CapabilityLease` + `HostRunCoordinator`。

```rust
// 原料（宿主只提供这些，对应 .NET ScriptHostContext）
pub struct WorkbenchRequest {
    pub controller: Option<ControllerProfile>,   // Endpoint/Transport
    pub capture:    Option<CaptureProfile>,      // Source/Index/Backend/Normalization
    pub ocr:        OcrSelection,                // None|Tesseract{models}|PpOcr{model,dict}
    pub matcher:    MatcherSelection,            // OpenCv5{dir}
    pub console:    ConsoleEndpoint,             // stdout/stderr 适配器
    pub app_dir:    PathBuf,                     // = .NET BaseDirectory（非 cwd）
    pub labels:     LabelCatalog,                // 原生 *.il（无 MAA 转换）
}

pub struct Workbench { /* 私有：装配好的资源 + 租约 */ }

impl Workbench {
    /// 装配（不连接硬件也能校验）；对应 ScriptHostAssembler.Assemble
    pub fn assemble(req: WorkbenchRequest, parent: &CancellationToken)
        -> Result<WorkbenchLease, WorkbenchError>;
}

pub struct WorkbenchLease {
    /// IR 执行绑定（现 src/run.rs RunBindings 的装配来源）
    pub fn run_bindings(&mut self) -> RunBindings<'_>;
    /// ECS Host 后端（注入 ecs-run，见 §1.5）
    pub fn ecs_host_backing(&mut self) -> EcsHostBacking;
    /// 单帧/ROI 取像素（serve capture.frame / MCP get_frame）
    pub fn capture_frame(&self, roi: Option<Rect>) -> Result<Image, CaptureError>;
    /// 手柄实时控制（serve/MCP pad 工具）
    pub fn pad(&mut self) -> Option<&mut dyn Gamepad>;
    ///  teardown：独占手柄中立复位 + worker shutdown + 采集/串口断开
    pub fn finish(self) -> CleanupReport;
}
```

- **租约语义**对齐 .NET `CapabilityLease`：手柄独占、退出中立复位（`RunScope::finish` 已有）、
  OCR/matcher 异步 worker 显式 shutdown（`native_work::NativeWorker` 已有）。
- **RunControl**（start/stop/status + CancellationToken + run-reports）对应 .NET `HostRunCoordinator`；
  run-reports 落 `LocalApplicationData/EasyCon/run-reports/run-{id}.json`，保留最新 128 份。
- **装配器唯一**：`WorkbenchLease` 只能由 `Workbench::assemble` 产出（用类型/可见性约束，
  对应 .NET RepoContractTests 对 CapabilitySet 构造点的约束）。

### 1.4 任务流层 —— 新增 crate `easycon-flow`

- **canonical 格式 = IR**（`*.ir.json`，现 `src/ir`）：`Document::from_json` → `validate` →
  `execute_controlled(bindings, params, control)`。组合子引擎（`src/ir/engine/combinators.rs`）已实现。
- **FlowExecutor 等价**：在 IR 引擎外包一层 watchdog / 节点计时 / stop / slow-sensing
  （对应 `docs/Flow.md` 执行模型），产出与 .NET `FlowStatusResponse` 对齐的状态/事件/计时。
- **A2 已决：仅 IR，弃 flow.json/画布兼容**。不建 `FlowNodeCatalog`/`GET /api/nodes` 画布目录，
  不建 flow.json→IR 适配器。serve 的 flow 端点接受 IR（与 .NET flow.json 偏离，见 §3.2）。
- **单节点试跑**：`POST /api/node/run` → 直接调原语（`RunScope::execute(PrimitiveCall)`）。

### 1.5 ECS 桥 —— ecs-run 注入缝（run 落地的核心改造）

**现状阻塞**（实读 `nextgen/ecs-run/src/lib.rs:55-114`、`host.rs:15-126`）：
- `Host` 是**具体录制 struct**（镜像 .NET `EcsTestHost.cs`），`key/key_state/stick_*/wait/beep`
  只 push 事件字符串，**不驱动真实设备、不真正 sleep**。
- `run()`/`run_project()` 硬编码 `Host::new()`（`vision:None`），`interp::Interp` 私有，
  **无公开注入入口**。`Host.vision` 虽是 pub 字段，但外部拿不到可配置的 Host。

**最小改造（保持金标测试不变）**：

```rust
// host.rs 新增可选效果后端；None 时维持现有录制行为（测试零改动）
pub trait HostEffects: Send {
    fn wait(&mut self, ms: i32);                       // live: 真 sleep；mock: 记录
    fn key(&mut self, code: u32, dur: i32);            // live: 驱动手柄 press+release
    fn key_state(&mut self, code: u32, down: bool);
    fn stick_set(&mut self, stick: u32, x: u8, y: u8);
    fn stick_click(&mut self, stick: u32, x: u8, y: u8, dur: i32);
    fn amiibo(&mut self, index: u32);
    fn beep(&mut self, freq: i32, dur: i32);
    fn print(&mut self, line: String);
    fn alert(&mut self, msg: String);
    fn read_line(&mut self) -> String;                 // FREAD stdin
}

pub struct Host {
    /* 现有字段保留 */
    pub effects: Option<Box<dyn HostEffects>>,   // 新增：live 后端
    pub vision:  Option<Box<dyn VisionPort>>,    // 现有：视觉后端
}
// 每个方法：effects Some → 转发(并仍记录事件以保持 events 契约)；None → 仅记录(现状)

// lib.rs 新增公开入口（caller 预配置 host）
pub fn run_with_host(source: &str, name: &str, opts: &OptimizeOptions, host: Host) -> RunOutput;
pub fn run_project_with_host(main_path: &Path, opts: &OptimizeOptions, host: Host) -> RunOutput;
// run()/run_project() 保留为 mock 默认（effects=None, vision=None）
```

- **live 后端由工作台提供**：`EcsHostBacking`（§1.3）实现 `HostEffects`，把
  `key/stick` → `easycon_device::Gamepad`（`apply_report/press/release/set_stick`，30ms 节流），
  `wait` → 真 sleep，`print/alert/beep/read_line` → CLI 控制台适配器，
  `vision` → `EcsVision`（现 `src/ecs_vision.rs:83`，唯一生产 `VisionPort` impl）。
- **采集帧桥**：`EcsVision` 需要 `FrameProvider`（现仅 `StaticFrame`/`PngFileFrame`）。
  新增 `CaptureFrameProvider`（工作台 `VideoSession` 最新帧）——这是 §7 缺口之一。
- **确定性**：mock 路径（effects=None）行为逐字节不变，`corpus` 等 PC 对拍测试继续绿（原 `fuzz`/`c_vm` C VM 测试已随 C VM 迁出移除）。

> 此改造是**内部架构**，不改变用户可见行为；它让 ECS run 与 IR flow 共用工作台资源，
> 正是「基于 IR 原语的工作台架构任务流架构」的落点。是否采用此统一桥（vs 保持 ecs-run 独立
> 录制 + 另起 live 解释器）见 §7-B。

---

## 2. CLI 框架与全局行为对齐

Rust 用 clap4（现 4 个诊断 bin 已用）。统一为单 bin `ezcon`（新 crate `easycon-cli`）。

### 2.1 命令注册与横幅

- 注册顺序对齐 §0；`--mcp` 作首参特判（clap 里用 `args[0]=="--mcp"` 分支或隐藏子命令）。
- **横幅**（`Program.cs:25-52`）：仅当 `args[0]` ∈ {`format`,`lsp`,`--mcp`,`labels`,`maa`,`init`}
  时抑制；其余（含无参/`--help`/`--version`/解析错误）先向 **stdout** 打印 4 行：
  ```
  ------------------------------------------
  ----    EasyCon CLI Runner v0.0.1     ----
  ---- 仅供内部测试，不代表最终发布表现 ----
  ------------------------------------------
  ```
  版本号 `v0.0.1` 硬编码（与 `--version` 不一致，照搬）。
- 全局钩子：配置错误 → stderr `[配置] {msg}`；CoreLog → stderr。

### 2.2 帮助 / 解析错误 / 版本（System.CommandLine rc.1 字面量）

- `--version` → stdout `1.7.0-rc1`（`Directory.Build.props:7`），退出 0；与他参混用 →
  `{0} option cannot be combined with other arguments.` 退出 1。
- 无参数 → stderr 红 `Required command was not provided.` + 空行，stdout 帮助，退出 **1**。
- 未知命令 → `Unrecognized command or argument '{0}'.`；Levenshtein≤3 候选先 stdout
  `'{0}' was not matched. Did you mean one of the following?`；退出 1。
- 缺位置参 → `Required argument '{0}' missing for command: '{1}'.`；
  类型错 → `Cannot parse argument '{0}' for option '{1}' as expected type '{2}'.`。
- 帮助节标题：`Description:`/`Usage:`/`Arguments:`/`Options:`/`Commands:`；两栏按窗宽折行；
  默认值标 `default`、必填补 `(REQUIRED)`。Usage 用可执行文件名 `ezcon [command] [options]`。
- **未处理异常** → stderr 红 `Unhandled exception: ` + 详情，退出 1；OCE 静默退出 1。

> **F2 已决**：帮助布局/解析错误文案用 **clap 原生惯用**（不复刻 System.CommandLine 两栏折行/
> 候选提示/确切错误字符串）。上方 .NET 字面量仅作对照参考。**横幅/版本号/退出码仍对齐 .NET**
> （这些不属于 clap 帮助/错误层）。见顶部「决策结果」。

### 2.3 Ctrl+C / SIGTERM

- 对齐 .NET `ProcessTerminationHandler`：取消传给 action 的 token，**2s 宽限**；
  超时强制退出 **130(SIGINT)/143(SIGTERM)**。Rust 用 `tokio::signal` + `CancellationToken`
  + 2s `timeout` 包裹 teardown。
- `run` 自身 OCE → `脚本已终止` 退出 **130**（UserStop）；其它见 §3.1。

### 2.4 配置文件（`src/EasyCon.Core/Config/AppPaths.cs:5-22`）

- ConfigDir = `ApplicationData/easycon`（Linux `~/.config/easycon`，Win `%APPDATA%\easycon`）；
  DataDir = `LocalApplicationData/easycon`；创建失败回退 `$TEMP/easycon`。
- 文件：`config.json`/`alert.json`/`keymapping.json`/`models.json`/`mcp.json`/`skills/`。
- 读失败 → 备份 `{path}.corrupt-{yyyyMMdd-HHmmss}` + stderr `[配置] 配置解析失败，已备份到 {backup} 并改用默认配置: {ex.Message}`；写 = 原子 `.tmp`→rename。
- **run 副作用（.NET）**：AlertService 初始化时若 `alert.json` 缺失会写出默认 alert.json。
  **G 修订：Rust 不保留 alert/通知**——run 不落 alert.json、无推送；ALERT 仅控制台输出。run 不读 config.json/models.json。

### 2.5 输出双通道（`ConsoleOutAdapter.cs:7-137`）

- 脚本 PRINT/FWRITE → stdout 白色无时间戳（`newline:false` 拼接同行，状态机复刻）。
- Info=绿 / Log=白 / Warn=橙 / Error=红；`timestamp:true` 行首灰 `[HH:mm:ss.fff] `。
- ALERT → 橙 `[ALERT] {msg}` + AlertService 推送。
- ANSI 仅在 `!isatty(stdout)==false && NO_COLOR 未设` 时启用；重定向产物纯文本。
  色码：Reset/White `\x1b[0m`、Green `\x1b[32m`、Gray `\x1b[90m`、Red `\x1b[31m`、Orange `\x1b[38;5;208m`。
- Rust 用 `std::io::IsTerminal` + `NO_COLOR` env 复刻；Serilog 滚动日志 → `tracing-appender`
  或手写滚动（`{BaseDirectory}/logs/easycon-.log`，按天+10MB，模板对齐）。

---

## 3. 逐命令设计 + 对照表

### 3.1 `run`（重点）

**.NET 规格**（`Program.cs:56,65-335`）：

| 项 | 拼写 | 类型/默认 | 说明 |
|---|---|---|---|
| 位置参 | `file` | string 必填 | validator `!File.Exists`→`脚本文件不存在` |
| `--device`/`-d` | int | **0** | 采集卡序号；<0→`采集卡序号不能是负数` |
| `--videotype`/`-vt` | 枚举 | **ANY** | ANY/DSHOW/MSMF/V4L2/AVFOUNDATION/FFMPEG |
| `--port`/`-p` | string | **"COM22"** | `mock`=虚拟单片机 |
| `--verbose` | bool | false | 调试输出（串口流量） |
| `--profiles` | string? | — | JSON（controller_profile/capture_profile），显式 CLI 参只覆盖对应侧 |

> **D3 已决：删除 `--ocr-profile`/`--compatibility`**。OCR 配置走 profiles/默认；
> 评分默认沿用 .NET 默认 **LegacyCli（向上取整）**。

**执行流程（确切文案，stdout 除非注明）**：
1. profiles 加载+覆盖（仅显式给出的 CLI 参覆盖）；校验错误字面量见 cli-inventory §3.2。
2. 建 `{BaseDirectory}/logs/` Serilog 滚动。
3. `准备执行脚本...  环境信息=>采集设备：{vId}[{refs}]  单片机端口：{COM}`
4. `准备加载搜图标签...` / `标签（脚本）路径：{scriptBasePath}(ImgLabel所在目录)` /
   `已加载标签：{Selected.Count}/{TotalFiles}`（扫脚本目录+exe目录 ImgLabel 顶层 `*.IL`，
   Ordinal 排序先到胜出，shadow 警告 `同名标签由更早来源胜出: {path}`）。
5. `正在解析脚本...` → `engine.LoadFile(file, Interactive(标签名))`（UseDiskCache:false/
   UseProcessCache:true/Optimize:true）→ stdout 编译耗时报告（§3.1.1）。
   编译错误去重后 stderr `!!编译失败!!{msg}: 行{StartLine+1} 在({FileName})`，**退出 1**（早退不清理）。
6. 标签转换（仅引用 Img 标签）：`MaaLabelConverter.Build(...)` → **Rust 改为原生 *.il 加载，
   无转换步骤**（§5）；.NET 诊断 `标签 {Code}: {Label}: {Message}` 在 Rust 中消失（§7-D 对照）。
7. 设备连接（仅编译产物含 KeyAction）：mock→`使用虚拟单片机(Mock)模式`（不开串口，按键打印
   `[MOCK] …`）；真机→`准备连接单片机...`，`TryConnect` 失败→stderr `单片机连接失败！！` 退出 1，
   成功→`单片机连接成功.`。自动探查单句柄原地换速 Serial 921600→115200→9600→pokeldn 921600，每候选 300ms、最多 4 轮。
8. 采集源（仅 RequiresLiveCapture）：`准备打开采集源...`；失败→stderr `采集源打开失败！！` 退出 1；
   成功→`采集源已连接: {SourceId} ({Backend})`。无 profiles 且无来源→`采集配置没有可用来源；请显式选择，不会回退 0 号源`。
9. ~~AlertService 装配~~ **G 修订：去除**（无 alert.json/推送；ALERT 仅控制台 `[ALERT] {msg}`）。
10. `==>开始执行脚本：{file}\n`
11. 运行：`ScriptHostAssembler.Assemble(Pad/Console/Frame/Roi/Vision/OcrProfile/AppDir=BaseDirectory)`
    → `session.Run(token, capabilities)`。**Rust = 工作台装配 + ecs-run live Host（§1.5）**。
12. 成功→`脚本运行完成` 退出 **0**。

**停止/退出码**：Ctrl+C→`脚本已终止` 退出 **130**(UserStop)/1；
`ScriptException`→`!!运行出错!!{msg}{: 行{Address}}` 退出 **1**；
其它→stderr 空行+StackTrace+`!!意外错误!!{msg}` 退出 **2**。
**finally**（仅进入运行 try 后）：非 mock `NS.Disconnect()`（吞异常）；`Frames.Disconnect()`。
**G 修订：去除 alertService.FlushAsync 及通知超时文案**。**早退路径（编译/连接/采集失败）不做这些清理**。

**Mock 按键输出**（`MockGamePad.cs:3-45`）：`[MOCK] Button {key} CLICK {duration}ms`（并 Sleep）、
`[MOCK] Button {key} DOWN/UP`、`[MOCK] Stick {key} ({x},{y}) CLICK {duration}ms`、
`[MOCK] Stick {key} RESET`（x==128&&y==128）、`[MOCK] Stick {key} ({x},{y})`、
`[MOCK] Amiibo -> {index}`、`[MOCK] GamePad RESET`。

#### 3.1.1 编译耗时报告（`CompilationTiming.cs:28-68`，stdout）
```
===== 编译管线耗时分析 =====
  文件加载 (File.ReadAllText)                {ms,8:F2} ms  ({pct,5:F1}%) {█×(pct/2)}
  …（共9行：Lex+Parse/StdLib/Import/lib自动加载/声明收集/语义绑定/SSA生成/SSA优化）
  ----- SSA 优化子阶段 -----（可选）
  总计: {total:F2} ms
============================
```
行格式 `$"{prefix}{label,-40} {ms,8:F2} ms  ({pct,5:F1}%) {bar}"`。
> **C1 已决**：改为 Rust 真实阶段。上方为 .NET 原文（对照用）；Rust 实际输出
> **parse / optimize / interp** 三阶段（TreeWalk 无 SSA），行格式仍用
> `{label,-40} {ms,8:F2} ms  ({pct,5:F1}%) {bar}`，总计/分隔线样式保留。

**Rust 落地**：`easycon-cli run` → 解析 profiles → 工作台 assemble（controller/capture/ocr/labels）
→ ecs-run `run_project_with_host`（live HostEffects 驱动真机 / mock 录制）→ 退出码映射。
**D3 已决**：`--ocr-profile`/`--compatibility` 删除。评分默认沿用 .NET 默认 **LegacyCli（ceil）**，
在 `vision::TemplateMatch` confidence 取整处复刻；OCR 配置走 profiles/默认（§5）。

### 3.2 `serve`（重点）

> **2026-12-31 同步**：以下 .NET 规格是旧版基线；`easycon serve` 已新增 owner 租约设计。
> Rust 侧已落地可复用的 `LeaseTable<RuntimeHooks>`、按 owner 隔离的资源域与完整 `/api/v1`
> 路由面（health/leases/snapshot/events/options/MCU/capture/recognize/eval/runs/pad/alerts/audio/shutdown），
> 完整契约见 [serve-owner-lease-design.md](serve-owner-lease-design.md)。其中 OCR/template-match
> 识别与 `eval` 仍为明确的占位响应，资源释放也尚未等待运行清理完成；当前与 .NET `serve` 的
> 逐接口差异及无感替换补齐顺序见 [serve-parity-gap.md](serve-parity-gap.md)。旧 `/api/*` 路由仍按本节保留。

**.NET 规格**（`ServeCommand.cs:14-74`）：唯一选项 `--port`（int 默认 **19391**，无短名/无绑定地址选项）。
横幅照常。`new FlowServiceState()`（独立模式自建宿主，**启动不连设备**，OCR 默认 "none"）→
`FlowServiceHttp(state, port)`，`HttpListener` 前缀 `http://127.0.0.1:{port}/`（仅 loopback 无鉴权）。
**只起 HTTP，不起 MCP**。启动失败→stderr `错误: Flow 服务启动失败（端口 {port}）: {ex.Message}` 退出 1。
成功 stdout 逐行（14 端点清单，见 research-serve-http-spec.md §1.0）。优雅停机：Ctrl+C→state.Dispose
（取消运行 handle+同步等待+释放宿主/OCR）→http.DisposeAsync→退出 0；超 2s 宽限强制 130。

**14 个 HTTP 端点**（精确 JSON/错误文案见 research-serve-http-spec.md §1）：
`/api/health`、`/api/nodes`、`/api/options`(GET/POST)、`/api/device/video`(GET)、
`/api/device/video/connect|disconnect`(POST)、`/api/device/mcu`(GET)、
`/api/device/mcu/connect|disconnect`(POST)、`/api/flow/run|stop`(POST)、
`/api/flow/status`(GET)、`/api/node/run`(POST)。JSON camelCase；未知路由 404；异常 500 `{error}`。

**Rust 落地**：扩 `easycon-web`（现 axum 回环 + MJPEG + 设备 connect/disconnect + files + workflow）。
- 现有路由（`/api/state`/`/api/devices/{kind}`/`/api/connections/{kind}`/`/api/video/frame|stream`/
  `/api/files`/`/api/workflow`）是 **Rust 自有形状**，与 .NET 14 端点**不同**。
- **对齐策略**：新增 .NET 形状的 14 端点（`/api/health`/`/api/nodes`/`/api/options`/`/api/device/*`/
  `/api/flow/*`/`/api/node/run`），由工作台 + 任务流层 backing。现有 Rust 路由保留为扩展（或废弃，§7-A）。
- `local_only` 中间件（Host/Origin/sec-fetch-site 校验 + no-store/nosniff/CSP）已实现，复用。
- **预览**：.NET 无专用预览端点（取像素唯一通道 `POST /api/node/run type=capture.frame`→
  `outputs.image` Base64 PNG，客户端自轮询）。Rust 额外提供 MJPEG（现）+ **WebRTC（§4）** + frame 兜底。
- **ocrBackends**：.NET 代码 `["none","tesseract","ppocr","maa"]`；Rust 去 MAA →
  `["none","tesseract","ppocr"]`（D3）。
- **A2 偏离**：`/api/nodes`（画布节点目录）**弃用**；`/api/flow/run` 接受 **IR**（非 flow.json）；
  `/api/node/run` 映射 IR 原语试跑。`/api/health`/`/api/options`/`/api/device/*` 仍对齐 .NET。

**Owner 租约同步（2026-12-31 已落地）**

- **定位**：租约不是业务数据，而是“某个 owner 此刻被允许使用这台服务”的短期凭证；服务端由
  `X-EasyCon-Owner` 推导请求者身份，不接受客户端用 query/body 冒充 owner。只参考 .NET
  `LeaseTable`/`ApiAuthGate`/`OwnerLeaseArchitecture.md` 的架构与数据对象，实现按 Rust 习惯
  重写（见新文档 §2–§4）。
- **Rust 核心类型**（`nextgen/web-host/src/lease.rs`）：`OwnerId(Arc<str>)`、
  `LeasePolicy{ttl,sweep_interval}`、`LeaseHooks` trait（`created`/`released`/`holdings`/
  `idle`，默认空实现）、`NoHooks`（无监听器/测试用空钩子）、`LeaseTable<H>`（内部 `Mutex<State>` +
  `BTreeMap<OwnerId,Entry>` + `closing`/`releasing` 计数）、DTO `LeaseView`/`LeaseList`/
  `LeaseAcquireRequest`/`Holdings`、错误枚举 `AcquireError::{Closing,Expired}`。
  `LeaseTable` 不依赖 tokio/线程：钩子在锁外调用并 `catch_unwind`；宿主负责周期
  `sweep_expired`，测试可注入时钟。
- **默认策略**：TTL **30 分钟**（无活动过期），清扫间隔 **30 秒**，内存态不落盘；新租约 id
  `easycon-owner-<32hex>`；`--owner-ttl` 支持正分钟数或 `hh:mm:ss`/`d.hh:mm:ss`（可带小数秒）。
- **HTTP 契约**（入口 `nextgen/web-host/src/v1.rs::router`，handler 在 `v1_api.rs`；JSON camelCase，统一错误信封
  `{"error":{"code","message"}}`）：

  | 方法 | 路径 | 鉴权/owner | 成功 |
  |---|---|---|---|
  | GET | `/api/v1/health` | Bearer | `ok/service/serviceVersion/apiVersion:1/serverId/startedAt/supportsOwner:true` |
  | GET | `/api/v1/leases` | Bearer | `{"active":LeaseView[]}`（按 createdAt 升序） |
  | POST | `/api/v1/leases` | Bearer；body `{}` 或 `{"reuse":"<id>"}` | 200 `LeaseView`；reuse 失效 409 `owner-expired`；closing 503 `not-connected`；空 body 等价 `{}` |
  | DELETE | `/api/v1/leases/current` | Bearer + `X-EasyCon-Owner` | 200 `{"ok":true}`；缺头 409 `owner-missing`；未知/过期 409 `owner-expired` |

  `/api/v1/*` 走 Bearer 中间件（本地默认 token `easycon-token-test`，与 .NET
  `ApiAuth.DefaultToken` 一致；401 `unauthorized` + `WWW-Authenticate: Bearer`）。
  `LeaseView = {ownerId,createdAt,lastSeenAt,ttlMs(剩余非负毫秒),heldDevices?,heldPadSessions?}`；
  `RuntimeHooks` 已按 owner 填充 `held*`。其余 owner 路由契约：

  | 接口组 | 路径 | 说明 |
  |---|---|---|
  | 快照/事件 | `GET snapshot`、`GET events` | 快照按 owner 投影；events 为 SSE，支持 `Last-Event-ID`/query 续传 |
  | 选项/设备/采集 | `options`、`devices/mcu/{ports,connect,disconnect,command,debug}`、`capture/{sources,connect,disconnect,stream}` | 采集 raw WS；采集/Run 清理当前不等待完成 |
  | 运行/求值/识别 | `POST runs`、`runs/current[/stop]`、`runs/{id}`、`POST recognize`、`POST eval` | Runs 接入 `easycon-ecs-run`；eval 与音频识别为占位；`recognize` 仅 crop 可用 |
  | 告警/音频 | `alerts/config|test|stream`、`alerts/qq/{verify,bind}`、`audio/{devices,connect,disconnect,stream,recognize,labels}` | alerts stream 为事件流；audio PCM16LE 64 字节头 |
  | 控制器/停机 | `pad/current`(POST/DELETE)、`pad/current/ws`、`POST shutdown` | pad 同 owner `run-busy`、跨 owner `device-busy`；shutdown 走租约关闭门 |

  OLD `/api/*` 仍只走 `local_only` 同源防护，不要求 Bearer，也不冒充 `/api/v1`。
- **生命周期**：POST 无 reuse → 新建租约；POST reuse 或 HTTP/WS 活动 → `touch` 续期；
  release/过期 → 仅首次触发 `released`；最后一个租约回收完成 → `idle` 一次。
  `try_begin_shutdown()` 与 `acquire` 共享同一把状态锁，保证“无租约判定”与并发 acquire
  不同时成功。调用 `created`/`released`/`holdings`/`idle` 时账本锁已释放，
  `releasing` 计数防止回调期间误判空闲。
- **已装配**：`FlowState` 持有 `LeaseTable<RuntimeHooks>` + `Arc<V1Runtime>`，提供
  `FlowState::with_lease_policy(hardware, app_dir, policy)` 与 `leases()`；`RuntimeHooks`
  通过 `Weak<V1Runtime>` 在锁外触发 owner 清理。`serve_flow` 启动周期 `sweep_expired`，
  退出时释放 owner 后关闭硬件；CLI `ServeArgs.owner_ttl` → `--owner-ttl`。
- **生命周期现状与剩余项**：release/过期会取消当前运行、断开 MCU/采集、清理 pad/告警流与
  owner 事件订阅；但 `release_owner` 不等待运行清理完成，`--exit-when-idle` 尚未接线，
  `idle` 目前只唤醒而不终止服务；`GET /` 状态页、请求体 4MB 限制与统一 404 fallback 仍待补齐。
  具体对照与 P0/P1 顺序见新文档 §6–§7 与 parity-gap 文档 §2、§4、§6–§7。
- **验证**：`cargo test -p easycon-web --lib v1::tests`（8 passed，含租约/owner/ROI/WS 前置条件）；
  `cargo test -p easycon-web --offline --lib lease::`（9 passed）；web-host 全量 lib 中
  `flow::tests::video_connect_bad_index_is_400` 与 `flow::tests::video_info_starts_disconnected`
  会阻塞在 `easycon_sense::video::devices()`（>5 分钟），本次按定向用例验证，未以全量绿宣称。

### 3.3 `--mcp`（暂缓，E 决议）

> **E 已决：整个 MCP 功能本次不实现**。以下 .NET 规格仅作后续调研参考（§9）；后续基础工具不含 flow。

**.NET 规格**（`Program.cs:625`；research-serve-http-spec.md §2）：首参 `--mcp [--allow-dangerous]`
→ `McpServerHost.RunStdioAsync(registry, "easycon-cli", "1.0", …)`。**纯 stdio**。
工具目录 = `WorkspaceFileTools` + `SkillsTools` + `FlowServiceTools`（**CLI 不含 device/frame/pad/script_run**，
那些仅 GUI）。危险工具默认不导出（`--allow-dangerous` 才导出）。启动提示走 **stderr**（stdout 专用于协议）。
serverInfo name=`easycon-cli` version=`1.0`。

> **E 已决（暂缓）**：skills/agent 暂不做；MCP 完整工具面待后续调研（§9）。`--mcp` stdio 传输 +
> 基础工具（files/flow）仍在范围；**SkillsTools 延后**，FlowServiceTools 输出 PascalCase 对齐保留。

- **CLI --mcp 工具集**（对齐目标）：
  - WorkspaceFileTools：`list_files`/`read_file`/`write_file`/`search_files`（工作区文件）。
  - SkillsTools：`list_skills`/`read_skill`/`create_skill`（`ConfigDir/skills/`）。
  - FlowServiceTools：`flow_run`/`flow_stop`/`flow_status`/`flow_device_query`/`flow_control`/`node_run`
    （**输出 PascalCase**，与 HTTP camelCase 不一致，各自原样对齐）。
- **GUI MCP HTTP**（`/mcp`，`EC_MCP_PORT` 默认 19390）是另一形态，CLI serve 不含。
  Rust 若需 GUI 兼容可另起 loopback `/mcp`（§7-E 决策是否扩展工具面）。
- **工具契约元数据**：对应 .NET `IAiTool.RequiresVision`/`ReturnsImage`；能力缺省→只读
  （如无 Pad 装配则 pad 工具不可用）。`get_frame` 图片降级文本（MCP 无图像 content 时）。

**Rust 落地**：新增 MCP 传输（stdio + 可选 loopback HTTP）。Rust MCP 生态：`rmcp`（官方 Rust SDK）
或手写 JSON-RPC。工具注册表按上述目录；危险门控 `--allow-dangerous`；PascalCase 输出对齐 FlowServiceTools。
**skills 需新建**（Rust 无 skills 概念，§7-E）。

### 3.4 `init`（从 dev `1d742f2` 移植）

位置参 `path`（默认 "."）；`--force`/`-f`（覆盖 main.ecs/lib/mod1.ecs，不删目录）。横幅抑制。
脚手架：`main.ecs`（入口）/`lib/mod1.ecs`（自动导入）/`models/`（空）/`ImgLabel/`（空）。
模板内容原文见 cli-inventory §4。写入 UTF-8 无 BOM+LF+结尾换行；`CreateNew`（force 时 Create）防并发。
冲突零写入；成功 stdout `已初始化脚本项目: {RootPath}` + 创建/已存在/写入清单 + 下一步提示；退出 0。
失败 stderr `错误: …` 退出 1。

> ⚠️ .NET init 脚手架是 **ECS 脚本布局**（main.ecs/lib/ImgLabel/models）；Rust `project.rs` 现用
> **IR 布局**（workflow.json/config.json/imglabel/*.il）。对齐 init 应产出 ECS 布局。
> 若任务流 canonical=IR（§7-A），是否额外产出 workflow.json？见 §7-A/§7-G。

### 3.5 `port` / `video` / `format`

- **port**：唯一 `--list`/`-l`；不带→stderr `请使用 --list 参数列出可用端口` 退出 1。
  动作 `SerialPort.GetPortNames()` 每行一个端口名 stdout 退出 0。横幅照常。
  Rust：`easycon_device::transport::ports()` 枚举。**有效串口过滤**（用户 m01478）：默认只列 `valid` 口
  （Linux sysfs 探 of_node/firmware_node/usb 祖先/uart type!=0 判真实，滤 serial8250 空占位 phantom）；`--all` 列全部。详见 §6.1。
- **video**：唯一 `--list`/`-l`；不带→`请使用 --list 参数列出可用设备` 退出 1。
  每行 `[{Index}] {DisplayKey} (id={Id}, temporary={!Persistent})`，
  `DisplayKey="{Name} [{Backend}/{SHA256(Id)前8hex}]"`。ANY 按 OS 解析（Win DSHOW/Linux V4L2/mac AVFOUNDATION）。
  Rust：`ccap-rs` 枚举 + 稳定 id 计算（需复刻 SHA256 前 8 位 + DisplayKey 格式）。
- **format**：位置参 `file`（validator 同 run）；选项 **`-o`**（只有短名，无 --output）。横幅抑制。
  加载标签（重复标签 stdout `重复标签:{name}, 路径：{file}`）→ 编译（Interactive+空 CapabilitySet）→
  编译错误**逐条不去重** stderr `line {StartLine+1}: {Message}` 退出 1 →
  成功 `Info.FormatCode()`，`-o` 写文件，**无论是否 -o 都 stdout 输出 formatted**，退出 0。不连设备。
  Rust：ecs 前端 parse + 格式化器（`ecs/src/format.rs`）。**whitespace + 关键字大写**（非规范化重写）：
  归一块缩进（每层 4 空格）+ 关键字 token 转规范大写（`if`→`IF`/`ls up`→`LS UP`；bool/logic 词/Ident/用户名不动），
  其余 verbatim（表达式空格、调用形式、全部注释）；`not$x`→`not $x` 补空格。输出仍可 re-parse/编译。详见 §6.1。

### 3.6 `compile`

`compile <file> [-o/--out] [--no-strip] [--diagnostic-format text|json]` → 导出 .ecx（缺省同名 .ecx），
stdout `已生成 {path}（{n} B，…）` + `执行: ecs-vm run {path}`。
Rust：`ecs-run::compile_project_mcu_bytes`（现成，ECL2 wire + 门禁 + 预算）包 CLI。
> ⚠️ .NET 产物 **ECX1**（flat+v3 定长），Rust 产物 **ECL2**（独立 wire，MAGIC `b"ECL2"`，4B/指令）。
> 二者**不兼容**。若 MCU 固件仍跑 ECX1，Rust 编译产物无法烧录现有硬件。见 §7-B（关键决策）。
> `--no-strip`/`--diagnostic-format` 需对齐；`ecs-vm run` 提示文案为历史设计记录（原 Rust C VM 已迁至 `easymcu_v5`）。

### 3.7 `lsp`

`--stdio`（默认）/`--tcp [host:]port`（host 默认 127.0.0.1，端口 1-65535）。横幅抑制。
两者同给→stderr `错误: --stdio 和 --tcp 不能同时指定` 退出 1。
stdio：标准 LSP JSON-RPC，initialize serverInfo Name=`ecs-lsp` Version=`0.1.0`，
注册 completion/hover/definition/documentSymbol；stdout 专用协议，诊断 stderr。
tcp：`TcpListener`，stderr `ecs-lsp: 等待连接 {host}:{port}`，无限循环多客户端。
Rust：`easycon-ecs` 前端（现成 parse/ast）+ 新建 LSP 服务端（`tower-lsp` 或手写 JSON-RPC）。
> .NET 用 EmmyLua.LanguageServer 框架；Rust 需复刻 4 个处理器 + serverInfo。工作量中等。

### 3.8 `agent`

`agent <task> [-f/--file] [-p/--provider] [-m/--model] [-y/--yes]`：无头 AI Agent；
非交互环境危险确认自动拒绝（fail-closed）；取消退出 130。
> **E 已决（暂缓）**：agent 暂不做，待后续调研（§9）。Rust LLM 层完全缺失（.NET 在 Core/LLM/），
> 需新建 LLM 客户端 + tool 编排循环 + 危险门控；延后到后续里程碑。

### 3.9 `flow`

`flow <file> [-p/--port mock] [-v/--video -1] [-vt/--videotype ANY] [--max-steps 0] [--timeout-sec 0]`：
执行 *.flow.json；退出 0 成功/1 错误/2 看门狗。
Rust：任务流层（§1.4），**A2 已决：执行 `*.ir.json`**（非 flow.json）。
`--max-steps`/`--timeout-sec` 对应 watchdog；退出码 2=看门狗超时需复刻。
> ⚠️ .NET flow 接受 `*.flow.json`；Rust 接受 `*.ir.json`，参数面偏离（A2 已接受）。

### 3.10 `labels`（待定）

`labels convert <directory> [--output] [--recursive] [--compatibility LegacyGui] [--ocr-profile]`：
IL→Maa 资源，stdout JSON 报告。**MAA 专属开发工具**。Rust 去 MAA 后此命令语义不存在
（原生 *.il 直接加载，无需转换）。默认排除（§7-D）。若用户要保留「标签校验/列出」非 MAA 功能，
可另设 `labels list`/`labels check`（Rust `project/labels.rs::scan` 现成）。

---

## 4. 采集卡预览：WebRTC 方案（额外要求）

### 4.1 三方案对照

| 方案 | .NET | Rust 现状 | 延迟 | 带宽 | 兼容 |
|---|---|---|---|---|---|
| 轮询 capture.frame（Base64 PNG） | ✅ 唯一通道 | 可加 | 高（轮询间隔+PNG 编解码） | 高（PNG 无损） | .NET 画布 |
| MJPEG multipart | ❌ | ✅ `/api/video/stream` | 中（~200-500ms） | 中（JPEG） | 浏览器 `<img>` |
| **WebRTC（新增）** | ❌ | ❌ | **低（<100ms）** | 低（VP8/H264 实时码率） | 浏览器 RTCPeerConnection |

### 4.2 WebRTC 设计

- **信令**：HTTP `POST /api/webrtc/offer`（body: SDP offer）→ answer（SDP）；
  或 WebSocket `/api/webrtc/signal`（trickle ICE）。仅 loopback（复用 `local_only`）。
- **媒体**：`VideoSession` 最新帧（RGB8）→ I420 → 实时编码 → RTP track。
  工作台提供 `FrameProvider`，WebRTC  track 从工作台取帧（与 capture.frame/MJPEG 同源）。
- **栈选型（§7-H 决策）**：
  - `str0m`（sans-IO WebRTC，纯 Rust，轻）+ 编码器（`openh264` H264 / libvpx VP8）。
  - `webrtc-rs`（纯 Rust 全栈，重，依赖多）。
  - GStreamer `webrtcbin`（原生依赖，与 OpenCV 原生加载共存）。
  - 推荐 `str0m + openh264`（轻、纯 Rust 信令、H264 浏览器普适）。
- **共存**：保留 MJPEG + frame 兜底（兼容），WebRTC 作低延迟首选；前端按能力选择。
- **取消/teardown**：viewer 断开 → track 停止编码（现 web-host「仅有 viewer 时编码 JPEG」逻辑扩展）。

---

## 5. MAA 去除策略

.NET CLI 的 MAA 触点 → Rust 替代：

| .NET MAA 触点 | Rust 替代 | 行为差异 |
|---|---|---|
| `MaaHostSession`（所有命令构造） | 工作台直接装配原生资源 | 无 MAA 初始化；启动更快 |
| `MaaLabelConverter.Build`（IL→Maa 资源，run 步骤6） | `project/labels.rs` 原生 *.il 加载（无转换） | **run stdout 少了 `标签 {Code}: {Label}: {Message}` 转换诊断**；无 maa-cache 目录 |
| `--ocr-profile`（Maa OCR 模型映射 JSON） | **D3：删除参数**，OCR 走 profiles/默认 | run 参数面缩减 |
| `--compatibility`（LegacyGui/LegacyCli 整数评分） | **D3：删除参数**，评分默认 LegacyCli（ceil） | run 参数面缩减；默认评分对齐 .NET |
| OCR 默认 Tesseract（appDir/Tessdata），MAA 可选 | Tesseract（tesseract-runtime）+ PP-OCR（opencv dnn） | 无 MAA OCR 后端 |
| `/api/options` ocrBackends 含 "maa" | `["none","tesseract","ppocr"]` | **少 "maa" 选项**（§7-D 对照） |
| `maa doctor`/`maa models install`/`labels convert` | 排除 | 开发/MAA 工具不实现 |
| 推理默认 DNN | opencv-runtime dnn（PP-OCR） | 对齐 |

> **核心**：Rust 视觉/OCR 能力（OpenCV5 模板匹配 6 模式 + Tesseract + PP-OCR DNN）**已实现且原生**，
> 不依赖 MAA。MAA 在 .NET 里主要承担「标签资源转换 + OCR 运行时」，Rust 用原生 *.il 加载 +
> 原生 OCR 直接替代，**功能等价但中间产物/诊断文案不同**。这些差异在 §7-D 列对照待确认。

---

## 6. 实施路线图（里程碑）

| 里程碑 | 内容 | 依赖 |
|---|---|---|
| **M0 架构地基** | 新建 `easycon-workbench`（装配/租约/RunControl）+ `easycon-cli` 骨架（clap4 统一 bin + 横幅/错误/退出码层） | 现 primitives/run/device |
| **M1 run 落地** | ecs-run 注入缝（HostEffects + run_with_host）+ CaptureFrameProvider + live 后端；run 全流程文案/退出码对齐 | M0 |
| **M2 compile/labels/port/video/format** | compile CLI 包装（暂 ECL2，格式调研待 §9）+ port/video 枚举 + format 格式化器 + labels 原生加载 | M0 |
| **M3 serve** | 14 端点对齐 + 任务流层（IR 引擎 + FlowExecutor）+ flow.json 适配（决策后）+ 预览（MJPEG/frame） | M0,M1 |
| **M4 WebRTC 预览** | str0m+openh264 信令/track + 工作台帧桥 | M3 |
| **M5 mcp** | **暂缓（E：整个 MCP 本次不做）** | — |
| **M6 init/lsp** | init 脚手架（dev 移植）✅；LSP 服务端**暂缓**（用户 m02976，已回滚） | M0 |
| **M7 flow（agent/skills 暂缓）** | flow CLI **本次不做**（用户 m02970）；agent/skills 按 E 决议延后（§9） | M3 |

> 重点 serve/run/mcp 在 M1/M3/M5；compile/labels 现成度最高（M2）；agent/flow 缺口最大（M7）。

### 6.1 实施进度（每步 cargo build/test 验证）

- **M0 ✅**：CLI 骨架（clap4 bin `ezcon`，横幅/版本/退出码/dispatch，`cli/src/framework.rs`）。
- **M1 ✅ run**：`ecs-run` 注入缝（`HostEffects`+`Host::with_effects`+`exec_project`）+ `Requirements` 静态分析
  （`ecs-run/src/requirements.rs`）+ `LabelCatalog` 扫描 + live/mock `PadEffects` 桥（`cli/src/commands/run.rs`）。
  文案/退出码对齐：脚本文件不存在/采集卡序号不能是负数/!!编译失败!!/!!运行出错!!/脚本运行完成；耗时报告 parse/optimize/interp。
  `--device` 加 `allow_hyphen_values` 让 `-1` 到达负数检查。测试 `cli/tests/run.rs`（7）。
- **M2 ✅**：
  - **compile ✅**（`cli/src/commands/compile.rs`，测试 6）：`compile_project_mcu`→`ProjectImage{image,module_names}`→encode ECL2。
    偏差（ECL2 固有，见 §7-B）：`--no-strip` 接受但**无操作**（ECL2 无调试段）；成功消息**省略** `stripDebug/含调试段` 段；
    `--diagnostic-format json` 重 parse 主文件出结构化诊断（0-based line/char，对齐 .NET `DiagnosticFormat.ToJson` 字段集），
    门禁拒绝出单条 span-less error。JSON 键序为 serde_json 字典序（.NET 为插入序；语义无关）。banner+JSON 同在 stdout（对齐 .NET，compile 不抑制横幅）。
  - **port ✅（含有效串口过滤，用户 m01478）**：`cli/src/commands/port.rs` + `device/src/transport.rs`。`PortInfo` 加 `valid:bool`；
    `ports()` 对 USB/Bluetooth/PCI 硬件口恒 valid，Unknown（如 `/dev/ttyS*`）走 `platform_port_valid`：Linux 读 sysfs `/sys/class/tty/{tty}/device`
    的 `of_node`/`firmware_node` 存在、祖先含 `usb`、或 `{tty}/type != 0`（纯函数 `platform_signals_valid`）→ 判真实可用；serial8250 空占位槽（type0 无 node）判 phantom 过滤。
    参考 serial_enumerator `SerialInfo.valid` + Portcall sysfs phantom-port filtering。**默认只列 valid 口**；`--all` 列全部（含 phantom）。
    本机校准：default 仅 `/dev/ttyS0`，`--all` 全 32 个 ttyS0-31。device validity 测试 6 + cli port 测试（`port_list_all_succeeds`/`port_default_list_filters_to_a_subset_of_all`）。port 仍印横幅（不在抑制 list）。
  - **video ✅**（`cli/src/commands/video.rs`，测试 2，新增 `sha2` 依赖）：复刻行格式 `[{Index}] {Name} [{Backend}/{SHA256(Id)[..8大写]}] (id={Id}, temporary=true)`，
    Backend 按 OS（DSHOW/V4L2/AVFOUNDATION）。**偏差**：ccap 设备 id 是**名字作用域、非稳定硬件 id**（`VideoDevice.id` 文档），
    故恒 `temporary=true`、Id 用 ccap name id，而非 .NET `{backend}:{stableId}`/`temporary:{session}:…` 方案。行形状/ digest 复刻，身份语义因采集栈不同而异。
  - **format ✅（whitespace + 关键字大写，用户 m01518/m01550/m01688 改向）**：`ecs/src/format.rs` `format_source(source:&SourceText, tokens:&[Token])->String`，crate-root 再导出；`cli/src/commands/format.rs`，ecs 测试 21 + cli 测试 9。
    **不做规范化重写**：只按块嵌套归一缩进（每层 4 空格）+ **关键字 token 转大写**，其余逐行**verbatim 保留**——表达式空格（`$x=1` 不加空格）、调用形式、标识符/变量/用户函数名大小写、**全部注释**（行尾/独立/ELIF/ELSE/终结符/结构体字段）。
    **关键字大写**（`token_display`+`is_uppercase_keyword`）：23 个保留字（IF/ELIF/ELSE/ENDIF/WHILE/UNTIL/END/FOR/TO/IN/STEP/BREAK/CONTINUE/NEXT/FUNC/ENDFUNC/RETURN/RESET/EXTERN/AS/FROM/STRUCT/IMPORT）+ Button/Stick/Direction 词，取 lexer 规范大写 `token.text`（`if`→`IF`、`a`→`A`、`ls up`→`LS UP`）。**不大写**：bool（`true`/`false` 源须小写）、logic 词（`and`/`or`/`not`）、Ident（PRINT/ALERT/WAIT/CONST 及用户函数名）。lexer lenient（默认 compatible）只收全大写/全小写关键字（混合 case 如 `EndIf` 不识别→parse 错），故实际只做全小写→全大写。
    唯一行内空格修正：词法 `not` 与操作数间缺空格时补一个（`not$x`→`not $x`）。块嵌套由 lexer token 流判定（IF/WHILE/UNTIL/FOR/FUNC/STRUCT 开层；ENDIF/END/NEXT/ENDFUNC 闭层；ELSE/ELIF 退一层）；非关键字 token 文本取源 span 原文。
    因仅改前导空白与关键字 case（ASCII 大写不改字节长），输出**重新 parse 成功、仍可编译**（测试含 re-parse 断言 + 幂等）。横幅抑制；重复标签 stdout `重复标签:{name}, 路径：{path}`；parse 错误 stderr `line {n}: {msg}` exit1；`-o` 写文件且仍 stdout 印。
    （此前子代理的 AST 规范化复刻版已废弃：它会丢 ELIF/ELSE/终结符注释、改 END→ENDIF、折叠调用形式，违背用户「只优化缩进空格、不丢注释、仍可编译」要求。）
  - **labels ✅（原生化，D 决议去 MAA）**：`cli/src/commands/labels.rs`，测试 6。`labels convert <directory> [--output] [--recursive]` **保留命令名/参数面**，
    内部改为**原生清点+校验**：扫目录 `.il` 模板，逐个 `load_label_template_at` 验证可加载为原生图像+匹配配置并报告，**不产 Maa 资源**（`MaaLabelConverter.Build` 语义随 D 消失）。
    `--compatibility`/`--ocr-profile` 删除（D3）。输出 JSON 保 .NET 形 `{Published, generation, directory, Report}`（`LabelsCommand.cs:35-41`）；exit 0 iff `Published && ErrorCount==0` 否则 1。横幅抑制。
    `labels list/check`（`LabelCatalog::scan` 现成）为可选未实现。
- **M3 ✅ serve**（`web-host/src/flow.rs` + `web-host/src/ir_flow.rs`，web-host 测试 33）：14 端点全接通，`cli/src/commands/serve.rs` 启动 axum 回环服务。
  - **9 个非 IR 端点对齐 .NET**：`/api/health`、`/api/snapshot`、`/api/events`、`/api/device/video`(+connect/disconnect)、`/api/device/mcu`(+connect/disconnect，`port="mock"`→虚拟手柄)、`/api/options`(GET/POST，ocrBackend∈none/tesseract/ppocr)、`/api/shutdown`。JSON 形状/错误文案逐字对齐 research-serve-http-spec.md §1。
  - **5 个 IR 端点（用户 m02010 拍板：纯 IR + post-hoc 事件）**：
    - `/api/nodes`：返 **IR 18 原语目录**（`PrimitiveId::ALL`→`contract()`），套 .NET 响应外壳 `{nodes:[{type,layer,summary,ports,params}],version:1,keys(14 键),ocrBackends}`；`layer` 由 capability/kind 合成（Gamepad/TextInput→actuation，Video/Audio/TemplateMatcher/Ocr→sense，Meta→flow，Pure→decision），`ports` 仅 data-out（无 exec 边）。**非 .NET 13 节点画布目录**（A2 纯 IR）。
    - `/api/flow/run`：只收 **IR Document**（`{json}` 内联或 `{path}` 文件，path 优先；相对路径按 exe 目录解析，对齐 .NET `AppDomain.BaseDirectory`）。`Document::from_json`+`validate` 失败→400 `{error}`（serde 行列号 / `InvalidFlow at {path}: {msg}`）；缺字段→`需要 path 或 json 字段`；文件不存在→`图文件不存在: {full}`。成功→`{runId:"run-NNN"}`（进程全局 AtomicU64）。每 run 起专用 OS 线程跑 current-thread tokio runtime（`run_document_blocking`），注册表 `Mutex<HashMap<String,RunEntry>>` 常驻不清理（对齐 .NET）。
    - `/api/flow/stop`：`{runId}`→`RunControl::request_stop(UserStop)`，未知 runId 静默，恒 200 `{ok:true}`。
    - `/api/flow/status?runId=`：空→全部 runs；`{runs:[{runId,name,status,steps,totalMs,error,errorNode,events,records}]}`。**post-hoc 事件**（决策 B）：running 时 events 空，结束后一次性把引擎 `trace` 转 .NET 形事件（`nodeEnd {node_id} {type} {ms}ms`）+ records（`{id,type,count,lastMs,totalMs,reused:0}`）。status 映射：线程活→running，Success→completed，Failure→error，Cancelled+UserStop→stopped，BudgetExceeded/Timeout→watchdog。**慢感知 reused 恒 0、无 nodeReuse 事件**（IR 无复用缓存，A2 必然偏差）。看门狗：`timeoutSec`→host 侧 `request_stop(Aborted)`，`maxSteps`→`limits.iterations`。
    - `/api/node/run`：单原语试跑 `{type,params,inputs}` 或 `{graph,nodeId}`；**拒 actuation 层**（`节点类型 {type} 属于 actuation 层（会驱动设备），不支持单节点试跑`）；建单节点 Document+`execute_controlled`+15s host 超时（`试跑超时（15 秒）`）；`PrimitiveOutput`→JSON 手写 lowering（Frame→base64 PNG+frameIndex，Unit→null）；返 `{ok,ms,error,outputs,port,reused:false}`。
  - **公共装配 API**（`src/project.rs` 新增）：`DocumentHost{video,gamepad:Option<Box<dyn Gamepad>>,opencv,ocr}` + `run_document_blocking(document,params,host,control,limits)->HostReport`，让 serve flow 与 ECS run 共用工作台资源装配模式（§1.5 统一桥的 IR 侧落点）。
  - **验证**：web-host 33 测试绿（含 ir_flow 12）；live serve 冒烟（/api/nodes 18 原语、node/run sleep ok、actuation 拒绝、flow run→running→stop→stopped、inline json→completed steps1 totalMs3001 events`nodeEnd s1 unit 3001ms` records reused0）；全 workspace 绿。
  - **偏差汇总（A2 纯 IR 必然）**：节点词汇=IR 原语非 .NET 13 节点；图格式=IR Document 非 flow.json；事件 post-hoc 非实时；无慢感知复用。设备/options/health 端点仍逐字对齐。
- **M4 ✅ WebRTC 预览**（`web-host/src/webrtc.rs` + `hardware.rs` 重构，web-host 测试 35）：H1 栈 str0m 0.26（ice-lite + host 候选，ring-fec + aws-lc-rs DTLS）+ openh264 0.9（`source` feature Cisco 预编译，RGB→I420）。
  WHIP 式 `POST /api/webrtc/offer`（text/plain SDP offer→answer，无 WS）；`/api/webrtc/player` HTML + `/player.js` 浏览器播放器；会话 tokio 任务 5ms tick + `VideoReader` 帧驱动 RTP（`MediaTime::from_90khz(seq*3000)`）。
  `hardware.rs` 重构 `preview_rgb`/`PreviewFrame`/`encode_jpeg`（MJPEG `/api/preview/{id}` 与 WebRTC 同源 RGB，`encode_preview` 改 `#[cfg(test)]`）。详见 §4.3。
- **M6 init ✅ / lsp 暂缓（用户 m02976）**：
  - **init ✅**（`cli/src/commands/init.rs`，测试 5）：移植 dev `1d742f2` `ProjectScaffold`（§3.4）。ECS 布局 `main.ecs`+`lib/mod1.ecs`+`models/`+`ImgLabel/`；冲突零写入消息逐字对齐（目标路径是文件/目录位置被文件占据/文件位置被目录占据/目标已存在以下文件…使用 --force 覆盖）；成功消息+下一步指引；`--force` 覆盖模板保留目录。**横幅抑制修正**：.NET `Program.cs:667` init 抑制横幅，`framework.rs` 补 `Some("init")`（M0 曾误列 shown）。
  - **lsp 暂缓**：用户决定不做 lsp（m02976）。子代理 `lsp-impl` 已停止，其部分产物（`nextgen/lsp/` crate + cli/workspace 接线）**已全部回滚**：删除 `nextgen/lsp/`，还原 workspace `members`、`cli/Cargo.toml` 依赖、`mod.rs`（`Command::Lsp(_) => pending("lsp","M6")`）、`cli.rs`（`LspArgs.tcp: Option<u16>`）。`lsp` 恢复为待实现里程碑命令（印「尚未实现 M6」exit1）。全 workspace 测试绿、无 warning。

---

## 7. 决策点（对照 + 选项 + 推荐）—— 待用户拍板

> 以下每项均为「无法完全对齐」或「存在更优设计」处。**用户已拍板（见顶部「决策结果」）**；
> 本节保留原始对照供追溯。决议：A=A2 / B=暂缓(保留 ECL2) / C=C1 / D=D3 / E=暂缓(整个MCP不做) / F=F2 / G=G1修订(无alert/通知) / H=H1。

### A. 任务流格式与前端兼容
- **对照**：.NET `*.flow.json`（13 节点图，FlowNodeCatalog/FlowExecutor，Python 画布依赖 `GET /api/nodes`）
  vs Rust `*.ir.json`（组合子引擎，格式/语义不同）。
- **选项**：
  - A1（推荐）：IR 为 canonical 任务流 + `flow.json→IR` 适配器 + `/api/nodes` 节点目录（保前端兼容，满足 IR 原语要求）。
  - A2：仅 IR，弃 .NET flow.json/画布兼容（更简洁，破坏前端）。
  - A3：原生复刻 .NET flow.json 节点图（IR 作内部 lowering），最大兼容、工作量最大。
- **影响**：serve `/api/nodes`/`/api/flow/run`、flow CLI、init 布局。

### B. MCU 字节码格式 + ECS run 架构
- **对照**：.NET compile→**ECX1**（flat+v3 定长，现有 MCU 固件执行）；Rust ecs-run→**ECL2**
  （独立 wire，原独立 C VM 执行，该 C VM 已迁至 `easymcu_v5`）。二者不兼容。
- **选项**：
  - B1：保留 ECL2，MCU 固件同步移植到 ECL2（若固件也在重写）。
  - B2：Rust 增 ECX1 编码器，兼容现有 .NET MCU 固件（烧录交付对齐）。
- **关联**：ECS run 统一桥（§1.5 HostEffects 注入工作台）vs 保持 ecs-run 独立录制+另起 live 解释器。
  推荐统一桥（满足 IR 原语工作台要求）。
- **影响**：compile 产物能否烧现有硬件；run 架构。

### C. 编译耗时报告
- **对照**：.NET run 打印 9 阶段 SSA 计时（Lex/Parse/SSA 生成/优化…）；Rust ecs-run 是 TreeWalk（无 SSA）。
- **选项**：
  - C1（推荐）：改报告为 Rust 真实阶段（parse/optimize/interp），诚实但文案不同。
  - C2：伪造 9 阶段计时以逐字对齐（不诚实，不推荐）。
  - C3：省略耗时报告（行为缺失）。
- **影响**：run stdout 编译耗时块。

### D. MAA 去除细节
- **对照**：见 §5 表。关键差异：run 标签转换诊断消失、ocrBackends 少 "maa"、`--ocr-profile` 语义变、
  `maa doctor`/`maa models install`/`labels convert` 排除。
- **选项**：
  - D1（推荐）：按 §5 全去 MAA；`--ocr-profile` 重映射为原生 OCR 配置；保留 `--compatibility` 评分；
    排除三个 MAA 开发命令；`labels` 改为非 MAA 的 `list/check`（可选）。
  - D2：保留 `--ocr-profile` 参数名但接受原生 OCR JSON（兼容参数面，语义变）。
  - D3：完全删除 `--ocr-profile`/`--compatibility`（简化，行为缺失）。
- **影响**：run 参数面/stdout、serve options、子命令清单。

### E. MCP 工具面 + agent/skills 范围
- **对照**：.NET CLI `--mcp` 仅 files+skills+flow（device/frame/pad/script_run 仅 GUI）；
  GUI MCP HTTP `/mcp`（19390）工具更全。Rust 无 skills/agent/LLM。
- **选项**：
  - E1（推荐）：对齐 CLI 窄面（files+skills+flow，危险门控）；实现 skills + agent（完整 parity）。
  - E2：扩展到 GUI 全面（+device/frame/pad/script_run）+ agent（更强，超出 CLI 对齐）。
  - E3：最小（files+flow，暂弃 skills/agent，后续补）。
- **影响**：mcp 工具清单、agent 工作量、skills 新建。

### F. CLI 字符串/帮助布局保真度
- **对照**：.NET System.CommandLine rc.1 确切错误文案/两栏帮助/候选提示/横幅；clap4 布局不同。
- **选项**：
  - F1（推荐，按用户「完全对齐」）：手写错误渲染层复刻确切字符串+退出码+横幅；帮助布局尽量复刻。
  - F2：用 clap 惯用帮助/错误（更优设计，但文案/布局偏离）。
- **影响**：所有命令的解析错误/帮助输出。

### G. init 布局 + 通知推送
- **对照**：.NET init=ECS 布局（main.ecs/lib/ImgLabel/models）；Rust project=IR 布局（workflow.json）。
  .NET run 首次落默认 alert.json + QQ/Bark/PushPlus 推送。
- **选项**：
  - G1（推荐）：init 产出 ECS 布局（对齐）；若 canonical=IR 额外可选 workflow.json。
    保留 alert.json 落盘 + 通知推送（对齐 run 副作用）。
  - G2：init 产出 IR 布局（偏离 .NET）；弃通知推送（简化）。
- **影响**：init 脚手架、run 副作用。

### H. WebRTC 栈选型
- **对照**：str0m（轻，sans-IO）vs webrtc-rs（重，全栈）vs GStreamer webrtcbin（原生）。
- **选项**：H1（推荐）str0m+openh264；H2 webrtc-rs；H3 GStreamer。
- **影响**：预览延迟/依赖复杂度。

---

## 8. 风险与未决

1. **ecs-run 注入缝**是 run 落地硬阻塞，需先改 ecs-run（HostEffects + 公开入口），保持金标测试绿。
2. **B 暂缓**：保留 ECL2；ECX1/ECL2 格式对比调研待办（§9），最终只留一种格式。
3. **A2 已决**：仅 IR，弃 flow.json/画布兼容；serve flow 端点与 .NET 偏离（已接受）。
4. **E 暂缓**：agent/skills 暂不做；MCP 完整工具面待后续调研（§9）。
5. **format 格式化器 / LSP 服务端 / video DisplayKey（SHA256）** 需新建，工作量中等。
6. **System.CommandLine 字面量复刻**（§7-F）繁琐但可行；clap 定制错误渲染需验证。
7. **ccap-rs 上游缺陷**（RGB24 重连首帧 BGRA32、640×480 实帧 1080p）影响采集稳定性，预览需容错。
8. **MAA 去除**后 run 标签诊断/ocrBackends 文案差异需用户接受（§7-D）。

---

## 9. 待办（暂缓决策，待后续调研）

1. **B 字节码格式对比调研**：详细调研 ECX1（.NET flat+v3 定长，`docs/VM2.md` §3.1）与
   ECL2（Rust `b"ECL2"` 4B/指令寄存器式，`ecs-run/src/encode.rs`）在编码/指令集/帧模型/
   MCU 容量/交付链路上的差异，产出对照表供用户继续决定；**最终只留一种格式**。compile 暂用 ECL2。
2. **E MCP（整个功能）+ agent/skills 调研**：本次**整个 MCP 不实现**。后续调研 .NET CLI（`--mcp`）
   vs GUI（`/mcp`）工具目录、skills 机制（`ConfigDir/skills/`）、agent/LLM 编排（Core/LLM/）；
   届时基础工具**不含 flow**（用户指定）。

---

## 附录：关键源码锚点

.NET（实读）：`Program.cs:25-52`(横幅)/`:56,65-335`(run)/`:338-359`(port)/`:363-384`(video)/
`:388-427`(format)/`:566-622`(注册)/`:625`(--mcp)；`ServeCommand.cs:14-74`；`ConsoleOutAdapter.cs:7-137`；
`MockGamePad.cs:3-45`；`CompilationTiming.cs:28-68`；`AppPaths.cs:5-22`；`HostProfiles.cs`；
`ScriptCompileProfiles.cs:31-48`；`LegacyLabelCatalog.cs:25-58`；`ConnectionEndpoint.cs:5-55`；
dev `1d742f2`：`InitCommand.cs`/`ProjectScaffold.cs`。

Rust（实读）：`nextgen/Cargo.toml`；`src/lib.rs`(模块图)；`src/primitives/catalog.rs:110`(18 原语)；
`src/run.rs`(RunBindings/RunScope)；`src/project.rs`(PreparedProject/run_blocking)；
`src/ecs_vision.rs:83`(VisionPort impl)；`src/ir/`(组合子引擎)；`ecs-run/src/lib.rs:55-114`(run 硬编码 Host)；
`ecs-run/src/host.rs:15-126`(录制 Host)；`device/src/discovery.rs:11`(connect_serial 三段回退)；
`device/src/session.rs:55`(Gamepad trait)；`web-host/src/lib.rs:38-46`(路由)；
`opencv-runtime/src/lib.rs`(dlopen OpenCV5)；`tesseract-runtime/src/lib.rs:70`(dlopen Tesseract)。

serve/MCP/flow 逐字规格：`nextgen/docs/design/research-serve-http-spec.md`。
