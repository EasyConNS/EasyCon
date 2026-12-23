//! MCU lean bytecode format — **register-based, fixed-length** (4 bytes/instr).
//!
//! Each instruction is `[opcode:u8, a:u8, b:u8, c:u8]`. Operands are register
//! indices (per-frame register file), global-slot indices, constant-pool indices
//! or field-name-pool indices. Jump targets are **instruction indices** within
//! the owning function (fixed width makes byte-offset conversion unnecessary).
//!
//! The machine keeps the same [`Value`] domain as the PC TreeWalk, so semantics
//! are shared by construction (differential-tested). User functions are called
//! **by index** with arguments in consecutive registers (numeric Call/Ret).

use easycon_ecs::{AssignOp, BinaryOp, StructField, UnaryOp};

use crate::value::Value;

/// A lean instruction. All register operands index the current frame's register
/// file; `LoadG`/`StoreG` index the shared global array. Jump targets are
/// instruction indices within the owning function's code block.
#[derive(Clone, Debug, PartialEq)]
pub enum Op {
    /// `R[dst] = consts[k]`.
    Const { dst: u8, k: u16 },
    /// `R[dst] = copy R[src]`.
    Move { dst: u8, src: u8 },
    /// `R[dst] = copy globals[g]`.
    LoadG { dst: u8, g: u16 },
    /// `globals[g] = copy R[src]`.
    StoreG { g: u16, src: u8 },
    /// `R[dst] = R[a] <op> R[b]`.
    Bin { op: BinaryOp, dst: u8, a: u8, b: u8 },
    /// `R[dst] = <op> R[src]`.
    Un { op: UnaryOp, dst: u8, src: u8 },
    /// Unconditional jump to instruction index `t`.
    Jump { t: u32 },
    /// Jump to `t` when `R[reg]` is falsy.
    Jz { reg: u8, t: u32 },
    /// Jump to `t` when `R[reg]` is truthy.
    Jnz { reg: u8, t: u32 },
    /// Call function `func`; args are `R[src..src+arity)`, result goes to `R[dst]`.
    Call { func: u8, src: u8, dst: u8 },
    /// Return `R[src]` to the caller.
    Ret { src: u8 },
    /// Return VOID.
    RetVoid,
    /// `R[dst] = [R[src..src+n)]`.
    Array { dst: u8, src: u8, n: u8 },
    /// `R[dst] = R[base][R[idx]]`.
    Index { dst: u8, base: u8, idx: u8 },
    /// `R[dst] = R[base][lo:hi]` where `R[pair]` is `[lo, hi]` (VOID = omitted).
    Slice { dst: u8, base: u8, pair: u8 },
    /// `R[dst] =` struct definition `s` with defaulted fields.
    NewStruct { dst: u8, s: u16 },
    /// `R[dst] = R[src].field[names[name]]`.
    GetField { dst: u8, src: u8, name: u8 },
    /// `R[dst].field[names[name]] = copy R[src]` (in-place mutate of `R[dst]`).
    SetField { dst: u8, name: u8, src: u8 },
    /// `R[dst][R[idx]] = copy R[src]` (in-place mutate of `R[dst]`).
    SetIndex { dst: u8, idx: u8, src: u8 },
    /// `R[dst] = LEN(R[src])` — string UTF-16 length or array element count.
    Len { dst: u8, src: u8 },
    /// `R[dst] = APPEND(R[arr], R[item])` — copy of the array with item pushed.
    Append { dst: u8, arr: u8, item: u8 },
    /// `R[dst] = INT(R[src])` — numeric coercion to int.
    Int { dst: u8, src: u8 },
    /// `R[dst] = STRING(R[src])` — display-string coercion.
    Str { dst: u8, src: u8 },
    /// Builtin function call by **syscall number** (`num`). `WAIT`/`RAND` and the
    /// value coercions (`LEN`/`APPEND`/`INT`/`STRING`) keep dedicated instructions;
    /// `AMIIBO` and `TIME` are syscalls. The wire opcode is `SYSCALL_BASE + num`
    /// (number folded into the opcode, like binary/unary tags), leaving `a,b,c`
    /// free for operands. Operand layout per number is documented in [`syscall`].
    Syscall { num: u8, a: u8, b: u8, c: u8 },
    /// `WAIT R[src]`.
    Wait { src: u8 },
    /// `R[dst] = RAND(R[src])` — random integer in `[0, max)`; `max==0` yields 0,
    /// `max<0` is a runtime error. Always emitted (never elided).
    Rand { dst: u8, src: u8 },
    /// Key click: code `R[code]`, duration `R[dur]`.
    KeyClick { code: u8, dur: u8 },
    /// Key press/release: code `R[code]`, down `R[down]`.
    KeyState { code: u8, down: u8 },
    /// Stick set: stick `R[stick]`, x `R[x]`, y `R[y]`.
    StickSet { stick: u8, x: u8, y: u8 },
    /// Stick click: `R[base..base+4)` = stick, x, y, duration.
    StickClick { base: u8 },
    /// Stop the entry function.
    Halt,
}

/// Builtin syscall numbers — the **ECL2 platform ABI**.
///
/// `WAIT`/`RAND` and the value coercions (`LEN`/`APPEND`/`INT`/`STRING`) are
/// dedicated VM instructions; `PRINT`/`ALERT`/`BEEP` are elided from MCU bytecode
/// (no console/buzzer). The remaining platform services are [`Op::Syscall`]s
/// identified by the numbers below. The wire opcode is `SYSCALL_BASE + num`
/// (number folded into the opcode, like binary/unary tags).
///
/// **Allocation rule: dense, append-only, never recycle.** Numbers start at 1 and
/// are assigned consecutively; a retired service keeps its number forever. To add
/// a service, append the next free number to [`NAMES`] and declare a constant
/// here — [`MAX`] and the wire decode guard derive from [`NAMES`], so no guard edit
/// is needed. This is ECL2's own ABI, independent of the .NET ECX1 `EcsSyscall`
/// numbering (a different wire format); only *capability availability* mirrors
/// .NET `BuiltinFunctions.McuAvailable`.
///
/// Operand layout (registers `a,b,c`):
///
/// | num | name   | returns | operands |
/// |-----|--------|---------|----------|
/// | 1   | TIME   | int     | a=dst    |
/// | 2   | AMIIBO | void    | a=src    |
pub mod syscall {
    /// `TIME()` / `__TIME__`: elapsed milliseconds since script start, written to
    /// register `a`. The MCU host supplies the tick source (syscall).
    pub const TIME: u8 = 1;
    /// `AMIIBO(slot)`: select amiibo slot 0–19; the host silently ignores an
    /// out-of-range slot. No return value (no register written).
    pub const AMIIBO: u8 = 2;

    /// Canonical names indexed by syscall number (index 0 unused). Append-only:
    /// push the next name to allocate the next number; never reorder or remove.
    pub const NAMES: [&str; 3] = ["", "TIME", "AMIIBO"];

    /// Highest allocated syscall number. The wire decode guard is
    /// `SYSCALL_BASE + 1 ..= SYSCALL_BASE + MAX`; an unallocated number faults.
    pub const MAX: u8 = (NAMES.len() - 1) as u8;

    /// Canonical name for a syscall number, or `None` if unallocated (0 or > MAX).
    pub fn name(num: u8) -> Option<&'static str> {
        match NAMES.get(num as usize) {
            Some(s) if !s.is_empty() => Some(*s),
            _ => None,
        }
    }
}

/// A compiled function: numeric index in [`Image::funcs`].
#[derive(Clone, Debug, PartialEq)]
pub struct FuncCode {
    /// Number of parameters (bound to registers `0..arity`).
    pub arity: u8,
    /// Total registers (params + named locals + temporaries).
    pub num_regs: u16,
    /// Instruction block (fixed-width instructions).
    pub code: Vec<Op>,
}

/// A struct definition retained for default-initialization.
#[derive(Clone, Debug, PartialEq)]
pub struct StructDef {
    pub name: String,
    pub fields: Vec<StructField>,
}

/// A flat lean image: merged constant pool, globals, structs, field-name pool and
/// functions.
#[derive(Clone, Debug, PartialEq)]
pub struct Image {
    /// Constant pool (literals / folded constants).
    pub consts: Vec<Value>,
    /// Number of global slots (all start undefined).
    pub num_globals: u32,
    /// Struct definitions (index = sid).
    pub structs: Vec<StructDef>,
    /// Field-name pool (index = name id used by GetField/SetField).
    pub names: Vec<String>,
    /// Functions; index 0 is the entry (`$eval`).
    pub funcs: Vec<FuncCode>,
}

impl Image {
    /// The entry function index.
    pub const ENTRY: u32 = 0;
}

/// A compile-time error (gate rejection or unsupported construct).
#[derive(Clone, Debug, PartialEq)]
pub struct CompileError(pub String);

impl std::fmt::Display for CompileError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

/// Assignment operator helper re-exported for codegen.
pub fn assign_bin(op: AssignOp) -> Option<BinaryOp> {
    Some(match op {
        AssignOp::Assign => return None,
        AssignOp::Add => BinaryOp::Add,
        AssignOp::Sub => BinaryOp::Sub,
        AssignOp::Mul => BinaryOp::Mul,
        AssignOp::Div => BinaryOp::Div,
        AssignOp::IntDiv => BinaryOp::IntDiv,
        AssignOp::Rem => BinaryOp::Rem,
        AssignOp::BitAnd => BinaryOp::BitAnd,
        AssignOp::BitOr => BinaryOp::BitOr,
        AssignOp::Xor => BinaryOp::Xor,
        AssignOp::Shl => BinaryOp::Shl,
        AssignOp::Shr => BinaryOp::Shr,
    })
}
