# 系统架构设计

## 1. 入口与技术栈

EasyCon 使用 ECS 脚本编排 Nintendo Switch 自动化任务。桌面宿主基于 .NET 10，入口为 [Avalonia GUI](../src/EasyCon2.Avalonia/App.axaml.cs) 和 [ezcon CLI](../src/EasyCon2.CLI/Program.cs)。桌面使用 C# SSA 解释器；MCU 字节格式为 ECX（VMN1），由独立的 C99 CVM 在执行测试中运行。

## 2. 工程依赖

下图只列生产工程的直接 `ProjectReference`，箭头从使用方指向被引用方，不表示运行时数据流。

```mermaid
graph TD
    APP[EasyCon2.Avalonia] --> CORE[EasyCon.Core] & SDL[EasyCon.SDLInput] & LSP[EasyCon.Lsp] & UI[EasyCon2.UI.Common]
    CLI[EasyCon2.CLI] --> CORE & LSP
    SDL --> CORE & DEVICE[EasyCon.Device]
    LSP --> SCRIPT[EasyCon.Script]
    CORE --> SCRIPT & DEVICE & CAPTURE[EasyCon.Capture]
    CAPTURE --> EZT[EzTesseract]
```

`EasyCon.Core` 是**能力端口与组合根**，不是供所有项目引用的底层库。Script、Device 和 EzTesseract 没有项目引用；Capture 只引用 EzTesseract。这四个工程都不反向引用 Core。LSP 只依赖 Script，不需要加载设备和视觉运行环境。

## 3. 模块职责

| 工程 | 职责 |
|---|---|
| `EasyCon.Script` | 解析与绑定、SSA 优化、模块编译与缓存、链接、C# SSA 解释器、ECX（VMN1）投影与 SCS（10B ECX）原始流导出 |
| `EasyCon.Device` | [串口与桥接协议](DeviceConnections.md)、HID 报文、发送队列与节流 |
| `EasyCon.Capture`、`EzTesseract` | 前者管理采集、帧租约、OpenCV 视觉处理和 OCR 引擎缓存；后者提供 Tesseract/Leptonica 绑定 |
| `EasyCon.Core` | 脚本宿主与执行桥（`Hosting/` + `Runner/`）、Maa 运行协调、节点编排、配置、Agent 与 MCP |
| `EasyCon.SDLInput` | SDL3 事件循环、键盘与手柄映射 |
| `EasyCon.Lsp` | ECS 诊断、补全、悬停、定义跳转和文档符号 |
| `EasyCon2.Avalonia` | GUI、编辑器、ViewModel 与平台服务按功能组织；ViewModel 不依赖控件类型是代码约定，不由独立工程强制 |
| `EasyCon2.UI.Common` | 旧版 resx 资源 |
| `EasyCon2.CLI` | 项目初始化、运行、编译、模块检查与服务命令 |
| `EasyCon.Vm` | 唯一一份 ECX（VMN1）C99 CVM（准备移植给 MCU）；不在 .NET 解决方案内，由 [构建脚本](../ci/build-vm.sh) 构建，仅用于执行测试 |

## 4. 宿主装配与资源所有权

GUI 与 CLI 显式组合服务，不依赖 DI 容器。宿主通过 `ScriptHostContext` 提供输入、采集、标签匹配、控制台和参数，由 [ScriptHostAssembler](../src/EasyCon.Core/Hosting/ScriptHostAssembler.cs) 统一装配 `CapabilitySet`，不在各入口复制默认值或适配器逻辑。

- 端口为 `null` 表示对应能力不可用。解释器通过 `EcxHost` 回调访问宿主，不依赖 Core 的端口类型。
- 装配器提供环境、默认文件系统和可关闭的 OCR、推理后端。宿主用 `using` 持有 `CapabilityLease`，运行结束时释放自建或接管的引擎；显式借用的资源仍由原持有者释放。

## 5. 统一编译、执行与导出

桌面执行（GUI 和 `run`）使用 [ScriptCompileProfiles.Interactive](../src/EasyCon.Script/Hosting/ScriptCompileProfiles.cs)。源码经模块解析、独立编译和链接生成一个保留完整整数操作数的 `EcxImage` 内存计划。**磁盘缓存与执行目标无关**：默认启用进程缓存，`ezcon modules` 另传 `useDiskCache: true` 使用 `obj/`；`ezcon compile` 不经 `EcxImage` 链路，直接从主脚本语法树导出 ECX（VMN1）。详见 [编译管线](Pipeline.md) 和 [模块系统](ModuleSystem.md)。

### 5.1 桌面执行

`IScriptEngine.FromSource` 或 `LoadFile` 返回会话。宿主检查 `session.Info` 的诊断和计划后装配能力，调用 `session.Run(token, capabilities)`。`EcxVm` 将能力映射到 `EcxHost`，SSA 解释器直接执行内存计划，无需先写出或读回字节码。

### 5.2 单片机导出

`.NET` 的 [VmnExportService.cs](../src/EasyCon.Script/Script/VmnExportService.cs) 与 Rust 的 `easycon_ecs_run::compile_vmn` 都是同一 ECX（VMN1）语法的导出库，`.NET` CLI 与 Rust CLI 的 `ezcon compile` 子命令均直接调用各自库的该入口，输出 **8B 头 + RV32I+M/PAD/SYS 的 ECX（VMN1）字节码**（默认写 `同名.vmn`，`-o` 指定路径，失败返回退出码 1 且不写文件），并对同一份源码（含 `psc_decompiler` 反编译的 `.scs` 脚本）逐字节一致（由 `test/EasyCon.Tests/Bytecode/VmnCrossCliTests.cs` 与 `nextgen/cli/tests/compile.rs` 对拍锁定）。

SCS（10B ECX，`EcxBytecodeExportService`）大端定长原始指令流作为独立导出链保留给 GUI 离线烧录链路，不再由 `ezcon compile` 输出。ECX（VMN1）导出依次检查：

1. 编译结果有可用计划且无错误级诊断。
2. 链接后的计划不依赖仅桌面可用的能力。
3. 按 [VMNext.md](VMNext.md) 规格对原始语法树做统一门控与栈机序列编码（8B 头 + RV32I+M/PAD/SYS）；不满足 32 位整数标量、无复合类型、结构体/导入/命名空间调用禁令及常量槽/跳转范围限制的脚本返回诊断，禁止生成字节。

检查失败时返回诊断，不生成可交付字节。桌面执行成功不保证可导出，导出成功也不代表已经烧录。格式与门禁见 [VMNext.md](VMNext.md)。
