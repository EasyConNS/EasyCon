# VM-Next（VMN1）架构存档与 ECX 虚拟机对比

> 状态：🗄️ 架构存档（实现已回退，不作为现行烧录格式）
>
> 存档背景：VM-Next 曾完整实现并跑通第一阶段/第二阶段对拍测试（RV32I+M 子集、PAD/SYS 自定义域、ECX1 投影器、10B ECX lowering、8B 极简容器，13 项测试全绿），随后经方案评审决定：**MCU 虚拟机不再自研新 ISA，直接导出现行 ECX 定长 10 字节大端指令流**；上位机导出烧录镜像时由 `EcxBytecodeExportService`（生成器 [EcxBytecodeGenerator.cs](../src/EasyCon.Script/Bytecode/Ecx/EcxBytecodeGenerator.cs)）生成原始 ECX 指令流并沿用 `.ecx` 后缀。
> 本文保留 VMN 的完整架构设计、实现期验证得到的经验数据，以及与现有 ECX（VM2 / ECX1）虚拟机的逐项对比，供后续参考。历史代码已删除，不在仓库中保留死实现。

---

## 1. 设计目标

1. **32 位定长寄存器式 ISA**：借鉴 RISC-V RV32I 的指令字布局（R/I/S/B/U/J 六种格式）与 32×32 位通用寄存器，替代 VM1 位压缩变长指令与 ECX 的变长槽寻址。
2. **单一前端、后端投影**：完全复用 ECS 前端与 SSA 优化管线生成 `EcxImage` 执行计划，再由投影器（`VmNextProjector`）映射成 VMN 指令流，不另写一套 ECS 解析器。
3. **自定义手柄域**：把 `A 100`、`A DOWN`、`LS UP,100`、`WAIT` 直接编码为单条 4B 指令（CUSTOM-0），而不是多次通用系统调用。
4. **内置函数原生化**：`RAND` / `TIME` / `AMIIBO` 作为内置函数直达 SYS 域（编号 1 / 2 / 4），不做库函数桩。
5. **纯输出编译期擦除**：`PRINT` / `ALERT` / `BEEP` 不生成任何指令与字符串常量，擦除后做不动点 liveness 死代码消除（避免闭循环 SCC 的非最小不动点残留导致死值没删干净）。

---

## 2. 最终定稿的 8B 极简容器（VMN1）

实现后期废弃了最初的 112B 头 + 4 段表 + 双层 CRC 方案，改为唯一一种 8B 头格式（理由：镜像只在自己提供的设备上跑自己的固件，传输出错重烧即可，无需在容器层做重校验）：

| 偏移 | 宽度 | 字段 | 说明 |
|---|---:|---|---|
| 0 | u16 LE | `text_bytes` | `.text` 指令字节数（不含头） |
| 2 | u16 LE | `data_bytes` | 全局/数据段大小（字节） |
| 4 | u16 LE | `stack_bytes` | 调用栈容量（字节） |
| 6 | u16 LE | `data_init_bytes` | 紧跟在 `.text` 后面的 `.data` 初值字节数 |
| 8 | — | payload | `.text` 全部字节 + `.data` 初值，无魔数、无 CRC、无段表 |

执行器加载规则：
- `.text` 从文件偏移 8 开始，长度 `text_bytes`；入口 PC 固定为 `.text` 偏移 **0**（投影器把入口函数排在最前）。
- 数据 RAM 分为 `[0, data_bytes)` 的全局数据区与紧随其后的 `stack_bytes` 栈区；初值拷贝到数据区前 `data_init_bytes` 字节，其余清零；初始 `sp = data_bytes + stack_bytes`。
- 固定开销从 112B 头版的 **144B**（112 头 + 16 零数据 + 16 哑配置）降到 **8B**。

---

## 3. ISA 与寄存器约定

### 3.1 主操作码（opcode[6:0]）

| opcode | 域 | 说明 |
|---|---|---|
| `0x03` / `0x13` / `0x33` | LOAD / OP-IMM / OP | RV32I 标准访存与整数运算（含 M 扩展 MUL/DIV/REM，funct7=1） |
| `0x23` | STORE | SB/SH/SW |
| `0x37` / `0x17` | LUI / AUIPC | 32 位常量构造与 PC 相对寻址 |
| `0x63` / `0x6f` / `0x67` | BRANCH / JAL / JALR | B-type ±4KB（投影器校验 delta 为 4 的倍数且 ±4094 内），JAL ±1MiB，JALR 清 bit0 |
| `0x73` | SYSTEM | `HALT`（`I(OpSystem, 0, 0, 0, 2)`）用于停机，返回 `VMN_DONE=4` |
| `0x0b` | CUSTOM-0 **PAD** | 手柄与等待域 |
| `0x2b` | CUSTOM-1 **SYS** | 宿主系统调用域 |

### 3.2 PAD 域编码

- 立即数 I-type（`funct3` 区分）：`KEY_TAP=0`（`rs1`=键码 0..33，`imm`=10ms 单位时长）、`KEY_DOWN=1`、`KEY_UP=2`、`WAIT=3`、`STICK_TAP=4`（`rs1` 编码 `(lr<<5)|direction`）、`STICK_SET=5`、`STICK_RESET=6`。
- 寄存器 R-type（`funct7=0x7f` 消歧，与立即数高 7 位冲突隔离）：`KEY_TAP_R`（funct3=0，`rs1`=键码，`rs2`=毫秒）、`WAIT_R`（1，`rs1`=ms）、`STICK_TAP_R`（2）、`STICK_SET_R`（3）。
- 键码沿用 VM1 编号（与 10B ECX 指令的按钮 cmd 编号不同，如 A=3 vs ECX A=4，两套键码需显式映射）。

### 3.3 SYS 域编码

`imm[31:20]` = syscall 编号，`rs1` 为主参数寄存器、`rd` 为结果寄存器：

| 编号 | 名称 | 参数 / 返回 |
|---|---|---|
| 1 | `SYS_RAND` | `rs1` = 上界 max，返回 `[0, max)` |
| 2 | `SYS_TIME` | 无参，返回运行毫秒 |
| 3 | `SYS_IMG_SCORE` | `rs1` = 标签 ID（设计预留，未展开） |
| 4 | `SYS_AMIIBO` | `rs1` = Amiibo 槽位/序号 |
| 5–7 | REBOOT / ARG / ENV | 预留 |

`PRINT` / `ALERT` / `BEEP` 不占编号、不生成指令。

### 3.4 寄存器与变量/调用栈 ABI（实现版）

| 寄存器 | 角色 |
|---|---|
| `x0` (`zero`) | 硬连线 0 |
| `x1` (`ra`) | 返回地址（`JAL ra, func` 写入） |
| `x2` (`sp`) | 栈指针，帧按 8B 对齐向下增长 |
| `x5`–`x7` (`t0`–`t2`) | 表达式/复制/分支临时寄存器 |
| `x8` (`s0`) | 当前函数局部槽基址指针，`s0 = sp + 8` |
| `x10` (`a0`) | 函数返回值寄存器 |

- **变量模型**：ECX 的每个逻辑槽（参数槽、局部 SSA 槽、全局映射槽）落在当前帧的 `s0 + 4*k` 处；`s0+4*k` 的偏移恒为正且小于 12 位有符号立即数上限（512 槽上限内），单条 `LW`/`SW` 即可寻址，无需 `LUI` 拼接。所有值统一为 32 位标量（8 字节 `ecs_value` 宽度降为 4 字节）。
- **栈帧布局**（帧大小 `frameStep` 按 8 字节对齐）：`0(sp)` 保存调用者 `s0`；`4(sp)` 保存本函数的返回地址 `ra`；`8(sp)` 起是局部槽区。
- **传参**：调用方在压入被调方新帧后，把调用方槽 `a+i` 的值拷入新帧的 `8 + (ArgBase+i)*4 (sp)`（与被调方参数槽位置一一对应），随后 `JAL ra, target`。
- **返回地址保存教训（实测抓到的真 bug）**：不能在 `JAL` 之前用 `sw ra, 4(sp)` 保存“本次返回地址”——`JAL` 尚未执行，栈上存的是**更早一层**的旧 `ra`（入口 main 旧 `ra=0` 时，嵌套函数第二次调用后返回 PC=0，陷入死循环）。正确做法是在**被调方函数入口序言** `sw ra, 4(sp)`，此时 `ra` 才是 `JAL` 刚写入的返回地址。
- **返回**：恢复 `t0 = s0 - 8`（新帧基址），从 `4(t0)` 读 `ra`、从 `0(t0)` 读回调用者 `s0`、`sp = t0`，`jalr x0, 0(ra)`；返回值放 `a0`，调用方写回目标槽。入口函数无显式返回时落到 `.text` 末尾统一的 `HALT`。
- **控制流**：条件分支用 `Beq/Bne/Blt/Bge` 直接跳标签（未实现超 ±4KB 自动长分支松弛，越界即报投影错误）；`CmpJ` 比较两槽时先分别 `lw` 到 `t0`/`t1`（若两源槽就是 `t0`/`t1` 曾出现覆盖次序问题，后经临时寄存器交换消除）；`MOD` 使用有符号 `REM`（funct3=6, funct7=1，不是 REMU）。

### 3.5 对齐设计

- 每条指令物理固定 4B，`pc` 必须为 4 的倍数；执行器取指前显式检查 `(pc & 3) != 0` 并拒绝（弥补 `JALR` 的 `target & ~1` 只清 bit0、不清 bit1 的漏洞）。
- 跳转偏移按 `targetOffset - branchByteOffset` 计算，两端都是 4 的倍数，故 B/J 立即数编码右移后低位补 0。
- 栈帧 8B 对齐（满足 64 位访问或硬件 ABI 习惯）；数据段 32 位字寻址。
- 代价：4B 定长令简单指令（如 `KEY_TAP`）与 10B ECX 相比很省，但复杂表达式会因逐槽 `lw/addi/sw` 与临时拷贝膨胀指令条数（见 §6 实测）。

---

## 4. 从 ECX1 执行计划到 VMN 的投影要点

- 输入为 `EcxImage`（`image.Functions` 列表，`Call.Ext` 为函数列表下标），入口函数放最前并固定其机器码位置为 0，其余函数依次排在后面，跳转修复表（Fixup）按字节偏移回填。
- `ConstI` → `Li`（大立即数自动 `LUI` + `Addi`）；二元运算 → `lw t0, slotA` / `lw t1, slotB` / `op` / `sw`。
- `Key`/`KeyTap`/`KeySt` → PAD 域单条指令；动态键码或动态时长走 R 型 PAD。键码在 I 型 `rs1` 仅 5 位（0..31）时，键码 32/33 需走寄存器形式。
- `Rand`/`Time`/`Amiibo` → `SYS 1`/`SYS 2`/`SYS 4`（`Rand(max)` 若参数是常量直接 `li t0,max; sys rs1=t0`）。
- `Print`/`Alert`/`Beep` 在投影阶段整句跳过，再对死掉的纯值指令做不动点 DCE。

---

## 5. 与现有 ECX（VM2 / ECX1）虚拟机对比

| 维度 | 现有 ECX（VM2 / ECX1，`ecs_vm.c` / `EcxInterpreter`） | VM-Next（已回退存档） |
|---|---|---|
| 定位 | PC 与 MCU 同源计划：编译产物即完整整数操作数执行计划，直接解释 | MCU 专用新 ISA，复用前端计划再二次投影 |
| 指令编码 | 定长 4B 指令字 + 可选 EXT 数据字（操作数有 u8 寄存器号，宽立即数走 EXT），PC 以指令条数计 | 定长 4B 字，PC 以字节地址计且必须 4B 对齐，RV32 编码格式 |
| 值类型 | `ecs_value` 8B 带类型（INT/UINT64/DOUBLE/STRING/ARRAY/PTR/STRUCT） | 仅 32 位整数标量，无类型标签，复合类型编译期拒绝 |
| 变量寻址 | 每函数独立 `Slots[N]` 数组（最多 255 槽，索引编码在 A/B/C 字段）+ 全局 `Globals` 表（`LoadG`/`StoreG`） | 栈帧内 `s0 + 4*k` 槽地址，`LW`/`SW` 直访；全局映射到入口帧固定槽或 `.data` |
| 参数窗口 | 统一槽窗口约定：`Ret=0`（R0）、`ArgBase=1`（R1..N）、出站参数从调用方槽窗口深拷贝（COW），`MaxRegisters=255` | 帧内槽偏移约定：参数拷到被调方新帧的 `8+(ArgBase+i)*4(sp)`，临时用 `t0`/`t1` 搬运 |
| 函数调用 | `Call`：`A`=源槽窗口起始、`B`=参数个数、`C`=返回值接收槽（0 表示用 R0，255 表示丢弃）、`Ext`=被调函数在 `image.Functions` 下标 | `JAL ra, func` 一条跳转；参数由编译期展开成 N 次 `lw/sw` 拷贝序列，返回值走 `a0` |
| 返回值 | 被调方写 `nf.Slots[Ret]` 或 `RETURN` 指定槽，调用结束拷回 `C` 指定槽 | 被调方把返回值放进 `a0`，`jalr x0,0(ra)` 后调用方 `sw a0` 存入目标槽 |
| 调用栈 | 独立调用帧栈（`EcsFrame[]` / C VM 的 frame 数组），存槽数组与返回 PC，`image.MaxDepth` 静态预算 | 直接在数据栈 `sp` 上压 8B 帧头（saved s0 + ra）+ 局部槽，`JAL/JALR` 硬件语义，深度只受 `stack_bytes` 限制 |
| 控制流 | 指令下标相对跳转（`Jump`/`BrTrue`/`BrFalse`/`For`/`ForStep`/`ForEnd` 等高层控制指令或 CFG 分支） | RV32 条件分支 B-type（±4KB）+ `JAL x0` 无条件跳转，标签重定位到字节偏移 |
| 循环 | ECX 有高层 `For`/`ForStep` 或 SSA 降级后的比较+分支；`Break`/`Continue` 已是 CFG 跳转 | `For`/`ForStep` 展开为槽加载、`addi +1`、回存、`blt` 边界判断、`jal` 回边，较多次内存往返 |
| 手柄指令 | `Key`/`KeySt`/`StickP*` 等 VM 专有操作码，解释器 switch 分发 | PAD CUSTOM-0 单条 4B（I 型立即数 / R 型寄存器），10ms 立即数单位或 32 位 ms 寄存器 |
| `RAND`/`TIME`/`AMIIBO` | `CallN` 走 syscall 表（`EcsSyscall.Rand/Time/Amiibo`） | 内置直达 `SYS 1/2/4`，不经字符串或原生表查找 |
| `PRINT`/`ALERT`/`BEEP` | 正常执行 `EcsSyscall` 输出（ECX1 离线能力门对 Print/Alert/Beep 标 `McuAvailable=true`，在 `ecs_main.c` 桩上部分为 no-op） | 投影期彻底擦除，连字符串常量与独占死计算都不保留 |
| 容器头 | `ECX1` 魔数 + 版本/特性/函数表/全局表/常量池/调试行号表，变长结构，通常数十至数百字节 | 8B 固定四元组（text/data/stack/data_init 各 u16 LE），入口恒为偏移 0 |
| 体积规律 | 单条指令信息密度高（一次 Add 含三操作数），函数调用与槽拷贝由解释器内部循环完成，字节码条数少 | 定长 4B 但 RISC 风格拆成 load-op-store，一条 ECX 算术常变 3–5 条 VMN 指令（16B vs 4B）；简单按键循环与纯输出擦除场景更紧凑 |
| 固件移植成本 | 已有完整 C VM 与 PC 对拍链；新加 opcode 需改 VM 与反汇编器 | 全新解释器与工具链，虽可直接借 RISC-V 编码但自定义 PAD/SYS 与栈 ABI 仍需自维护 |

**为什么最终放弃 VMN 改走 10B ECX**：
1. 自研 ISA 要维护 C 解释器、C# 汇编器、投影器、键码表、栈 ABI 与 PC/固件两份语义对拍，长期成本高。
2. 实验暴露了大量 ABI 细节坑（`ra` 保存时机、参数槽偏移、`MOD` 有无符号、JALR 对齐清位、条件分支越界松弛），而这些在现行 10B ECX 指令语义里已经明确。
3. 现行 10B ECX 方案已有成熟固件解释器与真实 `.scs` 后缀样本（`人森自动喂饭.scs` 440B/44 条、`火叶邮件复制.scs` 360B/36 条），上位机直接导出 ECX 原始指令流即可烧录，无需另维护一套 MCU 虚拟机；其代价是固定 10B 记录与结构化控制流/全局变量的表达约束（由 `EcxBytecodeGenerator` 在导出前逐项校验）。

---

## 6. 历史实测数据（存档备查）

同一份 10B ECX 原程序（经实验性 10B→VMN 转换器，行为与外部参考 C 解释器逐事件对齐后测量）与 8B 头 VMN 镜像对比：

| 程序 | 10B ECX 原文件 | VMN1 8B 镜像 | 说明 |
|---|---:|---:|---|
| 人森自动喂饭 | 440B（44 条） | 380B（.text 356B + 头 8B + 少量数据） | 含无限循环与嵌套 FOR |
| 火叶邮件复制 | 360B（36 条） | 196B（.text 164B + 头 8B + 24B 数据） | CONFIG 槽初始化后其余全为代码 |

同一 ECS 脚本（含按键循环 + `RAND`/`TIME`/`AMIIBO`）经 ECX1 平铺镜像为 **274B**，VMN1 8B 镜像为 **160B**（8B 头 + 152B `.text`）。注意 10B ECX 对比里 VMN 更小的关键原因是 VMN 不带 10B ECX 每选项多条 `CONFIG` 字槽记录与 10B 记录里的重复 opcode 字节；一旦按 ECX 计划逐指令拆成 RV32 load-op-store，指令条数通常比 ECX 计划条数多 2–4 倍。
