# EasyCon.Core 模块

Core 是 GUI 与 CLI 共用的**能力端口与组合根**，不是底层库。它直接引用 `EasyCon.Script`、`EasyCon.Device`、`EasyCon.Capture`，后者再引用 `EzTesseract`。这些库不反向依赖 Core。详见 [系统架构](../../docs/Framework.md) 和 [工程依赖](EasyCon.Core.csproj)。

## 目录与职责

| 目录 | 职责 |
|---|---|
| `Capabilities/` | `CapabilitySet` 包含输入、控制台、环境、文件、采集、视觉、OCR、推理和音频端口；`null` 表示该能力不可用 |
| `Hosting/` | `ScriptCompileProfiles.Interactive` 提供编译选项；`ScriptHostAssembler` 统一装配运行能力，返回 `CapabilityLease` |
| `Script/` | `EasyScriptEngine` 从文件或源码创建会话；`EcxExportService` 检查离线兼容性并导出 ECX1 |
| `Runner/` | `EcxVm` 将能力映射为 `EcxHost` 回调，连接桌面解释器与宿主 |
| `Maa/` | 控制器会话、运行协调、识别和原生资源管理 |
| `Flow/` | 保留节点目录和执行器等实现，宿主入口已暂停 |
| `LLM/` | 模型客户端、Agent 编排、工具和 MCP |
| `Config/`、`Logging/`、`Services/` | 配置读写与路径管理、日志及宿主服务接口 |

## 装配并运行脚本

下面的宿主示例接收已准备好的 `ScriptHostContext`。宿主提供输入、采集、控制台等资源，不自行构造 `CapabilitySet`。

```csharp
IScriptEngine engine = new EasyScriptEngine();
IScriptSession session = engine.LoadFile(path, new ScriptHostOptions
{
    Compile = ScriptCompileProfiles.Interactive(labelNames),
    Args = args,
});
if (session.Info.Image is null)
{
    // 向调用方报告 session.Info.Diagnostics，不启动设备。
    return;
}

using CapabilityLease lease = ScriptHostAssembler.Assemble(context);
session.Run(cancellationToken, lease.Capabilities);
```

装配器补齐环境和文件系统，默认启用 OCR 与推理。租约释放自建或接管的资源；宿主若共享传入的引擎，需通过 `BorrowOcr`、`BorrowInference` 或 `BorrowResources` 声明借用，并自行负责释放。

## 执行与导出

桌面解释器直接执行链接后的内存计划。导出时可将同一份 `session.Info` 传给 `EcxExportService.Export`；只有 `Success` 为真时才使用返回的字节，否则查看 `Diagnostics`。能在桌面执行不代表能离线运行。

`Interactive` 默认启用进程缓存；`ezcon compile` 和 `ezcon modules` 另设 `useDiskCache: true` 使用 `obj/`。缓存不决定能否导出。详见 [统一编译链路](../../docs/Pipeline.md) 和 [模块缓存](../../docs/ModuleSystem.md)。