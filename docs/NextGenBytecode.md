# NextGen ECS 执行架构设计：PC TreeWalk + MCU 精简字节码

状态：**现状规格（2026-12-17 对齐实现）；M0–M5 软件范围已实施**（`easycon-ecs-run`：PC TreeWalk corpus 13/13 + 多模块；MCU 精简字节码编码器 + C99 lean VM（唯一字节码执行器，Rust 参考 VM 已移除），确定性子集/多模块/400 模糊程序 C-vs-PC 差分一致；能力门禁 + budget 门禁；纯净子集含 nqueens 核心 ≤1024B；110 测试全绿）。C VM 待移植 MCU：从专用 flash 区块读入字节码执行（入口已拆为 load_image(buf,len)+run()）。硬件烧录交付（McuBytecodeDelivery）属设备侧，不在本软件范围。设计日期 2026-12-11，方向修订 + 开放点定稿 2026-12-14，现状对齐 2026-12-17（AST 优化管线 + TRE、PC 视觉端口、TIME/BEEP/JQ/ENCODE、ECL2 syscall 编号重排、RAND/TIME 非逐值对齐）。前置：[ecs 前端](../nextgen/ecs/README.md)（`easycon-ecs`，.NET Syntax 移植，100 测试全绿）。本文**取代**上一版"全移植 .NET 管线到 ECX1"的方案 A/B/C——PC 不再走字节码，MCU 改用全新精简格式。正文已按现状对齐。

## 0. 本轮已定方向（决策记录）

| 维度 | 决策 | 含义 |
|---|---|---|
| PC 执行形态 | **树遍历绑定 AST（Rust 版 TreeWalk）** | 不新造 ISA；直接解释绑定后的 AST，与 .NET 侧已定的 TreeWalk 决策同构 |
| MCU 函数模型 | **保留数值 Call/Ret，仅去掉按名分发** | 用户函数仍按索引调用；剥离 L3 原生名表/FFI 按名分发；函数名只留在 PC 侧 |
| 格式 / VM | **全新精简格式 + 新 lean VM** | 现 ECX1 / C ecs-vm 退役或仅留兼容；MCU 字节码与 VM 重新设计 |
| 能力门禁 | **含识图/OCR/ONNX 等 MCU 不支持能力 → 仅 PC** | 编译期硬拒字节码生成，不是运行期降级 |

### 0.1 开放点定稿（2026-12-14，用户拍板）

1. **精简格式裁剪清单（§5.1）：同意**。
2. **MCU 支持能力集（§4）：暂时按提案**（识图/OCR/ONNX/FFI/AUDIO 不支持；key/stick/wait/beep/amiibo/算术/控制流/数组/结构体/宽值 + stdout/FWRITE 支持）。后续可调整。
3. **import 必须支持（含 MCU）**：模块图 + import 解析 + 链接器是**必选项**，不是"若需要"。见 §5.6。
4. **现 ECX1 / C ecs-vm：直接弃用**，不留兼容期。开发期仍可用 .NET EcxInterpreter/现 C VM 作差分 oracle（那是测试参照，不是运行兼容路径）。

**被取代的上一版**：方案 A（全移植 .NET 管线）/B（直编）/C（直编+按需优化）都以"PC 与 MCU 共用 ECX1 字节码"为前提，现已不成立。PC 走 TreeWalk 后，Rust 侧**无需为 PC 移植 SSA/编码器/链接器**，工作量相比上一版大幅下降；只有 MCU 路径需要 codegen，且目标是精简格式。

## 1. 总体架构

```
easycon-ecs 前端（AST + Token[] + 诊断，已有）
        │  ParseResult
        ▼
   共享 Binder（名字解析 / 类型推断 / 重载 / 默认值 / 结构体形状）
        │  BoundProgram（绑定 AST）
        ├──────────────────────────────► PC：TreeWalk 解释器
        │                                  命名函数 · 富值 · 全能力（识图/OCR/ONNX/手柄/音频…）
        │                                  能力经 nextgen primitives 注入
        ▼
   能力门禁（调用图可达性 → 特征位/内建路由判定）
        ├─ 含 MCU 不支持能力 ──► 仅 PC 可执行；编译期拒绝生成字节码（响亮诊断）
        └─ 纯净 ──► MCU 降级编码器 ──► 精简字节码 ──► 新 lean C VM（数值 Call/Ret，无按名分发）
```

- **共享 Binder 是两条路径的唯一公共底座**；分歧点在绑定 AST 之后。Binder 是本轮最大的新增语义工作量（前端 AST 无类型）。有 import 时 Binder 消费的是**解析后的模块图**（多模块 + 接口作用域），不是单个 `ParseResult`（§5.6）。
- PC 路径不经字节码、不做 SSA；MCU 路径只服务纯净脚本。
- 宿主职责不变：`IMPORT` 目标存在性、`__FILE__` 真实目录解析由调用方提供；本设计不做设备通信、不做烧录。

## 2. 共享绑定层（Binder）

- 输入 `ParseResult`，输出 `BoundProgram`：`$eval` 承载顶层语句 + functions + externs + structDefs + imglabels（参照 .NET `Binding/BoundProgram.cs:8-25`、`Binder.cs:121-124`）。
- 职责：名字解析/作用域、**类型推断**、重载决议（按参数个数）、默认值载荷、结构体形状、控制流 break/continue 标签、非 Void 函数全路径返回校验。
- 绑定节点参照 .NET `BoundNodeKind.cs:3-43`（30 种）；表达式带 `ScriptType Type + ConstantValue`；合法算子类型组合表参照 `BoundBinaryOperator`(209)/`BoundUnaryOperator`(49)。
- **内建路由表 + 特征位**（参照 `Symbols/BuiltinFunctions.cs:13-53` Manifest/FeatureBit/BuiltinRoute{Intrinsic,StdlibSource,Syscall,NativeName,FFI}）——这是能力门禁（§4）的数据源。
- 两条路径都消费它：PC 全量；MCU 门禁后的纯净子集。
- 参照工作量：.NET Binding 合计 2741 行（Declarations 265 / Expressions 274 / Calls 279 / Statements 520 + 节点/算子表）。类型推断是主要语义工作量，.NET Binding 是参照物。

## 3. PC TreeWalk 解释器

- 直接解释绑定 AST：**命名函数**（按符号调用）、**富值**（i32/u32/i64/f64/string/array/struct/ptr）、**全部能力**。
- 能力经 nextgen primitives 注入（识图/OCR/ONNX/手柄/音频/文件…），对齐 [NextGenIR](NextGenIR.md) / `run` 的能力模型；不新造 ISA。
- 语义对齐 .NET TreeWalk（GUI/CLI 已统一 TreeWalk 的既定决策）+ S-契约中 PC 相关部分（拷贝/除零/移位/饱和/回绕/真值/越界等）。
- 输出/事件协议与 corpus `.expected`/`.events` 一致（便于对拍）；`PRINT`/`ALERT` 走内嵌 stdlib 源码路由（§6）。
- 不做字节码、不做 SSA。crate 暂名 `easycon-ecs-run`（或并入 `run`，实施时定）。

## 4. 能力门禁（MCU 可编译性判定）

- **MCU 不支持能力集**：识图（`FRAME`/`ROI`/`OCR`/`OCR_INIT`/`OCR_CONF`）、`@label` 图像标签匹配、ONNX/DNN 推理、FFI、AUDIO、`JQ`、`ENCODE`、多数文件 syscall。
- **MCU 支持**：key/stick/wait/rand/time/amiibo + 算术/控制流/数组/结构体/字符串/宽值 + 值 coerce（LEN/APPEND/INT/STRING）专用指令；`TIME`、`AMIIBO` 走 syscall。`PRINT`/`ALERT`/`BEEP` 生成字节码时忽略不发射（参数不求值；PC TreeWalk 照常产出 stdout/alerts/BEEP 事件）。
- 判定：扫描 AST 所有函数体，收集用到的内建/特征位；任一落在不支持集 → **编译期硬拒**"仅 PC 可执行"诊断，不产出字节码。`compile_mcu*` 默认先跑 AST 优化（含不可达函数剔除），从未调用的 PC-only 函数会在门禁前被裁掉；单独调用 `check_mcu` 或关闭优化时仍可能因未调用的 PC-only 定义而过拒。
- 沿用现有 feats 位（IL=0x1 CAPTURE=0x2 FFI=0x4 FILE=0x8 AUDIO=0x20）与 NeedIL/KeyAction 机制；与"带图像识别脚本硬拒脱机"的既定约束一致。
- 门禁是**编译期响亮拒绝**，不是运行期降级；PC 路径不受门禁限制。
- 实测：corpus 13 例全纯净（无识图/OCR/ONNX/FFI），仅 amiibo_select 用 AMIIBO syscall（MCU 支持）；真实例程 guangshu/bdsp 用识图 → 门禁拒、仅 PC；nqueens 纯净递归可下 MCU。

## 5. MCU 精简字节码 + 新 lean VM

### 5.1 相对 ECX1 的裁剪清单

| 去掉 | 保留 |
|---|---|
| L3 原生名表、FFI 按名分发 | 数值 Call/Ret（用户函数）、ARG 窗传参/返回深拷贝 |
| 识图/OCR/ONNX/采集相关指令 | 常量池、结构体表、全局槽 |
| 函数名（仅 PC 侧）、调试块 | 数组/字符串/宽值（UINT64/DOUBLE/PTR）、切片 |
| 模块磁盘缓存（.ecm/.eci）——**import 解析与链接仍保留**（§5.6） | 控制流（Jmp/Jpt/Jpf/ForStep）、事件指令（Wait/Key/Stick/Amiibo） |
| feats 能力降级（MCU 能力固定） | MCU 支持的 L2 syscall（当前 `TIME`、`AMIIBO`；stdout/BEEP 已省略） |

### 5.2 精简容器（已实施：ECL2 寄存器式定长）

- **ECL2**：magic `ECL2`；头 = `num_globals/nconsts/nstructs/nnames/nfuncs` 各 u16；常量池 + 结构体表（字段名/类型名/shape）+ **字段名池**（GetField/SetField 按名索引）+ 函数表（arity u8 / num_regs u16 / ninstr u16 / 定长指令流）。无调试块。
- **指令定长 4B `[op,a,b,c]`**（寄存器式，非栈式）：操作数多为寄存器号 u8；全局/常量/结构体/跳转目标用 u16。**跳转目标=指令索引**（定长无需字节偏移换算，扫描按 4B 步进）。opcode 0–31 基础指令（含 `Rand`=31；17–20=LEN/APPEND/INT/STR 专用，26–29 保留）、32–51 二元（tag 折进 opcode）、56–58 一元、**内建 syscall 范围（编号折进 opcode，`60+num`；稠密追加式：`TIME=1→61`、`AMIIBO=2→62`，`NAMES`/`MAX` 为单一事实源，未分配编号解码即报错）**。
- **`WAIT`/`RAND` 必生成不跳过**：`WAIT n`/`WAIT(n)`/`WAIT()`（默认 50ms）→ `Wait` 指令；`RAND()`（默认 max=100）/`RAND(n)` → `Rand` 指令（结果 `[0,max)`，max==0→0，max<0 运行时错误）。随机源不做跨路径对齐：PC Host 用系统熵播种的 splitmix64（`wrapping_add(0x9E37_79B9_7F4A_7C15)` 后三轮乘移），C VM 用 libc `rand()`；契约只保证结果在 `[0,max)`，双路径差分改比对事件数、固定 `WAIT` 事件与每次抽取值范围，不再逐值相等。`WAIT()` 空参在前端解析为 Call（修复了 `args.drain(1..)` 对空列表的 panic）。
- **内建函数指令形态（值 coerce + WAIT/RAND 专用；TIME/AMIIBO syscall；PRINT/ALERT/BEEP 省略）**：`LEN`/`APPEND`/`INT`/`STRING` 为专用指令（opcode 17/18/19/20：`Op::Len{dst,src}`/`Append{dst,arr,item}`/`Int{dst,src}`/`Str{dst,src}`），与 `WAIT`(21)/`RAND`(31) 一样必生成。syscall 编号稠密追加、从 1 起（`lean::syscall`：`TIME=1`、`AMIIBO=2`、`NAMES=["","TIME","AMIIBO"]`、`MAX=NAMES.len()-1`）：`TIME()`/`__TIME__` → `Op::Syscall{num=1}`（wire opcode 61，写回启动以来毫秒），`AMIIBO` → `Op::Syscall{num=2}`（wire opcode 62）；`61..=60+MAX` 之外解码即报错。`PRINT`/`ALERT` 是控制台输出、`BEEP` 是蜂鸣，MCU 均无对应外设 → **codegen 忽略不发射任何指令**（参数不求值；能力门禁放行，仅 PC TreeWalk 产出 stdout/alerts/BEEP 事件）。`JQ`/`ENCODE` 归 PC-only → 能力门禁硬拒、不产字节码。C VM 保留 case 17–20 语义体，syscall 分发 case 1（TIME，`CLOCK_MONOTONIC` 相对 `run()` 起点毫秒）/case 2（AMIIBO），删除 PRINT/ALERT 输出 sink（`emit_output` 仅发事件）。
- 寄存器分配：params + 命名 locals + FOR 计数器/上界为固定寄存器（永不释放）；表达式临时寄存器语句边界回收；`num_regs≤255`、字段名池≤256、跳转≤65535 条，编译期响亮失败。
- 沿用：位宽硬上限编译期失败、fail-closed 边界校验。来源抽象 `ecs_io`/XIP 零拷贝可沿用（定长指令利于 XIP 随机访问）。
- 取舍：定长 4B 比变长略大（nested_for 958B / nqueens 核心 748B，仍 ≤1024B），换取解码/扫描简单与寄存器式更少指令数。

### 5.3 新 lean C VM

- 参照现 `ecs_vm.c` 裁剪：**无 native/L3 回调、无 feats 降级、更小 arena**；**寄存器帧模型**（每帧 `regs[num_regs]` + ret_dst，全局共享）+ 数值 Call/Ret（参数拷入 callee 低位寄存器、返回值写回 caller 目标寄存器）+ 深度守卫；wait-yield tick 模型沿用。已落地 `native/ecs_lean.c`（C99，读 ECL2）。syscall 分发 `TIME`（1，`CLOCK_MONOTONIC`）/`AMIIBO`（2）；`RAND` 用 libc `rand()`，不在序列上与 PC 对齐。
- budget 门禁（RAM/ROM）沿用 `ci/build-vm.sh` 模式（x86-64 PC 代理口径）。
- 结果码/错误语义保留 MCU 相关子集（ERR_INDEX/ERR_TYPE/ERR_POOL/ERR_STACK 等）。

### 5.4 语义契约

- 保留 S-01..S-21 中 **MCU 相关子集**：拷贝（Move 浅/SetVar 深 COW）、除零停机、移位 &31/&63、D2I 饱和 NaN→0、整数回绕、RDivI=`(a+b/2)/b`、真值 i32!=0、越界 ERR_INDEX、传参/返回深拷贝进 R[1..1+n)、引用计数、pinned 常量串。
- 去掉 L3/FFI/能力降级相关（S-21 的 L3 部分）——MCU 能力固定，无降级。
- S-18 是编号空洞，不臆造语义。
- **FOR 循环变量语义（隐藏计数器）**：范围 `FOR $i = lo TO hi` 用**独立隐藏计数器**驱动迭代，循环变量每轮取计数器快照（`$i = counter`），body 改写 `$i` **不影响迭代序列**；上界入口固定，零迭代留 `$i = lo`，正常结束 `$i = hi`。依据：.NET 把 FOR 变量绑定为**只读**新局部（`Binder.Statements.cs:152` `isReadOnly:true, allowGlobal:false`），body 赋值它在 .NET 是只读编译错误（`Binder.Declarations.cs:188` `ReportReadOnlyVariable`），故合法程序迭代与变量 body 值无关。本实现**有意放宽**为允许 body 写但迭代不受影响（隐藏计数器），对合法程序与 .NET 观察等价；PC TreeWalk 与 MCU codegen 同此语义（`interp.rs` exec_for / `codegen.rs` for_loop）。回归 `tests/mcu.rs::for_loop_variable_writes_do_not_affect_iteration`。
- **AST 优化管线与尾递归消除（TRE）**（PC/MCU 共享，`opt.rs`/`tailcall.rs`）：优化顺序为 常量折叠 → 结构化死代码消除 → 不可达函数剔除；`OptimizeOptions` 各 flag 默认全开，`ECS_OPT_DISABLE=1` 总开关。折叠仅用 `Interp::eval_binary/eval_unary` 折叠字面量标量，除零/类型错误不折叠以保留错误位置；顶层 `_NAME` 常量按执行序内联进后续顶层语句，函数体只做字面量折叠。TRE 仅消除**直接自尾调用** `RETURN f(args)`（共享谓词 `tailcall::self_call_args`；互递归与非尾位不消除）：PC 在 `call_user` 内 trampoline（`Flow::TailCall` 在当前帧求值实参、重绑参数并复用帧，locals 不重置）；MCU 编译为「实参入连续 temps → `Move` 入参数寄存器 `0..arity` → `Jump 0`」（C VM 零改动）。**语义变化**：被消除的尾调用不再受 PC `MAX_CALL_DEPTH`(1024) 限制，失控尾递归变为持续循环（与 .NET TRE 及不设深度上限的 C VM 一致）；深度 <1024 的良构脚本开/关逐位等价。历史进度条目中"FOR 改用循环变量本身作计数器"的描述已被隐藏计数器实现取代，以本节与代码为准。

### 5.5 与现 ECX1 / C VM 的关系

- 现 ECX1 / C ecs-vm **直接弃用，不留兼容期**（本轮拍板）。生产 MCU 路径只认新精简格式 + 新 lean VM。
- **语义 oracle 仍可用**现 .NET `EcxInterpreter` / 现 C VM（跑 ECX）做差分参照——那是开发期测试参照，不是运行兼容路径。新精简格式的语义必须与 ECS 语言语义一致，期望即规格。

### 5.6 模块与 import（PC + MCU 必须支持）

- **import 解析**：按 [ModuleImportRules](ModuleImportRules.md) R1–R7（同目录互见/main 隐式 lib/不传递/跨目录显式/模块名=相对主脚本目录路径/入口目录豁免）；编译序 std→vision→自动 lib/(名序)→显式(语句序)→main（参照 .NET `ModuleGraphBuilder.cs:44-59`）。
- **接口合成**：被导入模块的导出符号（函数/全局/结构体）经接口作用域注入导入方（参照 .NET `InterfaceScopeSynthesizer`）；Binder 据此解析跨模块名字。
- **链接器（MCU）**：把多模块合并为**单一平铺精简镜像**——合并常量池/结构体表/全局槽/函数表，重映射 Call 目标/全局基址/池索引/结构体 sid；入口=HasEval 模块的 `$eval`，`!HasEval && HasInit` 模块 init 的 Call 序列前插进 `$eval`（参照 .NET `EcxLinker.cs:20`）。导出首匹配=遮蔽；结构体同名形状必须一致。
- **PC 与 MCU 共享模块图/接口合成**；分歧只在"PC 绑定后树遍历 / MCU 链接后编码"。
- **磁盘缓存（.ecm/.eci）后置**：先无缓存正确性，再谈内容地址缓存；缓存不是 import 支持的前提。
- 工作量参照：.NET Modules 1194 行 + Resolution 477 行 + Linker 698 行 + ModuleInterface 591 行。这是 import 支持的主要新增量，排在 M3（共享模块图）/M4（MCU 链接）。

### 5.7 PC 能力面：视觉端口与专用内建

- `ecs-run` 定义 `trait VisionPort { frame(x,y,w,h) -> Option<String>; crop(image,x,y,w,h) -> Option<String>; match_label(label) -> Option<i32>; ocr(x,y,w,h,lang) -> Option<String>; ocr_init(lang) -> bool; ocr_confidence() -> i32 }`；`Host` 持有 `pub vision: Option<Box<dyn VisionPort>>`。约定图像为 base64 PNG；`FRAME` 宽/高≤0 取整帧，`OCR` 默认语言 `chi_sim`，`@label` 返回 0..=100 置信度。
- 解释器内建：`FRAME`（0 或 4 参）、`ROI`（5 参）、`OCR`（4/5 参）、`OCR_INIT`、`OCR_CONF` 与 `@label`；未注入端口时返回 .NET 风格 `"ERR!!FRAME NOT SUPPORT"` / `"ERR!!ROI NOT SUPPORT"` / `"ERR!!OCR NOT SUPPORT"`，`@label` 报「图像标签匹配器未初始化」。
- PC 专用内建：`JQ(json, query)`（基于 `serde_json` 的 `.key`/`[index]` 最小路径查询；解析失败/缺键/坏索引返回 `""`，字符串结果去引号、其他结果输出紧凑 JSON）与 `ENCODE(bytes, type)`（`"unicode"` = UTF-16LE，其余（含默认）= UTF-8 lossy，取数组元素低 8 位）；上述视觉内建与 `JQ`/`ENCODE` 均在 `caps.rs` 的 `MCU_UNAVAILABLE`，MCU 编译期硬拒。
- `nextgen/src/ecs_vision.rs` 提供 `EcsVision` 实现，把 `VisionPort` 桥到 `easycon-sense`（`Image`/`TemplateMatcher`/`OcrBackend`，`match_label` 读 `imglabel/<name>.png`、置信度×100，PNG 编解码）；该模块的 4 项离线测试已通过（安装 `libudev-dev`/`libasound2-dev`/`clang` 后）；装配入口尚未接入公开 `run`/`run_project`（它们内部构造 `vision: None` 的 `Host`）。

## 6. 验证策略

1. **corpus 复用**：`.expected`/`.events` 语言无关，直接复用；事件 TSV 协议（KEY/KEYST/STICK/STICKC/WAIT/AMIIBO/BEEP 按标签分组）照搬。
2. **PC TreeWalk** 对 corpus 期望 / .NET TreeWalk。
3. **MCU**：AST → ECL2 精简镜像 → C99 lean VM 实跑（测试内现场 cc 编译）；**差分 oracle** = PC TreeWalk 或 .NET EcxInterpreter（同脚本 .NET 编译→ECX→解释）。
4. **能力门禁负例**：含识图/OCR/ONNX 的脚本必须拒绝字节码生成（guangshu/bdsp 是现成负例）。
5. **体积门禁**：每期记录纯净子集镜像尺寸，对照 §7 基线与 512–1024B 现实。
6. **差分模糊**：种子化随机纯净程序，C VM 镜像 vs PC TreeWalk 双跑差分；发现分歧先写回归再修。
7. **parity 纪律**：新怪癖先写进回归测试再改实现（沿用 ecs 前端 dotnet_parity 纪律）。
8. **stdlib 同步**：stdlib 是内嵌 ECS 源码（.NET `StdLib.cs` StdSource@:7/VisionSource@:66）；PC 全量需要，MCU 纯净脚本用 PRINT 时需 std 的 FWRITE 部分。Rust 侧 include_str! 等价物 + "与 .NET 同源"同步机制，避免漂移。

## 7. 体积基线（沿用实测，HEAD a32ab6f，.NET 全管线 ECX1，stripDebug:true）

探针：`Compilation.CompileSource`（UseDiskCache=false）→ `EcsContainer.WriteImage`。off 档=Optimize:false（跳过 SSA 优化器，链接期 DCE 仍在），是"无 SSA 优化"的乐观代理。单位字节：

| 脚本 | 全优化 | 无优化 | 优化收益 | MCU 可编译 |
|---|---|---|---|---|
| key_variable | 102 | 148 | −31% | ✔ |
| key_events | 118 | 164 | −28% | ✔ |
| events | 150 | 190 | −21% | ✔ |
| amiibo_select | 205 | 245 | −16% | ✔ |
| nested_structs | 256 | 306 | −16% | ✔ |
| loop_sieve | 350 | 480 | −27% | ✔ |
| wide_values | 360 | 482 | −25% | ✔ |
| structs | 380 | 440 | −14% | ✔ |
| strings_arrays | 412 | 474 | −13% | ✔ |
| pinned_strings | 420 | 568 | −26% | ✔ |
| arith | 468 | 564 | −17% | ✔ |
| mixed_semantics | 687 | 883 | −22% | ✔ |
| nested_for | 838 | **1248** | −33% | ✔ |
| nqueens | 986 | **1104** | −11% | ✔ |
| guangshu(裁剪) | 450 | 586 | −23% | ✘ 识图→仅 PC |
| bdsp(裁剪) | 654 | **1942** | −66% | ✘ 识图→仅 PC |

结论：
1. 这是 **.NET ECX1 基线**，作精简格式的尺寸参照；新格式去调试块/名表后应更小。
2. **门禁自然排除最大的识图脚本**（guangshu/bdsp）；MCU 实际只需覆盖 corpus13 + nqueens。
3. 纯净子集无优化时 nested_for(1248)/nqueens(1104) 仍超 1024B → **MCU 仍需优化**（SCCP/常量传播、内联、DCE、常量数组模板），不能纯直编。
4. 全优化纯净子集最大 nqueens 986B，贴近上限无余量；优化目标不是"追平 .NET"而是"纯净子集装得下"。

## 8. 里程碑（修订，双路径）

| 期 | 内容 | 验收 |
|---|---|---|
| M0 | 共享 Binder 最小（标量/全局/常量）+ PC TreeWalk 骨架；内嵌 stdlib | corpus 纯标量（key_variable/key_events/events）PC 对拍绿 |
| M1 | 控制流 + 事件指令 + 数组/字符串/切片 + 能力注入 + 门禁判定 | loop_sieve/nested_for/pinned_strings/strings_arrays/amiibo_select PC 对拍绿 |
| M2 | 函数（命名调用）+ 结构体 + 宽值 + Conv 全表 | arith/structs/nested_structs/mixed_semantics/wide_values → corpus 13/13 PC 对拍绿 |
| M3 | 模块图 + import 解析 + 接口合成 + 编译序（共享，§5.6） | PC 跑 FullChain 多模块项目对拍绿 |
| M4 | MCU 精简格式编码器 + 新 lean VM + 数值 Call/Ret + 链接器（合并模块）+ 门禁落地 | corpus 纯净子集 + 多模块 MCU 实跑对拍绿（差分 .NET oracle）；门禁负例拒绝 |
| M5 | 体积优化（按需）+ budget 门禁 + 差分模糊 | 纯净子集 ≤1024B；fuzz 零分歧 |

- **PC 路径 M0–M2 即可用**（corpus 无 import）；M3 补 import 后 PC 可跑真实多模块例程。MCU 路径 M4 起步。SSA/优化按需，不预先全额移植。
- **import 是必选项**（本轮拍板）：模块图/接口合成 M3 共享落地，MCU 链接器 M4 落地；磁盘缓存后置。

**进度（2026-12-14）：M0–M3 已落地，PC 路径 corpus 13/13 + 多模块**——`nextgen/ecs-run`（PC TreeWalk，`unsafe_code = "forbid"`，dep 仅 easycon-ecs）corpus 全 13 脚本对拍绿（M0：key_variable/key_events/events；M1：loop_sieve/nested_for/pinned_strings/strings_arrays/amiibo_select；M2：arith/structs/nested_structs/mixed_semantics/wide_values）+ 18 项语义锁定 + 4 项 MCU 能力门禁 + 4 项多模块项目测试，共 29 项；clippy `-D warnings`/fmt 干净。M2 新增命名函数（递归，深度守卫 1024）/结构体（嵌套字段读写、struct 字段递归默认初始化）/DOUBLE 宽值/APPEND/INT/STRING；作用域按 .NET `BindVariableDeclaration`（读沿父链、已存在变量原地写含全局、新名字当前作用域声明）。`check_mcu` 门禁按 .NET `BuiltinFunctions.McuAvailable` 分类（识图/OCR/ONNX/音频/FFI/文件硬拒；扫所有函数体，调用图可达性细化留 M4）。M3 新增多模块：`modules.rs` 按 `docs/ModuleImportRules.md` R1/R2/R3/R7 BFS 发现闭包（canonicalize 小写去重）+ 显式边 level（环检测 ECX0112）+ 名序编译序（main 最后）；`run_project` 跨模块合并函数/结构体/常量执行，对拍 `FullChainVerificationTests` 三夹具 + 显式 IMPORT/缺失目标 ECX0113。PC 为合并执行（非 .eci 独立编译/可见性细粒度，留 MCU 链接器）；std/vision 内嵌未做（夹具不需要）。M4 首段（Rust 参考 VM）：`lean.rs` 精简指令集（**寄存器式定长** + 共享全局槽 + 数值 Call/Ret + 字段/下标读改写链 + 短路 `&&`/`||`）、`codegen.rs` AST 直编（无 SSA，门禁前置）、`leanvm.rs` 参考 VM（与 PC 共用 Value/Host/算术助手）；`compile_mcu`/`run_mcu`/`run_project_mcu`，全 corpus + 多模块与 PC TreeWalk 差分逐条一致（`tests/mcu.rs`）。修复两处 codegen bug：WHILE 缺回跳（体只跑一次）、`&&`/`||` 未短路（Bool operand 报错）。M5 首段（差分模糊）：`tests/fuzz.rs` 确定性 LCG 生成 400 纯子集程序（算术/嵌套 FOR/IF/WHILE/短路/函数），PC 与 MCU 零分歧；模糊暴露并修复 PC TreeWalk FOR 语义偏差——原用隐藏局部计数器，改为循环变量本身即计数器（对齐 .NET 通用 FOR 路径与 MCU codegen：body 改写循环变量会影响迭代；上界入口固定）。M4 native 落地：`encode.rs` ECL2 寄存器式定长二进制（常量池/结构体定义/字段名池/函数字节码，跳转目标=指令索引）+ `native/ecs_lean.c` C99 寄存器式 lean VM（cc -O2 -std=c99 -Wall -Wextra -Werror -lm，deep-copy 值语义/寄存器帧数值 Call/Ret/字段下标读改写/struct 默认初始化/短路/utf16 LEN/G15 风格 double 显示，P/A/E 输出按 golden 组序）；`tests/c_vm.rs` 测试内现编 C VM，全 13 corpus + 多模块项目 C-vs-PC stdout/alerts/events 逐条一致。M5 落地：`compile_mcu_bytes_budget` ROM 预算门禁；定长编码下纯净子集全部 ≤1024B（nested_for 958 最大），nqueens 算法核心（去 PC-only 的 TIME() 计时脚手架）748B 且解数正确（92 / 2,10,4,40,92,352,724），无需优化_pass；差分模糊扩到 C VM（400 程序 C-vs-PC 零分歧）。硬件烧录交付属设备侧（docs/McuBytecodeDelivery.md），不在本软件范围。

**进度（2026-12-15）：MCU 指令集改寄存器式定长（ECL1→ECL2）**——按用户指令把栈式变长 ECL1 全面改为**寄存器式定长 4B `[op,a,b,c]`**：`lean.rs` Op 改寄存器操作数（FuncCode 增 num_regs，Image 增字段名池 names）、`codegen.rs` 寄存器分配（固定寄存器=params+命名 locals+FOR 计数器/上界永不释放，表达式临时语句边界回收，num_regs≤255）、`encode.rs` ECL2 定长 wire（跳转=指令索引）、`leanvm.rs` 寄存器帧 VM（Call 拷参入 callee 低位寄存器/Ret 写回 caller 目标寄存器）、`native/ecs_lean.c` 同步寄存器式重写。修复函数局部寄存器遮蔽全局 bug（collect_names 排除已声明全局，保持 LoadG/StoreG）。Rust 参考 VM 与 C99 VM 均与 PC TreeWalk 全 corpus + 多模块 + 400 模糊程序逐条对拍一致；41 测试绿，clippy `-D warnings`/fmt 干净。定长尺寸仍全部 ≤1024B（nested_for 958 / nqueens 核心 748）。

**进度（2026-12-15）：移除 Rust 参考 VM，C99 VM 为唯一字节码执行器**——按用户指令删除 `leanvm.rs` 及 `run_mcu`/`run_mcu_bytes`/`run_project_mcu` API（MCU 侧只编译不执行：`compile_mcu*`/`encode`/`decode` 保留）；差分测试全部改走 C99 VM（`tests/common` 共享现编/执行助手，`tests/mcu.rs` 保留 codegen 回归 + wire round-trip + 预算/nqueens，corpus/多模块差分归 `tests/c_vm.rs`，模糊只留 400 程序 C-vs-PC）。C VM 面向 MCU 移植整理执行入口：拆为 `load_image(buf, len)` + `run()` + `emit_output()`，固件从专用 flash 区块读入字节码（XIP 内存映射或 RAM 副本）直接执行，指令流原地取指；wire 读取加越界守卫（截断/损坏镜像响亮失败，`c_vm_rejects_truncated_image` 锁定）。44 测试绿，clippy `-D warnings`/fmt 干净。

**进度（2026-12-15）：examples 全量 MCU 可编译性扫描 + PC TreeWalk 递归作用域修复**——对仓库根 `examples/` 16 个入口逐个跑门禁+编译+C VM 差分：4 个直接可编译（arr测试 103B / 推送测试 132B / 光速过帧v1.4 602B / BDSP图鉴过帧v2.1 2118B 超 1024B 预算）；import测试/main.txt 与 ZA刷头目利欧路/main.ecs 的 IMPORT 路径写法过时（`IMPORT "MATH.ecs"` 应为 `"lib/MATH.ecs"`，.NET R2 同语义报错），修正路径后 import测试可编译（ZA 另被 @ZA选择精灵 视觉门禁拒）；nqueens_bitwise.ecs 因 stdlib 未内嵌（TIME() 未知函数）编译失败，TIME→0 模拟 MCU 降级后可编译（817B）。差分暴露 PC TreeWalk 真 bug：`call_user` 把 callee 作用域压到调用者活栈上（动态链），callee 对同名局部赋值会原地覆盖 caller 局部（递归位运算 nqueens 的 `$avail` 被覆盖→分支丢失，PC=2 vs C VM=4）。修复：函数帧词法隔离，callee 只见 `[global, local]`（对齐 .NET BindVarExpression/BindVariableDeclaration 词法绑定与 C VM 每帧寄存器），`recursive_same_named_locals_are_frame_private`/`callee_cannot_read_caller_locals` 锁定。修复后 6 入口 C==PC 全一致，46 测试绿，clippy/fmt 干净。

**进度（2026-12-15）：内建函数调用 syscall 化（仅 WAIT/RAND 保留专用指令）**——按用户指令把 MCU 指令集里除 `WAIT`/`RAND` 外的内建函数调用（LEN/APPEND/INT/STRING/AMIIBO/BEEP/PRINT/ALERT）从各自命名指令统一改为 `Op::Syscall{num,a,b,c}`：wire opcode=`60+num`（编号折进 opcode，与二元/一元 tag 同手法），a/b/c 操作数布局逐号沿用旧指令（值返回 1–4 写 R[a]，void 5–8 发输出），故**零码量增长**（各例字节数不变：arr 103 / 推送 132 / 光速 602 / BDSP 2118 / nqueens 核心 817）。`lean.rs` 删 8 个 Op 变体增 `Syscall` + `syscall` 编号模块（lib 导出）；`codegen.rs` 8 处发射点改 `Syscall`；`encode.rs` 删 8 opcode 增 `SYSCALL_BASE=60` 范围编解码（17–20/26–29 保留）；`native/ecs_lean.c` 删 case 17–20/26–29 增 `op 61–68` 按 `op-60` 分发同一组语义体。新增 `builtins_are_syscalls_except_wait_rand` 锁定编号集合 + WAIT/RAND 仍专用。全 corpus + 多模块 + 400 模糊 C-vs-PC 逐条一致，6 examples 入口 C==PC 全 YES，47 测试绿，clippy `-D warnings`/fmt 干净。

**进度（2026-12-15）：内建指令形态再调整（值 coerce 还原专用 / BEEP 门禁拒 / PRINT/ALERT 忽略）**——按用户指令修订上一条 syscall 化方案：①`LEN`/`APPEND`/`INT`/`STRING` 还原为专用指令（opcode 17/18/19/20，`Op::Len/Append/Int/Str`），不再走 syscall；②`BEEP` 同识图归 PC-only，`caps.rs` 移入 MCU_UNAVAILABLE → 编译期硬拒；③`PRINT`/`ALERT` 生成 MCU 字节码时忽略不发射指令（MCU 无控制台；门禁仍放行，PC TreeWalk 照常输出）；④`AMIIBO` 未提及 → 保持唯一 syscall（num=5，opcode 65）。`lean.rs` 还原 4 个 Op 变体、`syscall` 模块仅留 `AMIIBO=5`；`codegen.rs` call_expr 4 处还原专用 Op、StmtKind::Call 的 print/alert 改 `Ok(())` 忽略、删 beep 分支；`encode.rs` 还原 OP_LEN/APPEND/INT/STR=17/18/19/20 编解码（26–29 保留，syscall 范围守卫不变）；`native/ecs_lean.c` 还原 case 17–20、syscall 仅留 case 5、删 Lines/lines_push/g_print/g_alert 与 P/A 输出（emit_output 仅事件，组序 0–5）。**差分契约随之改为 events-only**：MCU 不再产 stdout/alerts，C-vs-PC 差分（corpus/多模块/wire round-trip/400 模糊）改比对事件流；控制流回归与 RAND 序列改用 `WAIT` 事件作可观测值通道（WAIT 是保留专用指令），nqueens 解数改 PC 路径验证 + C VM 跑通事件一致。`builtins_are_syscalls_except_wait_rand` 重写为 `mcu_builtin_instruction_shapes`（4 值 coerce 专用 + AMIIBO 唯一 syscall + print/alert-only 脚本仅 Halt + BEEP 门禁拒）；caps 测试 BEEP 移入拒绝集。PRINT/ALERT 忽略使镜像缩小（arr 91 / 推送 49 / 光速 559 / BDSP 2016 / import-fixed 103 / nqueens 核心 511）。全 corpus + 多模块 + 400 模糊 C-vs-PC 事件逐条一致，6 examples 入口 C==PC(events) 全 YES，47 测试绿，clippy `-D warnings`/fmt 干净。

**进度（2026-12-17）：AST 优化管线 + 尾递归消除（TRE，借鉴 .NET SSA 意图但不照抄）**——`opt.rs` 落地 PC/MCU 共享的 AST 优化管线（无 SSA/CFG/phi）：①保守常量折叠（仅折叠成功且为标量才替换，除零/类型错误原点保留；顶层 `_NAME` 字面量常量按执行序内联进后续顶层语句，函数体仅字面量折叠不做跨调用序内联）②结构化死代码消除（常量假分支/零次 FOR/RETURN·BREAK·CONTINUE 终止符后语句，hoisted 声明除外）③不可达函数剔除（入口调用图 BFS，ECS 无间接调用故静态图闭合）。全部受 `OptimizeOptions` 各 flag + `ECS_OPT_DISABLE=1` 总开关控制，opt 开/关 `RunOutput` 等价测试为安全网（`tests/opt_fold.rs`/`opt_dce.rs`）。**④TRE**：仅**直接自尾调用**（`f` 内 `RETURN f(args)`；互递归/非尾位如 `RETURN f(x)+1` 不消除），共享检测谓词 `tailcall::self_call_args`、两端各自 lowering——PC `call_user` trampoline（新增 `Flow::TailCall`，本帧求值实参后重绑参数复用帧，穿透任意循环嵌套；不重置 locals，帧复用同 .NET）；MCU `codegen` 把尾 Call+Ret 换成「`arg_block` 实参求值入连续 temps→`Move` 入参数寄存器 0..arity→`Jump 0` 回函数入口」，**C VM 零改动**（`Jump` 已存在，单帧循环不增堆帧）。gated by `OptimizeOptions.tail_recursion`（默认开）+ `tre_enabled()`。**语义变化（已记录于 README/opt.rs）**：被消除的尾调用不再计入 PC `MAX_CALL_DEPTH`(1024) 守卫——失控尾递归从「撞上限报错」变为「持续循环」（与 .NET TRE 及从不设深度上限的 C VM 一致，反而消解了原先 PC 报错/C VM 跑通的深度不对称）；深度 <1024 的良构脚本开/关逐位等价，等价网排除撞上限脚本。`tests/opt_tre.rs` 8 项：结构断言（自尾→Move+Jump0/无自 Call；非尾位/互递归保留 Call）+ 良构开/关等价 + 深尾递归 5000>1024 开跑通/关撞上限报错 + 自尾 arity 校验 + PC/C VM 深尾递归差分（C VM 单帧 Jump 循环）。PC 比较用大栈线程跑 TRE-off 原生递归基线（debug 解释器帧大，属测试 harness 问题而非产品问题）。全 ecs/ecs-run 测试绿（含 opt_tre 8），clippy `-D warnings`/fmt 干净。

**进度（2026-12-17）：TIME/BEEP/JQ/ENCODE、PC 视觉端口、syscall ABI 重排、RAND/TIME 非逐值对齐**——（1）新增内建：`TIME()`/`__TIME__`（宿主启动以来毫秒；MCU 走 `TIME` syscall）、`BEEP(freq,duration)`（PC 记录 `BEEP` 事件 + Windows 平台蜂鸣，其他平台静默；MCU 改为 codegen 省略、门禁放行，取代先前"BEEP 门禁拒"）、`JQ(json,query)` 与 `ENCODE(bytes,type)`（仅 PC，MCU 门禁拒）；`value.rs` `strip_quotes` 支持单/双引号；`ecs-run` 新增 `serde`/`serde_json` 依赖，`unsafe_code` 由 `forbid` 改 `deny`（仅 `platform.rs` Win32 `Beep` 放行）。（2）ECL2 syscall ABI：编号稠密追加且不复用，从 1 起：`TIME=1→opcode 61`、`AMIIBO=2→opcode 62`（原 `AMIIBO=5→65`）；`NAMES`/`MAX` 为单一事实源，解码守卫 `61..=60+MAX`，未分配编号报错；C VM `ECS_SYS_TIME=1`、`ECS_SYS_AMIIBO=2`、`ECS_SYSCALL_MAX=2`，TIME 用 `CLOCK_MONOTONIC`。新增 `tests/syscall_abi.rs` 锁定编号稠密性、wire 往返与非法编号拒绝。（3）RAND/TIME 跨路径不再对齐：PC Host 由固定种子 LCG 改为系统熵播种的 splitmix64，C VM `RAND` 改用 libc `rand()`；差分测试（`tests/c_vm.rs`、`tests/rand_wait.rs`）改为校验事件数、固定 WAIT 事件与每次抽取值范围。（4）视觉端口：`ecs-run/src/vision.rs` 定义 `VisionPort`（`frame`/`crop`/`match_label`/`ocr`/`ocr_init`/`ocr_confidence`），`Host.vision` 可注入；解释器新增 `FRAME`/`ROI`/`OCR`/`OCR_INIT`/`OCR_CONF`，无端口回退 `"ERR!!… NOT SUPPORT"`；`caps.rs` 将 `FRAME`/`ROI`/`OCR`/`OCR_INIT`/`OCR_CONF` 加入 `MCU_UNAVAILABLE`；`nextgen/src/ecs_vision.rs` 用 `easycon-sense` 实现 `EcsVision`（4 项离线测试已通过，装配入口尚未接入公开 run API）。（5）测试新增 `opt_fold`/`opt_dce`/`opt_tre`/`fib100`/`stdlib_holes`/`syscall_abi`/`time_beep`/`vision_tests`；`cargo test --locked -p easycon-ecs-run` 110 项全绿。

## 9. 风险与开放问题

已定稿（§0.1）：裁剪清单、MCU 能力集（暂行）、import 必选、ECX1 直接弃用。剩余风险：

1. **Binder 类型推断工作量**：共享底座，两条路径都依赖；前端 AST 无类型，是 M0–M2 主要语义工作量。
2. **模块系统工作量（import 必选）**：模块图/接口合成/链接器是新增量（§5.6，参照 .NET ~2.9K 行），M3/M4 落地；导入规则 R1–R7 与编译序是格式外契约，必须对齐。
3. **新 lean VM 语义锁步**：必须与 .NET oracle 差分一致；S-契约 MCU 子集逐条对齐。
4. **体积**：纯净子集无优化仍超 flash（§7），优化（SCCP/内联/DCE/数组模板）需在 M4–M5 落地；真直编比 off 档更大，M4 落地后立即复测。
5. **stdlib 源码同步**：避免两份 stdlib 漂移（§6.8）。
6. **烧录通道未实施**：MCU 产物在 McuBytecodeDelivery 落地前只能对拍验证，无法真机验收。
7. **陈旧文档**：VM2.md §5"ECX2"、C 源码头部"ECSC v2"、EcsOpcode.cs 个别注释与代码不符，实施期以代码+对拍为准；顺手修文档另开提交。
