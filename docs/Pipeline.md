# 统一脚本编译链路

> C# 侧单一编译链路：**源码 → Parser → ProjectCompiler（模块图 + lib/ 自动加载）→ 每模块独立编译 →
> 链接后的完整操作数计划**。桌面 SSA 解释器直接解释内存计划；ECX（VMN1）投影器把同一计划
> 编码为 8B 头 + RV32I+M/PAD/SYS 定长指令流（规格见 [VMNext.md](VMNext.md)），
> 由独立的 C99 CVM 在执行测试中运行。SCS（10B ECX）大端定长原始指令流仍由
> `EcxBytecodeExportService` 单独导出。

## 1. 架构

```
源码 ─► Parser ─► ProjectCompiler（模块图 + lib/ 自动加载）
                     │  每模块：InterfaceScopeSynthesizer → Binder → SSA → 优化 → 指令生成
                     ▼
              EcxPipeline.Link ─► EcxImage（内存执行计划）
                     ├─ 桌面：IScriptEngine（EasyScriptEngine）→ EcxVm 桥
                     │        （CapabilitySet 能力装配：输入/控制台/环境/文件/采集/视觉/OCR/推理）
                     │        → SSA 解释器
                     ├─ MCU ：ECX（VMN1）投影器 → .vmn → CVM（仅执行测试，准备移植给 MCU）
                     └─ MCU ：EcxBytecodeExportService → SCS（10B ECX）原始流 → .scs
```
执行面：GUI/CLI 经 `IScriptEngine.FromSource/LoadFile` 得到 `IScriptSession`
（`Info` = CompileResult 诊断/镜像/符号），`Run(token, capabilities)` 以**能力集**
（`EasyCon.Core.Capabilities.CapabilitySet`，宿主 = 能力实例集合，null = 不可用）装配
`EcxHost` 委托与评估桥——能力模型纯属 PC 装配层，VM 核不感知。

`EcsInstruction` 保留完整的整数槽位编号。桌面解释器按函数帧大小分配寄存器，
直接运行链接后的指令。GUI 烧录和固件封装各自编译一次，从本次请求取得的计划导出。
CLI `compile` 独立使用 ECX（VMN1）导出。

ECX（VMN1）导出先做离线诊断，再投影：检查计划可达的图像标签、宿主调用与规格门禁
（32 位整数标量、无复合类型、512 槽上限、立即数/分支偏移范围）。
`PRINT`/`ALERT`/`BEEP` 在投影期整句擦除并做不动点死代码消除；不满足门禁的脚本
返回诊断，不生成字节。桌面执行成功不保证可导出。

入口函数 `<main>` = 依赖模块 `<init:module>` 调用序列按拓扑序前插 `$eval` 本体，
顶层 RETURN 经 r0 透传；`<init>` 承载各模块顶层语句与模块私有全局初始化。

## 2. 关键语义事实

- **lib/ 自动加载**：main 同目录 `lib/*.ecs` 注册为隐式模块（全局可见无 alias；按文件名序，
  跳过显式 import）。编译序由显式边层级 + 同层名序决定，自动边不约束层级；完整导入规则
  （R1–R5/R7）见 `docs/ModuleImportRules.md`；`ezcon init` 生成的项目骨架即该规则的参考布局。
- **同签名跨模块导出**：链接期首匹配遮蔽 + `MD_AMBIGUOUS_EXPORT` 警告（同名同签名函数可共存）。
- **NeedIL 判定**：链接后扫描可达采集洞和存活的 Img 指令，据此设置镜像 NeedIL 标志。
- **Link 纯函数化**：在深拷贝副本上重写——不污染调用方产物，`CompileResult.Artifacts` 可安全
  .ecm roundtrip。
- **FWRITE 句柄 0**：写入 no-op 返回写入长度。
- **EXT 扫描铁律**：EXT 后随字是「数据」，数值可能恰好等于某个操作码——一切线性扫描必须按
  `EcsFormat.WordCount` 步进跳过，否则把数据误读为指令。

## 3. 链接期行为

- **入口装配**：`EcxPipeline.Link` 在深拷贝副本上合并各模块产物并合成 `<main>`（见 §1），
  不污染调用方产物，`CompileResult.Artifacts` 可安全 .ecm roundtrip。
- **死代码消除**：自入口 BFS 调用图，不可达函数体不进镜像并重映射 fid；常量池/原生名表按
  保留函数实际引用压缩重映射（ECS 无间接调用，编码期闭合矩阵保证消除安全）。
- **死存储清扫**（`DeadStoreSweep`）：SSA φ 降级与变量落槽在块边界留下的死 Move/SetVar、
  无人读取的常量物化不进最终镜像——反向活跃性数据流（gen/kill 不动点）判定，
  删除族限无副作用拷贝/物化六指令，use/def 表 fail-closed；配套编码期防线 1：死 φ
  （全函数零读取）不占槽、前驱边不产生副本（`SlotAllocator.AssignSlots` + `EmitEdgeCopies`）。

## 4. 单一事实源落点（改对应知识只动一处）

| 知识 | 落点 |
|------|------|
| 指令格式/EXT 语义/结果槽（PC 计划） | `Bytecode/EcsFormat.cs`（漏登自检） |
| 内置函数能力清单（路由 + 特征位 + MCU 桩可用标记） | `Binding/BuiltinFunctions.Manifest`（`Routes`/`IsIntrinsic` 派生；链接器消费 `FeatureBit`；离线导出消费 `McuAvailable`） |
| ECX（VMN1）规格（容器/ISA/ABI/门禁） | [VMNext.md](VMNext.md)；CVM 实现 `src/EasyCon.Vm/native/vmn_vm.c` |
| 代码线性扫描 | `Bytecode/InstructionScanner.cs`（回调式，链接器各 pass 共享） |
| 缓存键选项 | `CompileOptions.ProductFingerprint()`；产物自检 `ModuleArtifact.IntegrityCheck()` |
| 模块诊断构造 | `DiagnosticBag.FromMessage` |
| 测试基建 | `test/EasyCon.Tests/Support/`（CvmRunner/EcsTestHost/CorpusAssert） |

## 5. 后续项

- **格式 v2**：调用约定寄存器化、Link 三遍合一、模块并行编译未实施，需双端协商升版本。
