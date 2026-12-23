# easycon-ecs-run

ECS 脚本的 **PC TreeWalk 执行**：消费 [`easycon-ecs`](../ecs/README.md) 前端的 `ParseResult`，直接解释 AST——无字节码、无 SSA。这是[双路径执行设计](../../docs/NextGenBytecode.md)的 PC 侧；MCU 精简字节码路径另见该文档。

## 现状：M0–M5 软件范围（PC corpus 13/13 + 多模块 + MCU 精简字节码 C99 VM + 门禁 + 预算）

已支持：变量／常量赋值（含复合赋值）、`FOR`（区间／计数／无限）、`IF`/`WHILE`/`UNTIL`、`BREAK`/`CONTINUE`、按键／摇杆／`WAIT` 事件、`PRINT`/`ALERT`/`BEEP`；数组字面量／下标读写（含复合）／切片／`LEN`／字符串拼接 `&`／`in` 成员／`AMIIBO`／`TIME`（宿主启动以来毫秒，`__TIME__` 同义）；命名函数（含递归；**直接自尾递归经 TRE 复用帧、不受深度守卫限制**，其余递归深度守卫 1024）／结构体（嵌套字段读写）／DOUBLE 宽值／`APPEND`/`INT`/`STRING`／`RAND`（`[0,max)`，默认 100）；多模块项目（`IMPORT` 解析 + 自动导入 + 编译序）；**MCU 精简字节码编码 + C99 VM（确定性子集与 PC TreeWalk 逐条对拍一致）**；**仅 PC**：视觉内建 `FRAME`/`ROI`/`OCR`/`OCR_INIT`/`OCR_CONF`/`@label`（经 `VisionPort` 注入；未注入时返回 `"ERR!!… NOT SUPPORT"` 风格回退，`@label` 报「图像标签匹配器未初始化」）、`JQ(json, query)`、`ENCODE(bytes, type)`；`BEEP` 在 Windows 上调用系统蜂鸣，其他平台静默。`WAIT`/`RAND` 指令必生成不跳过（`WAIT()` 默认 50ms、`RAND()` 默认 max=100；PC Host 用系统熵播种的 splitmix64，C VM 用 libc `rand()`，两路径只保证结果在 `[0,max)`，不再逐值同序列）。

- **作用域**：函数调用压入局部帧，读沿父链回落（可读全局）；赋值按 .NET `BindVariableDeclaration` 语义——已存在的变量（含全局）原地写，新名字在当前作用域声明。
- `PRINT`/`ALERT` 按 .NET 语义**整行原样扫描**：只插值 `$变量`/`_常量`，`&` 作字符串拼接，函数调用样式的文本按字面量打印（`PRINT fact(10)` 输出 `fact(10)`）。
- 事件按 golden 组序输出：`KEY → KEYST → STICK → STICKC → WAIT → AMIIBO → BEEP`。
- **多模块（M3）**：`run_project(main_path)` 按 `docs/ModuleImportRules.md` R1/R2/R3/R7 发现闭包（BFS 去重、路径小写），显式边定 level + 名序编译（main 最后）；跨模块函数／结构体／常量合并到同一环境执行。PC 为合并执行，非 .NET 的 `.eci` 独立编译 + 可见性细粒度（后者留 MCU 链接器 M4）；std/vision 内嵌模块未做（当前夹具不需要）。
- **MCU 精简字节码（M4）**：`compile_mcu(source) -> Image`（AST 直编，无 SSA）。指令集为**寄存器式定长**（每条 4B `[op,a,b,c]`）：每帧寄存器文件 + 共享全局槽 + 数值 Call/Ret（参数拷入 callee 低位寄存器、返回值写回 caller 目标寄存器）+ 字段/下标原地写（读改写链）；`&&`/`||` 短路编译。**唯一字节码执行器是 C99 VM**（Rust 参考 VM 已按用户指令移除），与 PC TreeWalk 在**确定性子集**上 **全 corpus + 多模块 + 400 模糊程序逐条对拍一致**（`tests/c_vm.rs`/`tests/mcu.rs`/`tests/fuzz.rs` 差分；含 RAND/TIME 的脚本只做结构/范围对齐）。门禁在编码期硬拒 PC-only 脚本。syscall 编号稠密追加式：`TIME=1→opcode 61`、`AMIIBO=2→opcode 62`（`lean::syscall::NAMES`/`MAX` 为单一事实源，未分配编号解码即报错）；`PRINT`/`ALERT`/`BEEP` 在 MCU 上省略不发射，`JQ`/`ENCODE` 与视觉内建门禁拒。
- **MCU 二进制 + C99 VM（M4 native）**：`encode`/`decode`（**ECL2 定长 wire**，跳转目标=指令索引）+ `compile_mcu_bytes` / `compile_project_mcu_bytes`；`native/ecs_lean.c` 独立 C99 寄存器式 lean VM（cc -O2 -std=c99 -Wall -Wextra -Werror -lm）。**待移植 MCU**：执行入口已拆为 `load_image(buf, len)` + `run()` + 输出汇——固件从专用 flash 区块读入字节码（内存映射 XIP 或拷入 RAM）直接执行，指令流原地取指不拷贝；`main()` 只是 PC harness（读文件→load_image→run→P/A/E 流）。wire 读取带越界守卫，截断/损坏镜像响亮失败（`c_vm_rejects_truncated_image` 锁定）。
- **尺寸 + 预算（M5）**：定长编码下纯净子集全部 ≤1024B（nested_for 958 最大）；nqueens 算法核心（去 PC-only TIME() 脚手架）748B、解数正确。`compile_mcu_bytes_budget(source, max_bytes)` ROM 预算门禁。硬件烧录交付属设备侧，不在本软件范围。
- **MCU 能力门禁** `check_mcu(unit) -> McuCheck { compatible, blockers }`：按 .NET `BuiltinFunctions.McuAvailable` 单一事实源分类，含识图/OCR/ONNX/音频/FFI/多数文件 syscall、`FRAME`/`ROI`/`OCR`/`OCR_INIT`/`OCR_CONF`、`JQ`/`ENCODE` 的脚本编译期硬拒（仅 PC）；`TIME`/`BEEP` 与 `PRINT`/`ALERT` 在 MCU 可编译（`TIME` 走 syscall，`BEEP` 省略不发射）。`check_mcu` 本身扫所有函数体；`compile_mcu*` 默认先做 AST 优化（含不可达函数剔除），从未调用的 PC-only 函数会在门禁前被裁掉，单独调用 `check_mcu` 或关闭优化时仍可能因未调用的 PC-only 定义而过拒。
- **PC 视觉端口与专用内建**：`src/vision.rs` 定义 `trait VisionPort { frame(x,y,w,h) -> Option<String>; crop(image,x,y,w,h) -> Option<String>; match_label(label) -> Option<i32>; ocr(x,y,w,h,lang) -> Option<String>; ocr_init(lang) -> bool; ocr_confidence() -> i32 }`，`Host` 持有 `pub vision: Option<Box<dyn VisionPort>>`（图像为 base64 PNG；`FRAME` 宽/高≤0 取整帧，`OCR` 默认语言 `chi_sim`，`@label` 返回 0..=100）。解释器内建 `FRAME`（0/4 参）、`ROI`（5 参）、`OCR`（4/5 参）、`OCR_INIT`、`OCR_CONF`；`JQ(json, query)` 基于 `serde_json` 做 `.key`/`[index]` 查询（失败/缺键/坏索引返回 `""`，字符串去引号，其他结果输出紧凑 JSON）；`ENCODE(bytes, type)` 取数组元素低 8 位，`"unicode"` = UTF-16LE、其余（含默认）= UTF-8 lossy。`value.rs::strip_quotes` 支持单/双引号。**装配现状**：公开 `run`/`run_named`/`run_project` 内部构造 `vision: None` 的 `Host` 且 `interp` 模块私有，端口暂无公开注入入口；`nextgen/src/ecs_vision.rs` 的 `EcsVision` 已把端口桥到 `easycon-sense`（`Image`/`TemplateMatcher`/`OcrBackend`，`imglabel/<name>.png`，置信度×100，PNG 编解码），（安装 `libudev-dev`/`libasound2-dev`/`clang` 后 4 项离线测试已通过）。
- **AST 优化管线**（`OptimizeOptions`，PC/MCU 共享，借鉴 .NET SSA 意图但不照抄——无 SSA/CFG/phi）：①保守常量折叠（仅折叠成功且为标量才替换，除零/类型错误原点保留）②结构化死代码消除（常量假分支/零次循环/终止符后语句）③不可达函数剔除（入口调用图 BFS）。**④尾递归消除（TRE）**：仅**直接自尾调用**（`f` 内 `RETURN f(args)`，不含互递归/非尾位），共享检测谓词 `tailcall::self_call_args`、两端各自 lowering——PC 用 `call_user` trampoline（`Flow::TailCall` 重绑参数复用帧），MCU 用「实参求值→move 入参数寄存器→`Jump 0`」（C VM 零改动，`Jump` 已存在）。**语义变化**：被消除的尾调用不再计入 PC `MAX_CALL_DEPTH`(1024) 守卫，失控尾递归从「撞上限报错」变为「持续循环」（与 .NET TRE 及从不设深度上限的 C VM 一致）；深度 <1024 的良构脚本开/关逐位等价。全部 pass 受 `ECS_OPT_DISABLE=1` 总开关与各 flag 控制，opt 开/关 `RunOutput` 等价测试为安全网。
- **未支持的构造响亮报错**（`RunOutput.error`），不静默误跑。单文件 `run` 遇 `IMPORT` 报错（需走 `run_project`）。

## API

```rust
use easycon_ecs_run::run;
let out = run("FOR $i = 1 TO 2\nRCLICK $i\nNEXT");
assert_eq!(out.error, None);
assert_eq!(out.events, vec!["KEY 12 1", "KEY 12 2"]);
```

`run(source)` / `run_named(source, name)` → `RunOutput { stdout, alerts, events, error }`（`stdout`/`alerts`/`events` 均为按序的行 `Vec<String>`）。`run_project(main_path)` 跑多模块项目（发现闭包 + 编译序 + 合并执行）。`run_named_with_options(source, name, &OptimizeOptions)` / `compile_mcu_with_options(source, &OptimizeOptions)` 可显式传优化选项；`OptimizeOptions { constant_folding, dead_code, unreachable_functions, tail_recursion }` 默认全开，`ECS_OPT_DISABLE=1` 为总开关（`optimize_unit`/`optimize_units` 可单独调用）。MCU 侧只编译不执行（执行在 C99 VM / 未来固件）：`compile_mcu(source) -> Result<Image, CompileError>`、`encode`/`decode`/`compile_mcu_bytes`/`compile_project_mcu_bytes`（ECL2 定长 wire）；`compile_mcu_bytes_budget(source, max_bytes)`（ROM 预算门禁）。

## 验证

- `tests/corpus.rs`：对拍 `test/EasyCon.Tests/Bytecode/corpus` 的 `.expected`/`.events`，**13/13**（M0：key_variable / key_events / events；M1：loop_sieve / nested_for / pinned_strings / strings_arrays / amiibo_select；M2：arith / structs / nested_structs / mixed_semantics / wide_values）。
- `tests/semantics.rs`：锁定 parity 关键行为（PRINT 原样扫描、摇杆四向坐标、FOR 闭区间、切片越界、字符串 `in`、AMIIBO 越界静默、递归、结构体嵌套字段、DOUBLE 格式、作用域全局写/局部隔离、APPEND 非变异、循环内 RETURN、数组显示 `, `、未支持构造响亮失败）。
- `tests/caps.rs`：MCU 能力门禁（纯净脚本 compatible；识图/OCR/ONNX/音频/FFI/文件/`@label` 硬拒；嵌套表达式内的 PC-only 调用也被抓）。
- `tests/project.rs`：多模块对拍（复刻 `FullChainVerificationTests` 三夹具：嵌套 lib 依赖 / 双 import 函数调用 / 跨模块结构体；另测显式 IMPORT 与缺失目标报 ECX0113）。
- `tests/mcu.rs`：MCU 路径回归（C99 VM 执行）：门禁负例 + WHILE 回跳回归 + `&&` 短路副作用跳过 + FOR 隐藏计数器（body 改写循环变量不影响迭代）+ wire round-trip（解码重编码后 C VM 执行仍与 PC 一致）+ 尺寸报告。
- `tests/fuzz.rs`：M5 差分模糊——确定性 LCG 生成 400 个纯子集程序（算术/嵌套 FOR/IF/WHILE/短路/函数），C99 VM 与 PC 逐条零分歧。
- `tests/c_vm.rs`：现编 C99 lean VM，全 13 corpus + 多模块项目 C-vs-PC 事件逐条一致，RAND/WAIT 脚本只比对事件数、固定 WAIT 事件与取值范围（`c_vm_matches_pc_on_rand_wait`）；截断镜像响亮拒绝（flash 区块损坏守卫）。
- `tests/rand_wait.rs`：`WAIT`/`RAND` 指令必生成（编译产物含 Wait/Rand opcode）+ RAND 范围/默认/max<0 报错 + WAIT 默认 50ms + PC/C VM RAND/WAIT 结构差分（事件数、固定 WAIT 事件、抽取值范围，含负参数拒绝）。
- `tests/opt_fold.rs` / `tests/opt_dce.rs`：常量折叠/死代码消除的结构断言 + opt 开/关 `RunOutput` 等价网（除零/短路错误原点保留、常量声明序、镜像不增大）。
- `tests/opt_tre.rs`：TRE 结构断言（自尾 Call+Ret → Move+`Jump 0`；非尾位/互递归保留 Call）+ 良构脚本开/关等价 + 深尾递归（5000>1024）TRE 开跑通/关撞上限报错（锁定深度语义变化）+ 自尾调用 arity 校验 + PC/C VM 深尾递归差分（C VM 单帧 `Jump` 循环）。
- `tests/mcu.rs` 含 `budget_gate_and_nqueens_size`：纯净子集 + nqueens 核心 ≤1024B、紧预算拒绝、nqueens 解数正确。
- `tests/time_beep.rs`：`TIME()`/`__TIME__` 与 `Host::time()`、`Host::random()` 范围、`BEEP(freq, duration)` 事件与参数/类型错误、`TIME`/`BEEP` 在 MCU 编译（syscall 1 与 BEEP 省略）及 C VM 的 `TIME` syscall。
- `tests/syscall_abi.rs`：syscall 编号稠密追加（`TIME=1`、`AMIIBO=2`）、每个已分配编号 wire 往返、未分配编号解码拒绝。
- `tests/stdlib_holes.rs`：`JQ` 路径查询/缺键/坏 JSON 返回 `""`、`ENCODE` UTF-8/UTF-16LE/默认与未知格式回退、MCU 门禁拒 `JQ`/`ENCODE`。
- `tests/fib100.rs`：`examples/fib100.ecs`（DOUBLE 累加器求 F(100)）PC 打印值与 f64 独立 oracle 一致、MCU 镜像确认自尾调用消除（`Jump 0`、无自 `Call`）与 wire 往返、C VM 跑通（MCU 省略 PRINT）。
- `src/vision_tests.rs`（单元测试）：无端口时 `FRAME`/`ROI`/`OCR` 的 `"ERR!!… NOT SUPPORT"` 回退与 `@label` 报错，以及注入 mock `VisionPort` 后的内建行为。

```bash
cargo test -p easycon-ecs-run
cargo clippy -p easycon-ecs-run --all-targets -- -D warnings
```
