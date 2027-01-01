# ECX（VMN1）规格

> 状态：✅ 现状规格（.NET 与 Rust 两侧编译器库共同输出的 MCU 字节格式）。
>
> ECX（VMN1）原样沿用存档规格的 8B 极简容器、RV32I+M + PAD/SYS 指令域与寄存器/栈 ABI；编译字节时仍对原始脚本有限制，不满足限制的脚本禁止生成。桌面执行继续使用 .NET SSA 解释器与 Rust TreeWalk 解释器，两侧均不调用 CVM；仓库内仅保留一份独立的 ECX（VMN1）CVM 作为准备移植给 MCU 的执行器，用于执行测试。SCS（10B ECX）大端定长原始指令流作为 GUI 离线烧录链路的独立导出保留（见 [EcxBytecodeGenerator.cs](../src/EasyCon.Script/Bytecode/Ecx/EcxBytecodeGenerator.cs)）；两侧 CLI 的 `ezcon compile` 均输出 ECX（VMN1）（默认 `同名.vmn`），由 `Vmn1AstEmitter`（.NET）与 `vmn.rs`（Rust）两套同构栈机编码器保证同一源码逐字节一致。

---

## 1. 设计目标

1. **32 位定长寄存器式 ISA**：借鉴 RISC-V RV32I 的指令字布局（R/I/S/B/U/J 六种格式）与 32×32 位通用寄存器。
2. **单一前端、后端投影**：复用 ECS 前端生成执行计划，再投影成 VMN 指令流，不另写 ECS 解析器。.NET 侧复用现有 SSA/链接 IR，Rust 侧复用 `easycon-ecs` 前端与 `easycon-ecs-run` 编译管线。
3. **自定义手柄域**：`A 100`、`A DOWN`、`LS UP,100`、`WAIT` 直接编码为单条 4B 指令（CUSTOM-0）。
4. **内置函数原生化**：`RAND` / `TIME` / `AMIIBO` 直达 SYS 域（编号 1 / 2 / 4），不做库函数桩。
5. **纯输出编译期擦除**：`PRINT` / `ALERT` / `BEEP` 不生成任何指令与字符串常量，擦除后做不动点 liveness 死代码消除（避免闭循环 SCC 的非最小不动点残留导致死值没删干净）。

---

## 2. ECX（VMN1）8B 极简容器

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
- 固定开销 8B。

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

- 立即数 I-type（`funct3` 区分）：`KEY_TAP=0`（`rs1`=键码 0..31，`imm`=10ms 单位时长）、`KEY_DOWN=1`、`KEY_UP=2`、`WAIT=3`、`STICK_TAP=4`（LS，`rs1` 为方向码 0..8，`imm`=10ms 单位时长）、`STICK_SET=5`（LS，`rs1` 为方向码 0..8）、`STICK_RESET=6`（`rs1`=side，回中坐标 `(128,128)`）。
- 寄存器 R-type（`funct7=0x7f` 消歧，与立即数高 7 位冲突隔离）：`KEY_TAP_R`（funct3=0，`rs1`=键码，`rs2`=毫秒）、`WAIT_R`（1，`rs1`=ms）、`STICK_TAP_R`（2，`rd` 字段为 5 位立即数 side(0/1)、`rs1`=存 `(x<<8)|y` 的寄存器、`rs2`=存毫秒时长的寄存器）、`STICK_SET_R`（3，`rd` 字段为立即数 side(0/1)、`rs1`=存 `(x<<8)|y` 的寄存器）。
- 键码沿用 VM1 `GamePadKey` 编号：`Y=1 B=2 A=3 X=4 L=5 R=6 ZL=7 ZR=8 MINUS=9 PLUS=10 LCLICK=11 RCLICK=12 HOME=13 CAPTURE=14`；HAT `TOP=16..TOP_LEFT=23`；摇杆 `LS=32 RS=33`（`StickSet` side：0=L, 1=R）。I 型 `rs1` 仅 5 位（0..31），键码 32/33 需走寄存器形式。摇杆坐标 ∈ [0,255]，回中 (128,128)；方向→坐标换算：方向码 0..8 依次对应 `(128,0)/(255,0)/(255,128)/(255,255)/(128,255)/(0,255)/(0,128)/(0,0)/(128,128)`，I 型由 VM 内方向表换算，R 型由编译器换算后打包 `(x<<8)|y`。任意 0..255 坐标与 RS（side=1）经 R 型投影，RS 或任意坐标不使用 I 型（避免 5 位 `rs1` 溢出）。

### 3.3 SYS 域编码

`imm[31:20]` = syscall 编号，`rs1` = 主参数寄存器、`rd` = 结果寄存器：

| 编号 | 名称 | 参数 / 返回 |
|---|---|---|
| 1 | `SYS_RAND` | `rs1` = 上界 max，返回 `[0, max)` |
| 2 | `SYS_TIME` | 无参，返回运行毫秒 |
| 3 | `SYS_IMG_SCORE` | `rs1` = 标签 ID（设计预留，未展开） |
| 4 | `SYS_AMIIBO` | `rs1` = Amiibo 槽位/序号（CLI 宿主与 PC 一致仅接受 0–19，越界忽略） |
| 5–7 | REBOOT / ARG / ENV | 预留 |

`PRINT` / `ALERT` / `BEEP` 不占编号、不生成指令。

### 3.4 寄存器与变量/调用栈 ABI

| 寄存器 | 角色 |
|---|---|
| `x0` (`zero`) | 硬连线 0 |
| `x1` (`ra`) | 返回地址（`JAL ra, func` 写入） |
| `x2` (`sp`) | 栈指针，帧按 8B 对齐向下增长 |
| `x5`–`x7` (`t0`–`t2`) | 表达式/复制/分支临时寄存器 |
| `x8` (`s0`) | 当前函数局部槽基址指针，`s0 = sp + 8` |
| `x10` (`a0`) | 函数返回值寄存器 |

- **变量模型**：每个逻辑槽（参数槽、局部槽、全局映射槽）落在当前帧的 `s0 + 4*k` 处；`s0+4*k` 的偏移恒为正且小于 12 位有符号立即数上限（512 槽上限内），单条 `LW`/`SW` 即可寻址，无需 `LUI` 拼接。所有值统一为 32 位标量（无类型标签），复合类型编译期拒绝。
- **栈帧布局**（帧大小 `frameStep` 按 8 字节对齐）：`0(sp)` 保存调用者 `s0`；`4(sp)` 保存本函数的返回地址 `ra`；`8(sp)` 起是局部槽区。
- **`stack_bytes` 预算**：容器头 `stack_bytes` 为 `u16`（≤65535）。编译器按最多 1024 层活动帧估算数据栈容量（调用图按深度预算松弛，含递归回边），超界时二分收缩深度预算使 `stack_bytes` 落入 `u16`；ECX（VMN1）无 TCO trampoline，超出分配数据栈的原生递归在 CVM 中表现为内存越界错误。
- **传参**：调用方在压入被调方新帧后，把调用方槽 `a+i` 的值拷入新帧的 `8 + (ArgBase+i)*4 (sp)`（与被调方参数槽位置一一对应），随后 `JAL ra, target`。
- **返回地址保存**：在**被调方函数入口序言**执行 `sw ra, 4(sp)`；不能在 `JAL` 之前用 `sw ra, 4(sp)` 保存“本次返回地址”，那时栈上存的是上一层旧 `ra`。
- **返回**：恢复 `t0 = s0 - 8`（新帧基址），从 `4(t0)` 读 `ra`、从 `0(t0)` 读回调用者 `s0`、`sp = t0`，`jalr x0, 0(ra)`；返回值放 `a0`，调用方写回目标槽。入口函数无显式返回时落到 `.text` 末尾统一的 `HALT`。
- **控制流**：条件分支用 `Beq/Bne/Blt/Bge` 直接跳标签（未实现超 ±4KB 自动长分支松弛，越界即报投影错误）；两槽比较先分别 `lw` 到临时寄存器；`MOD` 使用有符号 `REM`（funct3=6, funct7=1，不是 REMU）。

### 3.5 对齐设计

- 每条指令物理固定 4B，`pc` 必须为 4 的倍数；执行器取指前显式检查 `(pc & 3) != 0` 并拒绝（弥补 `JALR` 的 `target & ~1` 只清 bit0、不清 bit1 的漏洞）。
- 跳转偏移按 `targetOffset - branchByteOffset` 计算，两端都是 4 的倍数，故 B/J 立即数编码右移后低位补 0。
- 栈帧 8B 对齐；数据段 32 位字寻址。

---

## 4. 投影与脚本门禁

- 入口函数排在最前并固定其机器码位置为 0，其余函数依次排在后面，跳转修复按字节偏移回填。
- 常量 → `LUI`/`ADDI` 构造；二元运算 → `lw t0, slotA` / `lw t1, slotB` / `op` / `sw`。
- 整除 `\`（RoundDiv）→ 与 PC 一致的 `(a + b / 2) / b`：`lw t0, a` / `lw t1, b` / `t2 = t1 / 2` / `t0 = t0 + t2` / `t0 = t0 / t1` / `sw`。
- 手柄语句 → PAD 域单条指令；动态键码或动态时长走 R 型 PAD。
- `Rand`/`Time`/`Amiibo` → `SYS 1`/`SYS 2`/`SYS 4`。
- `Print`/`Alert`/`Beep` 在投影阶段整句跳过，再对死掉的纯值指令做不动点 DCE。
- **禁止生成**：不满足 32 位整数标量、无复合类型（字符串/数组/结构体/宽数值）、512 槽上限、立即数/分支偏移范围等规格限制的脚本，编译期返回诊断，不输出镜像。

---

## 5. 独立 CVM 与两侧职责

| 侧 | 角色 |
|---|---|
| .NET（`EasyCon.Script`） | 编译库输出 ECX（VMN1）字节；桌面执行仍为 SSA 解释器 |
| Rust（`nextgen/ecs-run`） | 编译库输出 ECX（VMN1）字节，ECL2 仅作对比测试；PC 执行仍为 TreeWalk |
| CVM（`src/EasyCon.Vm/native/`） | 唯一一份 ECX（VMN1）C99 执行器，准备移植给 MCU；仅用于执行测试，不被两侧生产代码调用 |

构建：`sh ci/build-vm.sh` 产出 `src/EasyCon.Vm/native/vmn-vm`，执行测试调用 `vmn-vm run <image.vmn> [--print] [--trace] [--max-steps N]`，`--trace` 在 stderr 输出 `WAIT`/`KEY`/`KEYST`/`STICK`/`STICKC`/`AMIIBO` 事件 TSV。
