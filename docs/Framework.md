# 系统架构设计

## 1. 入口与技术栈

EasyCon 使用 ECS 脚本编排 Nintendo Switch 自动化任务。桌面宿主基于 .NET 10，入口为 [Avalonia GUI](../src/EasyCon2.Avalonia/App.axaml.cs) 和 [ezcon CLI](../src/EasyCon2.CLI/Program.cs)。桌面使用 C# 解释器，单片机使用独立构建的 C99 VM。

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
| `EasyCon.Script` | 解析与绑定、SSA 优化、模块编译与缓存、链接、C# 解释器和 ECX1 编码 |
| `EasyCon.Device` | [串口与桥接协议](DeviceConnections.md)、HID 报文、发送队列与节流 |
| `EasyCon.Capture`、`EzTesseract` | 前者管理采集、帧租约、OpenCV 视觉处理和 OCR 引擎缓存；后者提供 Tesseract/Leptonica 绑定 |
| `EasyCon.Core` | [脚本宿主与执行桥](../src/EasyCon.Core/README.md)、Maa 运行协调、节点编排、配置、Agent 与 MCP |
| `EasyCon.SDLInput` | SDL3 事件循环、键盘与手柄映射 |
| `EasyCon.Lsp` | ECS 诊断、补全、悬停、定义跳转和文档符号 |
| `EasyCon2.Avalonia` | GUI、编辑器、ViewModel 与平台服务按功能组织；ViewModel 不依赖控件类型是代码约定，不由独立工程强制 |
| `EasyCon2.UI.Common` | 旧版 resx 资源 |
| `EasyCon2.CLI` | 项目初始化、运行、编译、模块检查与服务命令 |
| `EasyCon.Vm` | 单片机解释器与参考宿主；不在 .NET 解决方案内，由 [构建脚本](../ci/build-vm.sh) 或测试侧 `CvmRunner` 构建 |

## 4. 宿主装配与资源所有权

GUI 与 CLI 显式组合服务，不依赖 DI 容器。宿主通过 `ScriptHostContext` 提供输入、采集、标签匹配、控制台和参数，由 [ScriptHostAssembler](../src/EasyCon.Core/Hosting/ScriptHostAssembler.cs) 统一装配 `CapabilitySet`，不在各入口复制默认值或适配器逻辑。

- 端口为 `null` 表示对应能力不可用。解释器通过 `EcxHost` 回调访问宿主，不依赖 Core 的端口类型。
- 装配器提供环境、默认文件系统和可关闭的 OCR、推理后端。宿主用 `using` 持有 `CapabilityLease`，运行结束时释放自建或接管的引擎；显式借用的资源仍由原持有者释放。

## 5. 统一编译、执行与导出

GUI 和 CLI 使用 [ScriptCompileProfiles.Interactive](../src/EasyCon.Core/Hosting/ScriptCompileProfiles.cs)。源码经模块解析、独立编译和链接生成一个保留完整整数操作数的 `EcxImage` 内存计划。**磁盘缓存与执行目标无关**：默认启用进程缓存，`ezcon compile` 和 `ezcon modules` 另传 `useDiskCache: true` 使用 `obj/`。详见 [编译管线](Pipeline.md) 和 [模块系统](ModuleSystem.md)。

### 5.1 桌面执行

`IScriptEngine.FromSource` 或 `LoadFile` 返回会话。宿主检查 `session.Info` 的诊断和计划后装配能力，调用 `session.Run(token, capabilities)`。`EcxVm` 将能力映射到 `EcxHost`，`EcxInterpreter` 直接执行内存计划，无需先写出或读回 `.ecx`。

### 5.2 单片机导出

GUI 传入已有编译结果，CLI `compile` 传入源码和路径，二者共用 [EcxExportService.Export](../src/EasyCon.Core/Script/EcxExportService.cs)。导出依次检查：

1. 编译结果有可用计划且无错误级诊断。
2. 链接后的计划不依赖仅桌面可用的能力。
3. [EcsContainer.WriteImage](../src/EasyCon.Script/Bytecode/EcsContainerFormat.cs) 默认检查每函数帧的 255 槽预算，并按 ECX1 格式编码指令。

检查失败时返回诊断，不生成可交付字节。桌面执行成功不保证可导出，导出成功也不代表已经烧录。两端语义见 [VM2.md](VM2.md)，设备容量与传输见 [MCU 下发方案](McuBytecodeDelivery.md)。