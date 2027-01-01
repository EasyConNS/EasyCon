//! ECS AST → VMN1 8-byte-header image (`docs/VMNext.md`).
//!
//! The emitter is a strict scalar projection of the ECS front end onto the
//! archived VMN1 ISA: RV32I+M (`0x03/0x13/0x23/0x33/0x37/0x63/0x6f/0x67/0x73`),
//! CUSTOM-0 PAD (`0x0b`) and CUSTOM-1 SYS (`0x2b`). Only 32-bit integer scalars,
//! named variables, user functions and the VMN1 pad/sys builtins are accepted;
//! composite values, floating point, strings and desktop-only constructs are
//! rejected at compile time rather than silently misprojected.
//!
//! Layout (all little-endian): 8-byte header `[text_bytes, data_bytes,
//! stack_bytes, data_init_bytes]` followed by `.text` (4-byte RISC words,
//! entry at offset 0) and `.data` initial bytes. Every local slot is `s0 + 4*k`
//! inside an 8-byte-aligned downward frame (`0(sp)` = caller `s0`, `4(sp)` =
//! `ra`, `s0 = sp + 8`); globals live in `.data` at word offset `g` addressed
//! through `x0`. `PRINT`/`ALERT`/`BEEP` are erased, followed by fixed-point
//! liveness DCE of pure instructions.

use std::collections::{HashMap, HashSet};

use easycon_ecs::{
    BinaryOp, Callee, Diagnostic, Expr, ExprKind, ForSpec, KeyDirection, Literal, Span, Stmt,
    StmtKind, TypeClause, UnaryOp, Unit,
};

use crate::caps;
use crate::keys;
use crate::lean::assign_bin;

// ---- RV32I+M + custom opcode word encoders ----

const OPCODE_LOAD: u32 = 0x03;
const OPCODE_OP_IMM: u32 = 0x13;
const OPCODE_OP: u32 = 0x33;
const OPCODE_STORE: u32 = 0x23;
const OPCODE_LUI: u32 = 0x37;
const OPCODE_BRANCH: u32 = 0x63;
const OPCODE_JAL: u32 = 0x6f;
const OPCODE_JALR: u32 = 0x67;
const OPCODE_SYSTEM: u32 = 0x73;
const OPCODE_PAD: u32 = 0x0b;
const OPCODE_SYS: u32 = 0x2b;

const X_ZERO: u32 = 0;
const X_RA: u32 = 1;
const X_SP: u32 = 2;
const X_T0: u32 = 5;
const X_T1: u32 = 6;
const X_T2: u32 = 7;
const X_S0: u32 = 8;
const X_A0: u32 = 10;

const PAD_KEY_TAP: u32 = 0;
const PAD_KEY_DOWN: u32 = 1;
const PAD_KEY_UP: u32 = 2;
const PAD_WAIT: u32 = 3;
const PAD_STICK_TAP: u32 = 4;
const PAD_STICK_SET: u32 = 5;
const PAD_STICK_RESET: u32 = 6;
const PAD_R_FUNCT7: u32 = 0x7f;
const PAD_R_KEY_TAP: u32 = 0;
const PAD_R_WAIT: u32 = 1;
const PAD_R_STICK_TAP: u32 = 2;
const PAD_R_STICK_SET: u32 = 3;

const SYS_RAND: u32 = 1;
const SYS_TIME: u32 = 2;
const SYS_AMIIBO: u32 = 4;

const MAX_SLOTS: u16 = 500; // frame_step = align8(8 + 4*k) stays within ADDI i12
const MAX_BRANCH_BYTES: i64 = 4094;
const MAX_JAL_BYTES: i64 = (1 << 20) - 2;
const DEFAULT_KEY_MS: i32 = 50;
const STACK_DEPTH_BUDGET: usize = 1024;

fn r(opcode: u32, rd: u32, funct3: u32, rs1: u32, rs2: u32, funct7: u32) -> u32 {
    (funct7 << 25) | (rs2 << 20) | (rs1 << 15) | (funct3 << 12) | (rd << 7) | opcode
}

fn i(opcode: u32, rd: u32, funct3: u32, rs1: u32, imm: i32) -> u32 {
    (((imm as u32) & 0xfff) << 20) | (rs1 << 15) | (funct3 << 12) | (rd << 7) | opcode
}

fn s(opcode: u32, funct3: u32, rs1: u32, rs2: u32, imm: i32) -> u32 {
    let u = imm as u32;
    (((u >> 5) & 0x7f) << 25)
        | (rs2 << 20)
        | (rs1 << 15)
        | (funct3 << 12)
        | ((u & 0x1f) << 7)
        | opcode
}

fn b(funct3: u32, rs1: u32, rs2: u32, imm: i32) -> u32 {
    let u = imm as u32;
    (((u >> 12) & 1) << 31)
        | (((u >> 5) & 0x3f) << 25)
        | (rs2 << 20)
        | (rs1 << 15)
        | (funct3 << 12)
        | (((u >> 1) & 0xf) << 8)
        | (((u >> 11) & 1) << 7)
        | OPCODE_BRANCH
}

fn j(rd: u32, imm: i32) -> u32 {
    let u = imm as u32;
    (((u >> 20) & 1) << 31)
        | (((u >> 1) & 0x3ff) << 21)
        | (((u >> 11) & 1) << 20)
        | (((u >> 12) & 0xff) << 12)
        | (rd << 7)
        | OPCODE_JAL
}

fn addi(rd: u32, rs1: u32, imm: i32) -> u32 {
    i(OPCODE_OP_IMM, rd, 0, rs1, imm)
}
fn xori(rd: u32, rs1: u32, imm: i32) -> u32 {
    i(OPCODE_OP_IMM, rd, 4, rs1, imm)
}
fn lui(rd: u32, imm: i32) -> u32 {
    ((imm as u32) & 0xffff_f000) | (rd << 7) | OPCODE_LUI
}
fn lw(rd: u32, rs1: u32, imm: i32) -> u32 {
    i(OPCODE_LOAD, rd, 2, rs1, imm)
}
fn sw(rs1: u32, rs2: u32, imm: i32) -> u32 {
    s(OPCODE_STORE, 2, rs1, rs2, imm)
}
fn rop(rd: u32, funct3: u32, rs1: u32, rs2: u32, funct7: u32) -> u32 {
    r(OPCODE_OP, rd, funct3, rs1, rs2, funct7)
}
fn beq(rs1: u32, rs2: u32, imm: i32) -> u32 {
    b(0, rs1, rs2, imm)
}
fn bne(rs1: u32, rs2: u32, imm: i32) -> u32 {
    b(1, rs1, rs2, imm)
}
fn bge(rs1: u32, rs2: u32, imm: i32) -> u32 {
    b(5, rs1, rs2, imm)
}
fn blt(rs1: u32, rs2: u32, imm: i32) -> u32 {
    b(4, rs1, rs2, imm)
}
fn jal(rd: u32, imm: i32) -> u32 {
    j(rd, imm)
}
fn jalr(rd: u32, rs1: u32, imm: i32) -> u32 {
    i(OPCODE_JALR, rd, 0, rs1, imm)
}
fn sys(num: u32, rs1: u32, rd: u32) -> u32 {
    i(OPCODE_SYS, rd, 0, rs1, num as i32)
}
fn halt() -> u32 {
    i(OPCODE_SYSTEM, 0, 0, 0, 2)
}
fn pad_i(funct3: u32, rs1: u32, imm: i32) -> u32 {
    i(OPCODE_PAD, 0, funct3, rs1, imm)
}
fn stick_dir_xy(dir: u32) -> (u8, u8) {
    const TABLE: [(u8, u8); 9] = [
        (128, 0),
        (255, 0),
        (255, 128),
        (255, 255),
        (128, 255),
        (0, 255),
        (0, 128),
        (0, 0),
        (128, 128),
    ];
    TABLE[dir as usize]
}

fn pad_r(funct3: u32, rs1: u32, rs2: u32, rd: u32) -> u32 {
    r(OPCODE_PAD, rd, funct3, rs1, rs2, PAD_R_FUNCT7)
}

fn li(rd: u32, imm: i32) -> Vec<u32> {
    if (-2048..2048).contains(&imm) {
        return vec![addi(rd, X_ZERO, imm)];
    }
    let mut lo = imm & 0xfff;
    let mut hi = imm - lo;
    if lo >= 0x800 {
        hi += 0x1000;
        lo -= 0x1000;
    }
    vec![lui(rd, hi), addi(rd, rd, lo)]
}

fn fits_i12(imm: i32) -> bool {
    (-2048..2048).contains(&imm)
}

fn fits_imm10(ms: i32) -> bool {
    ms >= 0 && ms % 10 == 0 && fits_i12(ms / 10)
}

fn align8(n: usize) -> usize {
    (n + 7) & !7
}

/// A VMN1 error with a source span for diagnostic rendering.
#[derive(Clone, Debug)]
pub struct VmnError {
    pub message: String,
    pub span: Span,
}

impl VmnError {
    fn new(span: Span, message: impl Into<String>) -> Self {
        Self {
            message: message.into(),
            span,
        }
    }
}

impl std::fmt::Display for VmnError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.message)
    }
}

/// Compiled VMN1 program before header serialization.
#[derive(Clone, Debug)]
pub struct VmnImage {
    pub text: Vec<u32>,
    pub data_bytes: u16,
    pub stack_bytes: u16,
}

impl VmnImage {
    /// Serializes to the VMN1 8-byte-header byte image.
    pub fn to_bytes(&self) -> Vec<u8> {
        let text_bytes = (self.text.len() * 4) as u16;
        let mut out = Vec::with_capacity(8 + text_bytes as usize);
        for field in [
            text_bytes,
            self.data_bytes,
            self.stack_bytes,
            0u16, // data_init_bytes: globals are zero-initialized by the VM
        ] {
            out.extend_from_slice(&field.to_le_bytes());
        }
        for word in &self.text {
            out.extend_from_slice(&word.to_le_bytes());
        }
        out
    }
}

/// Public compiler-library entry point: ECS source → VMN1 byte image.
///
/// Parse diagnostics are returned verbatim; gate/projection failures produce one
/// error diagnostic carrying the offending source span.
pub fn compile_vmn(source: &str) -> Result<Vec<u8>, Vec<Diagnostic>> {
    let parsed = easycon_ecs::parse(source);
    let errors: Vec<Diagnostic> = parsed
        .diagnostics
        .into_iter()
        .filter(|d| d.severity == easycon_ecs::Severity::Error)
        .collect();
    if !errors.is_empty() {
        return Err(errors);
    }
    compile_vmn_unit(&parsed.unit)
        .map(|img| img.to_bytes())
        .map_err(|e| vec![Diagnostic::error("VMN0001", e.span, e.message)])
}

/// Compiles one parsed unit into a VMN1 image.
pub fn compile_vmn_unit(unit: &Unit) -> Result<VmnImage, VmnError> {
    compile_vmn_units(&[unit])
}

/// Compiles multiple parsed modules (entry = top level of each module in order).
pub fn compile_vmn_units(units: &[&Unit]) -> Result<VmnImage, VmnError> {
    gate(units)?;
    let mut emitter = Emitter::new();
    emitter.emit_program(units)?;
    emitter.finish()
}

// ---- strict scalar gate ----

fn check_type(tc: Option<&TypeClause>, span: Span) -> Result<(), VmnError> {
    if let Some(tc) = tc
        && (!tc.name.eq_ignore_ascii_case("INT") && !tc.name.eq_ignore_ascii_case("BOOL")
            || tc.array)
    {
        return Err(VmnError::new(
            span,
            format!(
                "VMN1 supports only 32-bit integer scalar types, found '{}'{}",
                tc.name,
                if tc.array { "[]" } else { "" }
            ),
        ));
    }
    Ok(())
}

fn gate_expr(e: &Expr) -> Result<(), VmnError> {
    match &e.kind {
        ExprKind::Literal(Literal::Int(_)) | ExprKind::Literal(Literal::Bool(_)) => Ok(()),
        ExprKind::Literal(Literal::Float(_)) => Err(VmnError::new(
            e.span,
            "floating point is not supported by VMN1",
        )),
        ExprKind::Literal(Literal::Str(_)) => {
            Err(VmnError::new(e.span, "strings are not supported by VMN1"))
        }
        ExprKind::Variable { .. } | ExprKind::Constant { .. } | ExprKind::Discard => Ok(()),
        ExprKind::RuntimeValue { name } if name == "__TIME__" => Ok(()),
        ExprKind::RuntimeValue { name } => Err(VmnError::new(
            e.span,
            format!("runtime value '{name}' is not supported by VMN1"),
        )),
        ExprKind::ImageLabel { .. } => Err(VmnError::new(
            e.span,
            "image labels are not supported by VMN1",
        )),
        ExprKind::Parenthesized(inner) => gate_expr(inner),
        ExprKind::Unary { operand, .. } => gate_expr(operand),
        ExprKind::Binary { op, left, right } => {
            if matches!(op, BinaryOp::In) {
                return Err(VmnError::new(
                    e.span,
                    format!("operator '{op:?}' is not supported by VMN1"),
                ));
            }
            gate_expr(left)?;
            gate_expr(right)
        }
        ExprKind::Call { callee, args } => {
            match callee {
                Callee::Name {
                    namespace: None,
                    name,
                } => {
                    let upper = name.to_ascii_uppercase();
                    match upper.as_str() {
                        "PRINT" | "ALERT" | "BEEP" | "RAND" | "TIME" | "LEN" | "STRING"
                        | "APPEND" | "INT" => {}
                        _ => {
                            if keys::key_code(name).is_some() || keys::stick_index(name).is_some() {
                                return Err(VmnError::new(
                                    e.span,
                                    format!("call form of '{name}' is not supported by VMN1"),
                                ));
                            }
                        }
                    }
                }
                _ => {
                    return Err(VmnError::new(
                        e.span,
                        "indirect or namespaced calls are not supported by VMN1",
                    ));
                }
            }
            for a in args {
                gate_expr(a)?;
            }
            Ok(())
        }
        ExprKind::ArrayLiteral { .. }
        | ExprKind::Index { .. }
        | ExprKind::Slice { .. }
        | ExprKind::Field { .. }
        | ExprKind::StructInit { .. }
        | ExprKind::Error => Err(VmnError::new(
            e.span,
            format!(
                "composite or unsupported expression is outside the VMN1 scalar subset: {:?}",
                e.kind
            ),
        )),
    }
}

fn gate_stmt(stmt: &Stmt) -> Result<(), VmnError> {
    match &stmt.kind {
        StmtKind::Empty | StmtKind::Func { .. } => Ok(()),
        StmtKind::Import { .. } => Err(VmnError::new(
            stmt.span,
            "IMPORT is not supported by VMN1 standalone byte output",
        )),
        StmtKind::StructDecl { .. } | StmtKind::StructField(_) => Err(VmnError::new(
            stmt.span,
            "STRUCT declarations are not supported by VMN1 scalar subset",
        )),
        StmtKind::ExternFunc { .. } => Err(VmnError::new(
            stmt.span,
            "EXTERN functions are not supported by VMN1",
        )),
        StmtKind::ConstDecl { value, .. } => gate_expr(value),
        StmtKind::Assign {
            target,
            op: _,
            value,
            type_clause,
        } => {
            check_type(type_clause.as_ref(), stmt.span)?;
            match &target.kind {
                ExprKind::Variable { .. } | ExprKind::Discard => {}
                _ => {
                    return Err(VmnError::new(
                        target.span,
                        "composite assignment targets are outside the VMN1 scalar subset",
                    ));
                }
            }
            gate_expr(value)
        }
        StmtKind::If {
            branches,
            else_body,
        } => {
            for b in branches {
                gate_expr(&b.condition)?;
                for s in &b.body {
                    gate_stmt(s)?;
                }
            }
            if let Some(body) = else_body {
                for s in body {
                    gate_stmt(s)?;
                }
            }
            Ok(())
        }
        StmtKind::While { condition, body } | StmtKind::Until { condition, body } => {
            gate_expr(condition)?;
            for s in body {
                gate_stmt(s)?;
            }
            Ok(())
        }
        StmtKind::For { spec, body } => {
            match spec {
                ForSpec::Infinite => {}
                ForSpec::Count(n) => gate_expr(n)?,
                ForSpec::Range { from, to, .. } => {
                    gate_expr(from)?;
                    gate_expr(to)?;
                }
            }
            for s in body {
                gate_stmt(s)?;
            }
            Ok(())
        }
        StmtKind::Return(Some(e)) => gate_expr(e),
        StmtKind::Return(None) | StmtKind::Continue => Ok(()),
        StmtKind::Break { level } => {
            if *level > 1 {
                return Err(VmnError::new(
                    stmt.span,
                    "multi-level BREAK is not supported by VMN1",
                ));
            }
            Ok(())
        }
        StmtKind::Wait(e) => gate_expr(e),
        StmtKind::KeyPress { duration, .. } => {
            if let Some(d) = duration {
                gate_expr(d)?;
            }
            Ok(())
        }
        StmtKind::KeyAction { .. } => Ok(()),
        StmtKind::StickPress { duration, .. } => {
            if let Some(d) = duration {
                gate_expr(d)?;
            }
            Ok(())
        }
        StmtKind::StickAction { .. } => Ok(()),
        StmtKind::Call {
            namespace,
            name,
            args,
        } => {
            if namespace.is_some() {
                return Err(VmnError::new(
                    stmt.span,
                    "namespaced calls are not supported by VMN1",
                ));
            }
            let upper = name.to_ascii_uppercase();
            if matches!(upper.as_str(), "PRINT" | "ALERT" | "BEEP") {
                // Pure output: erased together with its arguments.
                return Ok(());
            }
            if matches!(upper.as_str(), "LEN" | "STRING" | "APPEND") {
                return Err(VmnError::new(
                    stmt.span,
                    format!(
                        "'{name}' requires composite/string values outside the VMN1 scalar subset"
                    ),
                ));
            }
            for a in args {
                gate_expr(a)?;
            }
            Ok(())
        }
    }
}

fn gate(units: &[&Unit]) -> Result<(), VmnError> {
    for unit in units {
        let check = caps::check_mcu(unit);
        if !check.compatible {
            return Err(VmnError::new(
                Span::default(),
                format!(
                    "MCU-incompatible script: PC-only constructs {:?}",
                    check.blockers
                ),
            ));
        }
        for stmt in &unit.statements {
            gate_stmt(stmt)?;
        }
    }
    Ok(())
}

// ---- fixups and function layouts ----

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum FixupKind {
    /// B-type branch to a local label word index.
    Branch(usize),
    /// JAL to a local label word index.
    Jump(usize),
    /// JAL to a global function index (0 = entry, 1.. = user functions).
    Call(u16, usize),
    /// ADDI sp,sp,±frame_step(callee) patched after all slot counts are known.
    Frame(u16, bool),
    /// Two-word `LUI sp,0; ADDI sp,sp,0` patched to `li sp, data_bytes+stack_bytes`.
    InitSp,
}

struct Fixup {
    at: usize,
    kind: FixupKind,
}

struct LoopCtx {
    breaks: Vec<usize>,
    continues: Vec<usize>,
}

struct FuncLayout {
    arity: u16,
    num_slots: u16,
    epilogue_starts: Vec<usize>,
    code: Vec<u32>,
    labels: Vec<usize>,
    fixups: Vec<Fixup>,
    calls: Vec<u16>,
}

struct Emitter {
    consts: HashMap<String, i32>,
    func_names: HashMap<String, u16>,
    global_slots: HashMap<String, u16>,
    num_globals: u16,
    // current function state
    code: Vec<u32>,
    labels: Vec<usize>,
    fixups: Vec<Fixup>,
    calls: Vec<u16>,
    slots: HashMap<String, u16>,
    num_fixed: u16,
    temp_ptr: u16,
    num_slots: u16,
    loops: Vec<LoopCtx>,
    current_func: Option<String>,
    epilogue_starts: Vec<usize>,
    funcs: Vec<FuncLayout>,
    /// Known compile-time constant for each local slot, or None when overwritten.
    slot_consts: Vec<Option<i32>>,
}

impl Emitter {
    fn new() -> Self {
        Self {
            consts: HashMap::new(),
            func_names: HashMap::new(),
            global_slots: HashMap::new(),
            num_globals: 0,
            code: Vec::new(),
            labels: Vec::new(),
            fixups: Vec::new(),
            calls: Vec::new(),
            slots: HashMap::new(),
            num_fixed: 0,
            temp_ptr: 0,
            num_slots: 0,
            loops: Vec::new(),
            current_func: None,
            epilogue_starts: Vec::new(),
            funcs: Vec::new(),
            slot_consts: vec![None; MAX_SLOTS as usize],
        }
    }

    // ---- code emission ----
    fn emit(&mut self, word: u32) -> usize {
        let at = self.code.len();
        self.code.push(word);
        at
    }

    fn emit_li(&mut self, rd: u32, imm: i32) {
        for w in li(rd, imm) {
            self.emit(w);
        }
    }

    fn label(&mut self) -> usize {
        let id = self.labels.len();
        self.labels.push(self.code.len());
        id
    }

    fn emit_branch(&mut self, word: u32, label: usize) {
        let at = self.emit(word);
        self.fixups.push(Fixup {
            at,
            kind: FixupKind::Branch(label),
        });
    }

    fn emit_jump(&mut self, label: usize) -> usize {
        let at = self.emit(jal(X_ZERO, 0));
        self.fixups.push(Fixup {
            at,
            kind: FixupKind::Jump(label),
        });
        at
    }

    fn emit_call(&mut self, func: u16, argc: usize) {
        let at = self.emit(jal(X_RA, 0));
        self.calls.push(func);
        self.fixups.push(Fixup {
            at,
            kind: FixupKind::Call(func, argc),
        });
    }

    fn is_safe_immediate_pad_body(&self, body: &[Stmt]) -> bool {
        body.iter().all(|stmt| match &stmt.kind {
            StmtKind::Empty => true,
            StmtKind::Wait(e) => self.const_eval(e).is_ok_and(fits_imm10),
            StmtKind::KeyPress { key, duration } => {
                let Some(code) = keys::key_code(key) else {
                    return false;
                };
                let const_ms = match duration {
                    Some(d) => self.const_eval(d).ok(),
                    None => Some(DEFAULT_KEY_MS),
                };
                code <= 31 && const_ms.is_some_and(fits_imm10)
            }
            StmtKind::KeyAction { key, .. } => keys::key_code(key).is_some_and(|code| code <= 31),
            _ => false,
        })
    }

    fn emit_frame_sp(&mut self, callee: u16, restore: bool) {
        let at = self.emit(addi(X_SP, X_SP, 0));
        self.fixups.push(Fixup {
            at,
            kind: FixupKind::Frame(callee, restore),
        });
    }

    fn emit_init_sp(&mut self) {
        let at = self.emit(lui(X_SP, 0));
        self.emit(addi(X_SP, X_SP, 0));
        self.fixups.push(Fixup {
            at,
            kind: FixupKind::InitSp,
        });
    }

    // ---- slot allocation ----
    fn alloc_fixed(&mut self) -> Result<u16, VmnError> {
        if self.num_fixed >= MAX_SLOTS {
            return Err(VmnError::new(
                Span::default(),
                "VMN1 frame slot limit exceeded",
            ));
        }
        let k = self.num_fixed;
        self.num_fixed += 1;
        self.temp_ptr = self.num_fixed;
        self.num_slots = self.num_slots.max(self.num_fixed);
        Ok(k)
    }

    fn alloc_temp(&mut self) -> Result<u16, VmnError> {
        if self.temp_ptr >= MAX_SLOTS {
            return Err(VmnError::new(
                Span::default(),
                "VMN1 frame slot limit exceeded",
            ));
        }
        let k = self.temp_ptr;
        self.temp_ptr += 1;
        self.num_slots = self.num_slots.max(self.temp_ptr);
        Ok(k)
    }

    fn release_temps(&mut self) {
        self.temp_ptr = self.num_fixed;
    }

    fn load_slot(&mut self, rd: u32, k: u16) {
        self.emit(lw(rd, X_S0, 4 * k as i32));
    }

    fn store_slot(&mut self, k: u16, rs: u32) {
        self.emit(sw(X_S0, rs, 4 * k as i32));
        self.slot_consts[k as usize] = None;
    }

    fn load_global(&mut self, rd: u32, g: u16) {
        self.emit(lw(rd, X_ZERO, 4 * g as i32));
    }

    fn store_global(&mut self, g: u16, rs: u32) {
        self.emit(sw(X_ZERO, rs, 4 * g as i32));
    }

    fn global_slot(&mut self, name: &str) -> u16 {
        if let Some(&g) = self.global_slots.get(name) {
            return g;
        }
        let g = self.num_globals;
        self.num_globals += 1;
        self.global_slots.insert(name.to_owned(), g);
        g
    }

    // ---- passes ----
    fn emit_program(&mut self, units: &[&Unit]) -> Result<(), VmnError> {
        // Pass 1: register constants and function names.
        let mut funcs: Vec<(String, Vec<easycon_ecs::Param>, Vec<Stmt>)> = Vec::new();
        for unit in units {
            for stmt in &unit.statements {
                match &stmt.kind {
                    StmtKind::ConstDecl { name, value } => {
                        let v = self.const_eval(value)?;
                        self.consts.insert(name.clone(), v);
                    }
                    StmtKind::Func {
                        name, params, body, ..
                    } => {
                        let idx = (self.func_names.len() + 1) as u16;
                        self.func_names.insert(name.clone(), idx);
                        funcs.push((name.clone(), params.clone(), body.clone()));
                    }
                    _ => {}
                }
            }
        }

        // Pass 2: collect top-level assigned variables as globals.
        for unit in units {
            collect_assigned(&unit.statements, self);
        }
        // Entry function: prologue + all top-level statements + HALT.
        self.begin_function(None);
        self.emit_init_sp();
        self.emit_frame_sp(0, false);
        self.emit(sw(X_SP, X_S0, 0));
        self.emit(addi(X_S0, X_SP, 8));
        for unit in units {
            self.block(&unit.statements)?;
        }
        self.emit(halt());
        let entry = self.end_function(0);
        self.funcs.push(entry);

        // User functions.
        for (name, params, body) in funcs {
            self.begin_function(Some(name.clone()));
            for p in &params {
                check_type(p.type_clause.as_ref(), p.span)?;
                let k = self.alloc_fixed()?;
                self.slots.insert(p.name.clone(), k);
            }
            let mut locals = Vec::new();
            collect_names(&body, &mut locals);
            for n in locals {
                if !self.slots.contains_key(&n) && !self.global_slots.contains_key(&n) {
                    let k = self.alloc_fixed()?;
                    self.slots.insert(n, k);
                }
            }
            // Prologue: save caller s0 and return address; set s0 = sp + 8.
            self.emit(sw(X_SP, X_S0, 0));
            self.emit(sw(X_SP, X_RA, 4));
            self.emit(addi(X_S0, X_SP, 8));
            self.block(&body)?;
            self.emit_epilogue();
            let layout = self.end_function(params.len() as u16);
            self.funcs.push(layout);
        }
        Ok(())
    }

    fn begin_function(&mut self, name: Option<String>) {
        self.code.clear();
        self.labels.clear();
        self.fixups.clear();
        self.calls.clear();
        self.slots.clear();
        self.num_fixed = 0;
        self.temp_ptr = 0;
        self.num_slots = 0;
        self.loops.clear();
        self.current_func = name;
        self.epilogue_starts.clear();
        self.slot_consts.fill(None);
    }

    fn end_function(&mut self, arity: u16) -> FuncLayout {
        FuncLayout {
            arity,
            num_slots: self.num_slots,
            epilogue_starts: std::mem::take(&mut self.epilogue_starts),
            code: std::mem::take(&mut self.code),
            labels: std::mem::take(&mut self.labels),
            fixups: std::mem::take(&mut self.fixups),
            calls: std::mem::take(&mut self.calls),
        }
    }

    fn frame_step(&self, num_slots: u16) -> i32 {
        align8(8 + 4 * num_slots as usize) as i32
    }

    fn emit_epilogue(&mut self) {
        self.epilogue_starts.push(self.code.len());
        // t0 = s0 - 8 (callee frame base); restore ra & caller s0; sp = t0.
        self.emit(addi(X_T0, X_S0, -8));
        self.emit(lw(X_RA, X_T0, 4));
        self.emit(lw(X_S0, X_T0, 0));
        self.emit(addi(X_SP, X_T0, 0));
        self.emit(jalr(X_ZERO, X_RA, 0));
    }

    fn const_eval(&self, e: &Expr) -> Result<i32, VmnError> {
        match &e.kind {
            ExprKind::Literal(Literal::Int(n)) => Ok(*n),
            ExprKind::Literal(Literal::Bool(b)) => Ok(i32::from(*b)),
            ExprKind::Constant { name } => self
                .consts
                .get(name)
                .copied()
                .ok_or_else(|| VmnError::new(e.span, format!("undefined constant '_{name}'"))),
            ExprKind::Parenthesized(inner) => self.const_eval(inner),
            ExprKind::Unary { op, operand } => {
                let v = self.const_eval(operand)?;
                Ok(match op {
                    UnaryOp::Neg => v.wrapping_neg(),
                    UnaryOp::BitNot => !v,
                    UnaryOp::Not => i32::from(v == 0),
                })
            }
            ExprKind::Binary { op, left, right } => {
                let a = self.const_eval(left)?;
                let b = self.const_eval(right)?;
                const_fold_bin(*op, a, b)
                    .ok_or_else(|| VmnError::new(e.span, "unsupported constant expression"))
            }
            _ => Err(VmnError::new(e.span, "constant expression is not scalar")),
        }
    }

    // ---- statements ----
    fn block(&mut self, stmts: &[Stmt]) -> Result<(), VmnError> {
        for s in stmts {
            self.stmt(s)?;
            self.release_temps();
        }
        Ok(())
    }

    fn stmt(&mut self, stmt: &Stmt) -> Result<(), VmnError> {
        match &stmt.kind {
            StmtKind::Empty
            | StmtKind::Import { .. }
            | StmtKind::ConstDecl { .. }
            | StmtKind::StructDecl { .. }
            | StmtKind::StructField(_)
            | StmtKind::Func { .. } => Ok(()),
            StmtKind::Assign {
                target, op, value, ..
            } => {
                if let ExprKind::Variable { name } = &target.kind {
                    if let Some(bin) = assign_bin(*op) {
                        if self.is_simple_val(value) {
                            self.load_var_t0(name, target.span)?;
                            if let Ok(c) = self.const_eval(value)
                                && match bin {
                                    BinaryOp::Add => fits_i12(c),
                                    BinaryOp::Sub => c.checked_neg().is_some_and(fits_i12),
                                    _ => false,
                                }
                            {
                                let imm = if bin == BinaryOp::Add { c } else { -c };
                                self.emit(addi(X_T0, X_T0, imm));
                            } else {
                                self.emit_simple_val(value, X_T1)?;
                                self.emit_reg_bin(bin, X_T0, X_T1, X_T2, value.span)?;
                            }
                            return self.store_t0_var(name, target.span);
                        }
                        let v = self.expr(value)?;
                        let cur = self.read_var(name, target.span)?;
                        let dst = self.alloc_temp()?;
                        self.emit_binary_val(bin, cur, v, dst, value.span)?;
                        return self.store_var(name, dst, target.span);
                    }
                    self.emit_value_t0(value)?;
                    return self.store_t0_var(name, target.span);
                }
                match &target.kind {
                    ExprKind::Discard => {
                        if assign_bin(*op).is_some() {
                            return Err(VmnError::new(target.span, "compound assignment to '_'"));
                        }
                        self.expr(value)?;
                        Ok(())
                    }
                    _ => unreachable!("gate rejected composite target"),
                }
            }
            StmtKind::If {
                branches,
                else_body,
            } => self.if_chain(branches, else_body.as_deref()),
            StmtKind::While { condition, body } => {
                let start = self.label();
                self.label_at(start);
                let exit = self.label();
                self.emit_branch_false(condition, exit)?;
                self.loops.push(LoopCtx {
                    breaks: Vec::new(),
                    continues: Vec::new(),
                });
                self.block(body)?;
                let lp = self.loops.pop().unwrap();
                self.emit_jump(start);
                for b in lp.breaks {
                    self.fixups.push(Fixup {
                        at: b,
                        kind: FixupKind::Jump(exit),
                    });
                }
                for c in lp.continues {
                    self.fixups.push(Fixup {
                        at: c,
                        kind: FixupKind::Jump(start),
                    });
                }
                self.label_at(exit);
                Ok(())
            }
            StmtKind::Until { condition, body } => {
                let start = self.label();
                self.label_at(start);
                self.loops.push(LoopCtx {
                    breaks: Vec::new(),
                    continues: Vec::new(),
                });
                self.block(body)?;
                let lp = self.loops.pop().unwrap();
                let cond_check = self.label();
                self.label_at(cond_check);
                self.emit_branch_false(condition, start)?;
                let exit = self.label();
                self.label_at(exit);
                for b in lp.breaks {
                    self.fixups.push(Fixup {
                        at: b,
                        kind: FixupKind::Jump(exit),
                    });
                }
                for ct in lp.continues {
                    self.fixups.push(Fixup {
                        at: ct,
                        kind: FixupKind::Jump(cond_check),
                    });
                }
                Ok(())
            }
            StmtKind::For { spec, body } => self.for_loop(spec, body),
            StmtKind::Return(e) => {
                if let Some(e) = e {
                    let r = self.expr(e)?;
                    if self.current_func.is_some() {
                        self.load_slot(X_A0, r);
                    }
                }
                if self.current_func.is_some() {
                    self.emit_epilogue();
                } else {
                    self.emit(halt());
                }
                Ok(())
            }
            StmtKind::Break { .. } => {
                let at = self.emit(jal(X_ZERO, 0));
                if let Some(lp) = self.loops.last_mut() {
                    lp.breaks.push(at);
                }
                Ok(())
            }
            StmtKind::Continue => {
                let at = self.emit(jal(X_ZERO, 0));
                if let Some(lp) = self.loops.last_mut() {
                    lp.continues.push(at);
                }
                Ok(())
            }
            StmtKind::Wait(e) => self.emit_wait_expr(e, e.span),
            StmtKind::KeyPress { key, duration } => {
                let code = keys::key_code(key)
                    .ok_or_else(|| VmnError::new(stmt.span, format!("unknown key '{key}'")))?;
                let const_ms = match duration {
                    Some(d) => self.const_eval(d).ok(),
                    None => Some(DEFAULT_KEY_MS),
                };
                if let Some(ms) = const_ms
                    && code <= 31
                    && fits_imm10(ms)
                {
                    self.emit(pad_i(PAD_KEY_TAP, code, ms / 10));
                    return Ok(());
                }
                if code <= 31
                    && let Some(d) = duration
                    && self.is_simple_val(d)
                {
                    self.emit_simple_val(d, X_T1)?;
                    self.emit_li(X_T0, code as i32);
                    self.emit(pad_r(PAD_R_KEY_TAP, X_T0, X_T1, X_ZERO));
                    return Ok(());
                }
                let ms = match duration {
                    Some(d) => self.expr(d)?,
                    None => self.const_slot(DEFAULT_KEY_MS)?,
                };
                self.emit_key_tap(code, ms, stmt.span)
            }
            StmtKind::KeyAction { key, direction } => {
                let code = keys::key_code(key)
                    .ok_or_else(|| VmnError::new(stmt.span, format!("unknown key '{key}'")))?;
                if code > 31 {
                    return Err(VmnError::new(
                        stmt.span,
                        format!(
                            "key '{key}' has code {code} > 31: PAD I-type cannot encode DOWN/UP"
                        ),
                    ));
                }
                let f3 = match direction {
                    KeyDirection::Down => PAD_KEY_DOWN,
                    KeyDirection::Up => PAD_KEY_UP,
                };
                self.emit(pad_i(f3, code, 0));
                Ok(())
            }
            StmtKind::StickAction { stick, direction } => {
                let (lr, dir) = self.stick_args(stick, direction, stmt.span)?;
                match dir {
                    None => {
                        self.emit(pad_i(PAD_STICK_RESET, lr, 0));
                    }
                    Some(d) if lr == 0 => {
                        // PAD I-type STICK_SET: compile-time direction -> coordinate
                        // is performed by the VM's direction table (docs/VMNext.md §3.2).
                        self.emit(pad_i(PAD_STICK_SET, d, 0));
                    }
                    Some(d) => {
                        let (x, y) = stick_dir_xy(d);
                        self.emit_stick_set(lr, x, y);
                    }
                }
                Ok(())
            }
            StmtKind::StickPress {
                stick,
                direction,
                duration,
            } => {
                let (lr, dir) = self.stick_args(stick, direction, stmt.span)?;
                let dir = dir
                    .ok_or_else(|| VmnError::new(stmt.span, "STICK press requires a direction"))?;
                let const_ms = match duration {
                    Some(d) => self.const_eval(d).ok(),
                    None => Some(DEFAULT_KEY_MS),
                };
                if let Some(ms) = const_ms
                    && lr == 0
                    && fits_imm10(ms)
                {
                    self.emit(pad_i(PAD_STICK_TAP, dir, ms / 10));
                    return Ok(());
                }
                if lr == 0
                    && let Some(d) = duration
                    && self.is_simple_val(d)
                {
                    self.emit_simple_val(d, X_T1)?;
                    let (x, y) = stick_dir_xy(dir);
                    self.emit_li(X_T0, ((x as i32) << 8) | (y as i32));
                    self.emit(pad_r(PAD_R_STICK_TAP, X_T0, X_T1, lr));
                    return Ok(());
                }
                let ms = match duration {
                    Some(d) => self.expr(d)?,
                    None => self.const_slot(DEFAULT_KEY_MS)?,
                };
                self.emit_stick_tap(lr, dir, ms);
                Ok(())
            }
            StmtKind::Call {
                namespace,
                name,
                args,
            } => {
                debug_assert!(namespace.is_none());
                let upper = name.to_ascii_uppercase();
                if matches!(upper.as_str(), "PRINT" | "ALERT" | "BEEP") {
                    // Pure output: erased without evaluating arguments.
                    return Ok(());
                }
                if upper == "AMIIBO" {
                    if args.len() != 1 {
                        return Err(VmnError::new(stmt.span, "AMIIBO expects one argument"));
                    }
                    let a = self.expr(&args[0])?;
                    self.load_slot(X_T0, a);
                    self.emit(sys(SYS_AMIIBO, X_T0, X_ZERO));
                    return Ok(());
                }
                self.call_expr(name, args, stmt.span, true)?;
                Ok(())
            }
            StmtKind::ExternFunc { .. } => unreachable!("gate rejected EXTERN"),
        }
    }

    fn label_at(&mut self, label: usize) {
        self.labels[label] = self.code.len();
    }

    fn if_chain(
        &mut self,
        branches: &[easycon_ecs::IfBranch],
        else_body: Option<&[Stmt]>,
    ) -> Result<(), VmnError> {
        let end = self.label();
        for (i, b) in branches.iter().enumerate() {
            let next = self.label();
            self.emit_branch_false(&b.condition, next)?;
            self.block(&b.body)?;
            if i + 1 < branches.len() || else_body.is_some() {
                self.emit_jump(end);
            }
            self.label_at(next);
        }
        if let Some(body) = else_body {
            self.block(body)?;
        }
        self.label_at(end);
        Ok(())
    }

    fn for_loop(&mut self, spec: &ForSpec, body: &[Stmt]) -> Result<(), VmnError> {
        match spec {
            ForSpec::Infinite => {
                let start = self.label();
                self.loops.push(LoopCtx {
                    breaks: Vec::new(),
                    continues: Vec::new(),
                });
                self.block(body)?;
                let lp = self.loops.pop().unwrap();
                self.emit_jump(start);
                let exit = self.label();
                self.label_at(exit);
                for b in lp.breaks {
                    self.fixups.push(Fixup {
                        at: b,
                        kind: FixupKind::Jump(exit),
                    });
                }
                for c in lp.continues {
                    self.fixups.push(Fixup {
                        at: c,
                        kind: FixupKind::Jump(start),
                    });
                }
                Ok(())
            }
            ForSpec::Count(n) => {
                if let Ok(c) = self.const_eval(n) {
                    if c <= 0 {
                        // Constant non-positive count: body never runs.
                        return Ok(());
                    }
                    if c == 1 {
                        // Single iteration: inline body once, BREAK/CONTINUE jump to exit.
                        self.loops.push(LoopCtx {
                            breaks: Vec::new(),
                            continues: Vec::new(),
                        });
                        self.block(body)?;
                        let lp = self.loops.pop().unwrap();
                        let exit = self.label();
                        self.label_at(exit);
                        for b in lp.breaks {
                            self.fixups.push(Fixup {
                                at: b,
                                kind: FixupKind::Jump(exit),
                            });
                        }
                        for c2 in lp.continues {
                            self.fixups.push(Fixup {
                                at: c2,
                                kind: FixupKind::Jump(exit),
                            });
                        }
                        return Ok(());
                    }
                }

                let saved_fixed = self.num_fixed;
                let mut register_counter = false;
                let mut counter_init = 0;
                if let Ok(c) = self.const_eval(n) {
                    counter_init = c;
                    register_counter = fits_i12(c) && self.is_safe_immediate_pad_body(body);
                }
                let cnt = if register_counter {
                    // Immediate-PAD-only bodies never touch a temp register, so
                    // the counter can stay in t0 instead of a frame slot.
                    self.emit(addi(X_T0, X_ZERO, counter_init));
                    0
                } else {
                    let cnt = self.alloc_fixed()?;
                    if let Ok(c) = self.const_eval(n) {
                        self.emit_li(X_T0, c);
                    } else {
                        self.emit_value_t0(n)?;
                    }
                    self.store_slot(cnt, X_T0);
                    self.release_temps();
                    cnt
                };
                let exit = self.label();
                if self.const_eval(n).is_err() {
                    // Runtime count may be non-positive; register t0 still holds cnt value.
                    self.emit_branch(bge(X_ZERO, X_T0, 0), exit);
                }
                let start = self.label();
                self.label_at(start);
                self.loops.push(LoopCtx {
                    breaks: Vec::new(),
                    continues: Vec::new(),
                });
                self.block(body)?;
                let lp = self.loops.pop().unwrap();
                let inc = self.label();
                self.label_at(inc);
                if register_counter {
                    self.emit(addi(X_T0, X_T0, -1));
                } else {
                    self.load_slot(X_T0, cnt);
                    self.emit(addi(X_T0, X_T0, -1));
                    self.store_slot(cnt, X_T0);
                }
                self.emit_branch(bne(X_T0, X_ZERO, 0), start);
                self.label_at(exit);
                for b in lp.breaks {
                    self.fixups.push(Fixup {
                        at: b,
                        kind: FixupKind::Jump(exit),
                    });
                }
                for c in lp.continues {
                    self.fixups.push(Fixup {
                        at: c,
                        kind: FixupKind::Jump(inc),
                    });
                }
                self.num_fixed = saved_fixed;
                self.temp_ptr = self.num_fixed;
                Ok(())
            }
            ForSpec::Range {
                variable, from, to, ..
            } => {
                let saved_fixed = self.num_fixed;
                let hi = self.alloc_fixed()?;
                let cnt = self.alloc_fixed()?;
                if let Ok(f) = self.const_eval(from) {
                    self.emit_li(X_T0, f);
                } else {
                    let fr = self.expr(from)?;
                    self.load_slot(X_T0, fr);
                }
                self.store_slot(cnt, X_T0);
                if let Ok(t) = self.const_eval(to) {
                    self.emit_li(X_T0, t);
                } else {
                    let tr = self.expr(to)?;
                    self.load_slot(X_T0, tr);
                }
                self.store_slot(hi, X_T0);
                self.release_temps();
                let start = self.label();
                self.label_at(start);
                self.load_slot(X_T0, cnt);
                self.load_slot(X_T1, hi);
                let exit = self.label();
                self.emit_branch(blt(X_T1, X_T0, 0), exit);
                self.store_var(variable, cnt, Span::default())?;
                self.loops.push(LoopCtx {
                    breaks: Vec::new(),
                    continues: Vec::new(),
                });
                self.block(body)?;
                let lp = self.loops.pop().unwrap();
                let inc = self.label();
                self.label_at(inc);
                self.load_slot(X_T0, cnt);
                self.emit(addi(X_T0, X_T0, 1));
                self.store_slot(cnt, X_T0);
                self.emit_jump(start);
                for b in lp.breaks {
                    self.fixups.push(Fixup {
                        at: b,
                        kind: FixupKind::Jump(exit),
                    });
                }
                for c in lp.continues {
                    self.fixups.push(Fixup {
                        at: c,
                        kind: FixupKind::Jump(inc),
                    });
                }
                self.label_at(exit);
                self.num_fixed = saved_fixed;
                self.temp_ptr = self.num_fixed;
                Ok(())
            }
        }
    }

    // ---- variables and expressions ----
    fn read_var(&mut self, name: &str, span: Span) -> Result<u16, VmnError> {
        if let Some(&k) = self.slots.get(name) {
            return Ok(k);
        }
        if let Some(&g) = self.global_slots.get(name) {
            let t = self.alloc_temp()?;
            self.load_global(X_T0, g);
            self.store_slot(t, X_T0);
            return Ok(t);
        }
        Err(VmnError::new(span, format!("undefined variable '${name}'")))
    }

    fn store_var(&mut self, name: &str, src: u16, span: Span) -> Result<(), VmnError> {
        if let Some(&k) = self.slots.get(name) {
            self.load_slot(X_T0, src);
            self.store_slot(k, X_T0);
            return Ok(());
        }
        if let Some(&g) = self.global_slots.get(name) {
            self.load_slot(X_T0, src);
            self.store_global(g, X_T0);
            return Ok(());
        }
        Err(VmnError::new(span, format!("undefined variable '${name}'")))
    }

    fn is_simple_val(&self, e: &Expr) -> bool {
        if self.const_eval(e).is_ok() {
            return true;
        }
        match &e.kind {
            ExprKind::Variable { name } => {
                self.slots.contains_key(name) || self.global_slots.contains_key(name)
            }
            ExprKind::Parenthesized(inner) => self.is_simple_val(inner),
            _ => false,
        }
    }

    fn emit_simple_val(&mut self, e: &Expr, reg: u32) -> Result<(), VmnError> {
        if let Ok(v) = self.const_eval(e) {
            self.emit_li(reg, v);
            return Ok(());
        }
        match &e.kind {
            ExprKind::Variable { name } => {
                if let Some(&k) = self.slots.get(name) {
                    self.load_slot(reg, k);
                    return Ok(());
                }
                if let Some(&g) = self.global_slots.get(name) {
                    self.load_global(reg, g);
                    return Ok(());
                }
                Err(VmnError::new(
                    e.span,
                    format!("undefined variable '${name}'"),
                ))
            }
            ExprKind::Parenthesized(inner) => self.emit_simple_val(inner, reg),
            _ => Err(VmnError::new(e.span, "not a simple value")),
        }
    }

    fn emit_reg_bin(
        &mut self,
        op: BinaryOp,
        a: u32,
        b: u32,
        tmp: u32,
        span: Span,
    ) -> Result<(), VmnError> {
        match op {
            BinaryOp::Add => {
                self.emit(rop(a, 0, a, b, 0));
            }
            BinaryOp::Sub => {
                self.emit(rop(a, 0, a, b, 0x20));
            }
            BinaryOp::Mul => {
                self.emit(rop(a, 0, a, b, 1));
            }
            BinaryOp::Div => {
                self.emit(rop(a, 4, a, b, 1));
            }
            BinaryOp::IntDiv => {
                self.emit(addi(tmp, X_ZERO, 2));
                self.emit(rop(tmp, 4, b, tmp, 1));
                self.emit(rop(a, 0, a, tmp, 0));
                self.emit(rop(a, 4, a, b, 1));
            }
            BinaryOp::Rem => {
                self.emit(rop(a, 6, a, b, 1));
            }
            BinaryOp::BitAnd => {
                self.emit(rop(a, 7, a, b, 0));
            }
            BinaryOp::BitOr => {
                self.emit(rop(a, 6, a, b, 0));
            }
            BinaryOp::Xor => {
                self.emit(rop(a, 4, a, b, 0));
            }
            BinaryOp::Shl => {
                self.emit(rop(a, 1, a, b, 0));
            }
            BinaryOp::Shr => {
                self.emit(rop(a, 5, a, b, 0x20));
            }
            BinaryOp::Eq => {
                self.emit(rop(tmp, 0, a, b, 0x20));
                self.emit(rop(a, 3, X_ZERO, tmp, 0));
                self.emit(xori(a, a, 1));
            }
            BinaryOp::Ne => {
                self.emit(rop(tmp, 0, a, b, 0x20));
                self.emit(rop(a, 3, X_ZERO, tmp, 0));
            }
            BinaryOp::Lt => {
                self.emit(rop(a, 2, a, b, 0));
            }
            BinaryOp::Le => {
                self.emit(rop(a, 2, b, a, 0));
                self.emit(xori(a, a, 1));
            }
            BinaryOp::Gt => {
                self.emit(rop(a, 2, b, a, 0));
            }
            BinaryOp::Ge => {
                self.emit(rop(a, 2, a, b, 0));
                self.emit(xori(a, a, 1));
            }
            other => {
                return Err(VmnError::new(
                    span,
                    format!("operator '{other:?}' is not supported by VMN1"),
                ));
            }
        }
        Ok(())
    }

    fn try_emit_t0_expr(&mut self, e: &Expr) -> Result<bool, VmnError> {
        if self.is_simple_val(e) {
            self.emit_simple_val(e, X_T0)?;
            return Ok(true);
        }
        match &e.kind {
            ExprKind::Unary { op, operand } if self.is_simple_val(operand) => {
                self.emit_simple_val(operand, X_T0)?;
                match op {
                    UnaryOp::Neg => {
                        self.emit(rop(X_T0, 0, X_ZERO, X_T0, 0x20));
                    }
                    UnaryOp::BitNot => {
                        self.emit(xori(X_T0, X_T0, -1));
                    }
                    UnaryOp::Not => {
                        self.emit(rop(X_T0, 3, X_ZERO, X_T0, 0));
                        self.emit(xori(X_T0, X_T0, 1));
                    }
                }
                Ok(true)
            }
            ExprKind::Binary { op, left, right }
                if !matches!(op, BinaryOp::LogicAnd | BinaryOp::LogicOr)
                    && self.is_simple_val(left)
                    && self.is_simple_val(right) =>
            {
                self.emit_simple_val(left, X_T0)?;
                self.emit_simple_val(right, X_T1)?;
                self.emit_reg_bin(*op, X_T0, X_T1, X_T2, e.span)?;
                Ok(true)
            }
            _ => Ok(false),
        }
    }

    fn emit_value_t0(&mut self, e: &Expr) -> Result<(), VmnError> {
        if !self.try_emit_t0_expr(e)? {
            let r = self.expr(e)?;
            self.load_slot(X_T0, r);
        }
        Ok(())
    }

    fn load_var_t0(&mut self, name: &str, span: Span) -> Result<(), VmnError> {
        if let Some(&k) = self.slots.get(name) {
            self.load_slot(X_T0, k);
            return Ok(());
        }
        if let Some(&g) = self.global_slots.get(name) {
            self.load_global(X_T0, g);
            return Ok(());
        }
        Err(VmnError::new(span, format!("undefined variable '${name}'")))
    }

    fn store_t0_var(&mut self, name: &str, span: Span) -> Result<(), VmnError> {
        if let Some(&k) = self.slots.get(name) {
            self.store_slot(k, X_T0);
            return Ok(());
        }
        if let Some(&g) = self.global_slots.get(name) {
            self.store_global(g, X_T0);
            return Ok(());
        }
        Err(VmnError::new(span, format!("undefined variable '${name}'")))
    }

    fn emit_branch_false(&mut self, cond: &Expr, label: usize) -> Result<(), VmnError> {
        if let Ok(v) = self.const_eval(cond) {
            if v == 0 {
                self.emit_jump(label);
            }
            return Ok(());
        }
        if let ExprKind::Unary {
            op: UnaryOp::Not,
            operand,
        } = &cond.kind
            && self.is_simple_val(operand)
        {
            self.emit_simple_val(operand, X_T0)?;
            self.emit_branch(bne(X_T0, X_ZERO, 0), label);
            return Ok(());
        }
        if let ExprKind::Binary { op, left, right } = &cond.kind
            && self.is_simple_val(left)
            && self.is_simple_val(right)
        {
            let word = match op {
                BinaryOp::Eq => Some(bne(X_T0, X_T1, 0)),
                BinaryOp::Ne => Some(beq(X_T0, X_T1, 0)),
                BinaryOp::Lt => Some(bge(X_T0, X_T1, 0)),
                BinaryOp::Ge => Some(blt(X_T0, X_T1, 0)),
                BinaryOp::Gt => Some(bge(X_T1, X_T0, 0)),
                BinaryOp::Le => Some(blt(X_T1, X_T0, 0)),
                _ => None,
            };
            if let Some(w) = word {
                self.emit_simple_val(left, X_T0)?;
                self.emit_simple_val(right, X_T1)?;
                self.emit_branch(w, label);
                return Ok(());
            }
        }
        self.emit_value_t0(cond)?;
        self.emit_branch(beq(X_T0, X_ZERO, 0), label);
        Ok(())
    }

    fn emit_wait_expr(&mut self, e: &Expr, span: Span) -> Result<(), VmnError> {
        if let Ok(ms) = self.const_eval(e)
            && fits_imm10(ms)
        {
            self.emit(pad_i(PAD_WAIT, X_ZERO, ms / 10));
            return Ok(());
        }
        self.emit_value_t0(e)?;
        self.emit(pad_r(PAD_R_WAIT, X_T0, X_ZERO, X_ZERO));
        let _ = span;
        Ok(())
    }

    fn const_slot(&mut self, imm: i32) -> Result<u16, VmnError> {
        let k = self.alloc_temp()?;
        self.emit_li(X_T0, imm);
        self.store_slot(k, X_T0);
        self.slot_consts[k as usize] = Some(imm);
        Ok(k)
    }

    fn expr(&mut self, e: &Expr) -> Result<u16, VmnError> {
        match &e.kind {
            ExprKind::Literal(Literal::Int(n)) => self.const_slot(*n),
            ExprKind::Literal(Literal::Bool(b)) => self.const_slot(i32::from(*b)),
            ExprKind::Variable { name } => self.read_var(name, e.span),
            ExprKind::Constant { name } => {
                let v = self.consts.get(name).copied().ok_or_else(|| {
                    VmnError::new(e.span, format!("undefined constant '_{name}'"))
                })?;
                self.const_slot(v)
            }
            ExprKind::RuntimeValue { name } if name == "__TIME__" => {
                let k = self.alloc_temp()?;
                self.emit(sys(SYS_TIME, X_ZERO, X_T0));
                self.store_slot(k, X_T0);
                Ok(k)
            }
            ExprKind::Parenthesized(inner) => {
                if let Ok(folded) = self.const_eval(e) {
                    return self.const_slot(folded);
                }
                self.expr(inner)
            }
            ExprKind::Unary { op, operand } => {
                if let Ok(folded) = self.const_eval(e) {
                    return self.const_slot(folded);
                }
                let a = self.expr(operand)?;
                let dst = self.alloc_temp()?;
                self.load_slot(X_T0, a);
                let _ = match op {
                    UnaryOp::Neg => self.emit(rop(X_T0, 0, X_ZERO, X_T0, 0x20)),
                    UnaryOp::BitNot => self.emit(xori(X_T0, X_T0, -1)),
                    UnaryOp::Not => {
                        self.emit(rop(X_T0, 3, X_ZERO, X_T0, 0)); // sltu t0,x0,t0
                        self.emit(xori(X_T0, X_T0, 1))
                    }
                };
                self.store_slot(dst, X_T0);
                Ok(dst)
            }
            ExprKind::Binary { op, left, right } => {
                if matches!(op, BinaryOp::LogicAnd | BinaryOp::LogicOr) {
                    return self.short_circuit(*op, left, right);
                }
                let a = self.expr(left)?;
                let b = self.expr(right)?;
                let dst = self.alloc_temp()?;
                self.emit_binary_val(*op, a, b, dst, e.span)?;
                Ok(dst)
            }
            ExprKind::Call { callee, args } => match callee {
                Callee::Name {
                    namespace: None,
                    name,
                } => self.call_expr(name, args, e.span, false),
                _ => Err(VmnError::new(e.span, "unsupported call form")),
            },
            _ => Err(VmnError::new(
                e.span,
                format!("expression outside the VMN1 scalar subset: {:?}", e.kind),
            )),
        }
    }

    fn emit_binary_val(
        &mut self,
        op: BinaryOp,
        a: u16,
        b: u16,
        dst: u16,
        span: Span,
    ) -> Result<(), VmnError> {
        self.load_slot(X_T0, a);
        self.load_slot(X_T1, b);
        let _ = match op {
            BinaryOp::Add => self.emit(rop(X_T0, 0, X_T0, X_T1, 0)),
            BinaryOp::Sub => self.emit(rop(X_T0, 0, X_T0, X_T1, 0x20)),
            BinaryOp::Mul => self.emit(rop(X_T0, 0, X_T0, X_T1, 1)),
            BinaryOp::Div => self.emit(rop(X_T0, 4, X_T0, X_T1, 1)),
            BinaryOp::IntDiv => {
                // PC round-to-nearest integer division: (a + b / 2) / b (srai for b/2 trunc? use div t2,t1,2 exact).
                self.emit(addi(X_T2, X_ZERO, 2));
                self.emit(rop(X_T2, 4, X_T1, X_T2, 1)); // t2 = b / 2
                self.emit(rop(X_T0, 0, X_T0, X_T2, 0)); // t0 = a + b/2
                self.emit(rop(X_T0, 4, X_T0, X_T1, 1)) // t0 = (a + b/2) / b
            }
            BinaryOp::Rem => self.emit(rop(X_T0, 6, X_T0, X_T1, 1)),
            BinaryOp::BitAnd => self.emit(rop(X_T0, 7, X_T0, X_T1, 0)),
            BinaryOp::BitOr => self.emit(rop(X_T0, 6, X_T0, X_T1, 0)),
            BinaryOp::Xor => self.emit(rop(X_T0, 4, X_T0, X_T1, 0)),
            BinaryOp::Shl => self.emit(rop(X_T0, 1, X_T0, X_T1, 0)),
            BinaryOp::Shr => self.emit(rop(X_T0, 5, X_T0, X_T1, 0x20)), // arithmetic
            BinaryOp::Eq => {
                self.emit(rop(X_T2, 0, X_T0, X_T1, 0x20)); // sub t2,t0,t1
                self.emit(rop(X_T0, 3, X_ZERO, X_T2, 0)); // sltu t0,x0,t2
                self.emit(xori(X_T0, X_T0, 1))
            }
            BinaryOp::Ne => {
                self.emit(rop(X_T2, 0, X_T0, X_T1, 0x20));
                self.emit(rop(X_T0, 3, X_ZERO, X_T2, 0))
            }
            BinaryOp::Lt => self.emit(rop(X_T0, 2, X_T0, X_T1, 0)), // slt
            BinaryOp::Le => {
                self.emit(rop(X_T0, 2, X_T1, X_T0, 0)); // slt t0,t1,t0
                self.emit(xori(X_T0, X_T0, 1))
            }
            BinaryOp::Gt => self.emit(rop(X_T0, 2, X_T1, X_T0, 0)),
            BinaryOp::Ge => {
                self.emit(rop(X_T0, 2, X_T0, X_T1, 0));
                self.emit(xori(X_T0, X_T0, 1))
            }
            other => {
                return Err(VmnError::new(
                    span,
                    format!("operator '{other:?}' is not supported by VMN1"),
                ));
            }
        };
        self.store_slot(dst, X_T0);
        Ok(())
    }

    fn short_circuit(&mut self, op: BinaryOp, left: &Expr, right: &Expr) -> Result<u16, VmnError> {
        let dst = self.alloc_temp()?;
        let short_value = matches!(op, BinaryOp::LogicOr);
        let a = self.expr(left)?;
        self.load_slot(X_T0, a);
        let short_label = self.label();
        let branch = if short_value {
            bne(X_T0, X_ZERO, 0)
        } else {
            beq(X_T0, X_ZERO, 0)
        };
        self.emit_branch(branch, short_label);
        let b = self.expr(right)?;
        self.load_slot(X_T0, b);
        self.emit(rop(X_T0, 3, X_ZERO, X_T0, 0)); // sltu t0,x0,t0 (truthy)
        self.store_slot(dst, X_T0);
        let end = self.label();
        self.emit_jump(end);
        self.label_at(short_label);
        self.emit_li(X_T0, i32::from(short_value));
        self.store_slot(dst, X_T0);
        self.label_at(end);
        Ok(dst)
    }

    fn call_expr(
        &mut self,
        name: &str,
        args: &[Expr],
        span: Span,
        discard_result: bool,
    ) -> Result<u16, VmnError> {
        let upper = name.to_ascii_uppercase();
        match upper.as_str() {
            "PRINT" | "ALERT" | "BEEP" => return self.const_slot(0),
            "INT" => {
                if args.len() != 1 {
                    return Err(VmnError::new(span, "INT expects one argument"));
                }
                return self.expr(&args[0]);
            }
            "TIME" => {
                if !args.is_empty() {
                    return Err(VmnError::new(span, "TIME takes no arguments"));
                }
                let dst = self.alloc_temp()?;
                self.emit(sys(SYS_TIME, X_ZERO, X_T0));
                self.store_slot(dst, X_T0);
                return Ok(dst);
            }
            "RAND" => {
                let a = match args.len() {
                    0 => self.const_slot(100)?,
                    1 => {
                        let slot = self.expr(&args[0])?;
                        if self.slot_consts[slot as usize].is_some_and(|v| v < 0) {
                            return Err(VmnError::new(
                                span,
                                "RAND upper bound must be non-negative",
                            ));
                        }
                        slot
                    }
                    _ => return Err(VmnError::new(span, "RAND takes at most one argument")),
                };
                let dst = self.alloc_temp()?;
                self.load_slot(X_T0, a);
                self.emit(sys(SYS_RAND, X_T0, X_T0));
                self.store_slot(dst, X_T0);
                return Ok(dst);
            }
            "WAIT" => {
                let const_ms = match args.len() {
                    0 => Some(DEFAULT_KEY_MS),
                    1 => self.const_eval(&args[0]).ok(),
                    _ => return Err(VmnError::new(span, "WAIT takes at most one argument")),
                };
                if let Some(ms) = const_ms
                    && fits_imm10(ms)
                {
                    self.emit(pad_i(PAD_WAIT, X_ZERO, ms / 10));
                } else if args.len() == 1 {
                    self.emit_value_t0(&args[0])?;
                    self.emit(pad_r(PAD_R_WAIT, X_T0, X_ZERO, X_ZERO));
                } else {
                    let a = self.const_slot(DEFAULT_KEY_MS)?;
                    self.emit_wait(a, span)?;
                }
                return self.const_slot(0);
            }
            "AMIIBO" => {
                if args.len() != 1 {
                    return Err(VmnError::new(span, "AMIIBO expects one argument"));
                }
                let a = self.expr(&args[0])?;
                self.load_slot(X_T0, a);
                self.emit(sys(SYS_AMIIBO, X_T0, X_ZERO));
                return self.const_slot(0);
            }
            _ => {}
        }

        let func = *self
            .func_names
            .get(name)
            .ok_or_else(|| VmnError::new(span, format!("unknown function '{name}'")))?;
        self.emit_call_runtime(func, args, span, discard_result)
    }

    fn emit_call_runtime(
        &mut self,
        func: u16,
        args: &[Expr],
        span: Span,
        discard_result: bool,
    ) -> Result<u16, VmnError> {
        let base = self.temp_ptr;
        for _ in args {
            self.alloc_temp()?;
        }
        for (i, a) in args.iter().enumerate() {
            let r = self.expr(a)?;
            self.load_slot(X_T0, r);
            self.store_slot(base + i as u16, X_T0);
            self.slot_consts[(base + i as u16) as usize] = self.slot_consts[r as usize];
        }
        let dst = if discard_result {
            0
        } else {
            self.alloc_temp()?
        };
        // Entry is at index 0 (no frame push); user functions get a new frame.
        if func == 0 {
            return Err(VmnError::new(span, "recursive entry call is not supported"));
        }
        self.emit_frame_sp(func, false);
        for i in 0..args.len() {
            self.load_slot(X_T0, base + i as u16);
            self.emit(sw(X_SP, X_T0, 8 + 4 * i as i32));
        }
        self.emit_call(func, args.len());
        self.emit_frame_sp(func, true);
        if !discard_result {
            self.store_slot(dst, X_A0);
        }
        Ok(dst)
    }

    // ---- pad / stick ----
    fn emit_wait(&mut self, ms_slot: u16, span: Span) -> Result<(), VmnError> {
        if let Some(imm) = self.slot_consts[ms_slot as usize]
            && imm >= 0
            && imm % 10 == 0
            && fits_i12(imm / 10)
        {
            self.emit(pad_i(PAD_WAIT, X_ZERO, imm / 10));
        } else {
            self.load_slot(X_T0, ms_slot);
            self.emit(pad_r(PAD_R_WAIT, X_T0, X_ZERO, X_ZERO));
        }
        let _ = span;
        Ok(())
    }

    fn emit_key_tap(&mut self, code: u32, ms_slot: u16, span: Span) -> Result<(), VmnError> {
        if code <= 31
            && let Some(imm) = self.slot_consts[ms_slot as usize]
            && imm >= 0
            && imm % 10 == 0
            && fits_i12(imm / 10)
        {
            self.emit(pad_i(PAD_KEY_TAP, code, imm / 10));
        } else {
            self.emit_li(X_T0, code as i32);
            self.load_slot(X_T1, ms_slot);
            self.emit(pad_r(PAD_R_KEY_TAP, X_T0, X_T1, X_ZERO));
        }
        let _ = span;
        Ok(())
    }

    fn stick_args(
        &self,
        stick: &str,
        direction: &str,
        span: Span,
    ) -> Result<(u32, Option<u32>), VmnError> {
        let lr = keys::stick_index(stick)
            .ok_or_else(|| VmnError::new(span, format!("unknown stick '{stick}'")))?;
        if direction.eq_ignore_ascii_case("RESET") {
            return Ok((lr, None));
        }
        // VMN1 HAT direction codes: 0=TOP(UP), 1=TOP_RIGHT, 2=RIGHT,
        // 3=DOWN_RIGHT, 4=DOWN, 5=DOWN_LEFT, 6=LEFT, 7=TOP_LEFT.
        let dir = match direction.to_ascii_uppercase().as_str() {
            "UP" | "90" => 0,
            "UPRIGHT" | "45" => 1,
            "RIGHT" | "0" => 2,
            "DOWNRIGHT" | "315" => 3,
            "DOWN" | "270" => 4,
            "DOWNLEFT" | "225" => 5,
            "LEFT" | "180" => 6,
            "UPLEFT" | "135" => 7,
            _ => {
                return Err(VmnError::new(
                    span,
                    format!("VMN1 stick direction '{direction}' is not a cardinal/diagonal word"),
                ));
            }
        };
        Ok((lr, Some(dir)))
    }

    fn emit_stick_set(&mut self, lr: u32, x: u8, y: u8) {
        let packed = ((x as i32) << 8) | (y as i32);
        self.emit_li(X_T0, packed);
        self.emit(pad_r(PAD_R_STICK_SET, X_T0, X_ZERO, lr));
    }

    fn emit_stick_tap(&mut self, lr: u32, dir: u32, ms_slot: u16) {
        if lr == 0
            && let Some(imm) = self.slot_consts[ms_slot as usize]
            && imm >= 0
            && imm % 10 == 0
            && fits_i12(imm / 10)
        {
            self.emit(pad_i(PAD_STICK_TAP, dir, imm / 10));
        } else {
            let (x, y) = stick_dir_xy(dir);
            self.emit_li(X_T0, ((x as i32) << 8) | (y as i32));
            self.load_slot(X_T1, ms_slot);
            self.emit(pad_r(PAD_R_STICK_TAP, X_T0, X_T1, lr));
        }
    }

    // ---- final assembly ----
    fn finish(self) -> Result<VmnImage, VmnError> {
        let num_funcs = self.funcs.len();
        // Native stack sized for up to 1024 active frames, shrunk if needed so
        // `stack_bytes` fits the container's u16 field (archived spec limit).
        let mut lo = 1usize;
        let mut hi = STACK_DEPTH_BUDGET;
        while lo < hi {
            let mid = (lo + hi).div_ceil(2);
            if calc_stack_bytes(&self.funcs, mid) <= usize::from(u16::MAX) {
                lo = mid;
            } else {
                hi = mid - 1;
            }
        }
        let stack_bytes = calc_stack_bytes(&self.funcs, lo) as u16;
        let data_bytes = align8(4 * self.num_globals as usize);
        if data_bytes > usize::from(u16::MAX) {
            return Err(VmnError::new(
                Span::default(),
                format!("VMN1 data segment {data_bytes} exceeds u16 capacity (65535)"),
            ));
        }
        let data_bytes = data_bytes as u16;
        let ram_bytes = (data_bytes as u32) + (stack_bytes as u32);
        let simple_leaf: Vec<bool> = self
            .funcs
            .iter()
            .enumerate()
            .map(|(i, f)| i != 0 && f.num_slots == 0 && f.calls.is_empty())
            .collect();
        let simple_entry: Vec<bool> = self
            .funcs
            .iter()
            .enumerate()
            .map(|(i, f)| i == 0 && f.num_slots == 0 && f.calls.is_empty())
            .collect();
        let mut extra_strip: Vec<std::collections::HashSet<usize>> =
            vec![std::collections::HashSet::new(); num_funcs];
        for (i, f) in self.funcs.iter().enumerate() {
            let strip = &mut extra_strip[i];
            if simple_entry[i] {
                // No locals, temps or calls: entry never touches sp/s0.
                for k in 0..5 {
                    strip.insert(k);
                }
            }
            if simple_leaf[i] {
                strip.insert(0);
                strip.insert(1);
                strip.insert(2);
                for &ep in &f.epilogue_starts {
                    for k in 0..4 {
                        strip.insert(ep + k);
                    }
                }
            }
            for fix in &f.fixups {
                match fix.kind {
                    FixupKind::Frame(callee, _) if simple_leaf[callee as usize] => {
                        strip.insert(fix.at);
                    }
                    FixupKind::InitSp => {
                        if li(X_SP, ram_bytes as i32).len() == 1 {
                            strip.insert(fix.at + 1);
                        }
                    }
                    _ => {}
                }
            }
        }
        let mut dce_results: Vec<(Vec<u32>, Vec<usize>)> = Vec::with_capacity(num_funcs);
        for (i, f) in self.funcs.iter().enumerate() {
            dce_results.push(dce_function(f, &extra_strip[i]));
        }
        let mut bases = vec![0usize; num_funcs];
        let mut offset = 0usize;
        for (i, pair) in dce_results.iter().enumerate() {
            bases[i] = offset;
            offset += pair.0.len();
        }
        let mut text = Vec::with_capacity(offset);
        for (i, f) in self.funcs.iter().enumerate() {
            let (code, remap) = &dce_results[i];
            let base = bases[i];
            for w in code {
                text.push(*w);
            }
            for fix in &f.fixups {
                if *remap.get(fix.at).unwrap_or(&usize::MAX) == usize::MAX
                    && matches!(fix.kind, FixupKind::Frame(..) | FixupKind::InitSp)
                {
                    continue;
                }
                let at_local = *remap.get(fix.at).ok_or_else(|| {
                    VmnError::new(Span::default(), "internal VMN fixup lost in DCE")
                })?;
                if at_local == usize::MAX {
                    return Err(VmnError::new(
                        Span::default(),
                        "internal VMN fixup lost in DCE",
                    ));
                }
                let at = base + at_local;
                match fix.kind {
                    FixupKind::Branch(label) => {
                        let target = base + resolve_remap(remap, f.labels[label], code.len());
                        let delta = (target as i64 - at as i64) * 4;
                        if delta % 4 != 0 || delta.abs() > MAX_BRANCH_BYTES {
                            return Err(VmnError::new(
                                Span::default(),
                                "VMN1 branch offset out of ±4094B range",
                            ));
                        }
                        let u = delta as i32 as u32;
                        text[at] |= (((u >> 1) & 0xf) << 8)
                            | (((u >> 11) & 1) << 7)
                            | (((u >> 12) & 1) << 31)
                            | (((u >> 5) & 0x3f) << 25);
                    }
                    FixupKind::Jump(label) => {
                        let target = base + resolve_remap(remap, f.labels[label], code.len());
                        let delta = (target as i64 - at as i64) * 4;
                        patch_jal(&mut text[at], delta)?;
                    }
                    FixupKind::Call(callee, argc) => {
                        if argc != self.funcs[callee as usize].arity as usize {
                            return Err(VmnError::new(
                                Span::default(),
                                "VMN1 call argument count mismatch",
                            ));
                        }
                        let target = bases[callee as usize];
                        let delta = (target as i64 - at as i64) * 4;
                        patch_jal(&mut text[at], delta)?;
                    }
                    FixupKind::Frame(callee, restore) => {
                        let frame = self.frame_step(self.funcs[callee as usize].num_slots);
                        debug_assert!(frame < 2048);
                        let imm = if restore { frame } else { -frame };
                        let u = (imm as u32) & 0xfff;
                        text[at] = (text[at] & !(0xfff << 20)) | (u << 20);
                    }
                    FixupKind::InitSp => {
                        // Two reserved words at entry: LUI + ADDI forming `li sp, ram_bytes`.
                        let words = li(X_SP, ram_bytes as i32);
                        text[at] = words[0];
                        if words.len() > 1 {
                            text[at + 1] = words[1];
                        }
                    }
                }
            }
        }
        Ok(VmnImage {
            text,
            // 8-byte aligned so `data_bytes + stack_bytes` (initial sp) is 8-aligned.
            data_bytes,
            stack_bytes,
        })
    }
}

fn patch_jal(word: &mut u32, delta: i64) -> Result<(), VmnError> {
    if delta % 4 != 0 || delta.abs() > MAX_JAL_BYTES {
        return Err(VmnError::new(
            Span::default(),
            "VMN1 JAL offset out of ±1MiB range",
        ));
    }
    let u = delta as i32 as u32;
    *word = (*word & !(0xfffff << 12))
        | (((u >> 20) & 1) << 31)
        | (((u >> 1) & 0x3ff) << 21)
        | (((u >> 11) & 1) << 20)
        | (((u >> 12) & 0xff) << 12);
    Ok(())
}

/// Fixed-point liveness DCE: delete pure instructions whose destination register
/// is never read by any remaining instruction; repeat until stable. Branch
/// targets are pinned so word-index fixups can be remapped safely.
fn resolve_remap(remap: &[usize], idx: usize, out_len: usize) -> usize {
    let mut i = idx;
    while i < remap.len() {
        if remap[i] != usize::MAX {
            return remap[i];
        }
        i += 1;
    }
    out_len
}

fn dce_function(
    f: &FuncLayout,
    extra_strip: &std::collections::HashSet<usize>,
) -> (Vec<u32>, Vec<usize>) {
    let mut alive: Vec<bool> = (0..f.code.len())
        .map(|i| !extra_strip.contains(&i))
        .collect();
    for &label in &f.labels {
        if label < alive.len() && !extra_strip.contains(&label) {
            alive[label] = true;
        }
    }
    loop {
        // `a0` carries return values to callers, so writes to it are never dead
        // within this function's local liveness scan.
        let mut reads = HashSet::from([X_A0]);
        for (i, &w) in f.code.iter().enumerate() {
            if !alive[i] {
                continue;
            }
            let opcode = w & 0x7f;
            if opcode == OPCODE_BRANCH || opcode == OPCODE_JALR {
                reads.insert((w >> 15) & 0x1f);
                reads.insert((w >> 20) & 0x1f);
            } else if opcode == OPCODE_LOAD
                || opcode == OPCODE_OP_IMM
                || opcode == OPCODE_OP
                || opcode == OPCODE_LUI
                || opcode == OPCODE_STORE
                || opcode == OPCODE_PAD
                || opcode == OPCODE_SYS
                || opcode == OPCODE_SYSTEM
            {
                reads.insert((w >> 15) & 0x1f);
                if opcode == OPCODE_STORE || opcode == OPCODE_OP || opcode == OPCODE_PAD {
                    reads.insert((w >> 20) & 0x1f);
                }
            }
        }
        let mut changed = false;
        for (i, &w) in f.code.iter().enumerate() {
            if !alive[i] {
                continue;
            }
            let opcode = w & 0x7f;
            let is_pure = matches!(opcode, OPCODE_LOAD | OPCODE_OP_IMM | OPCODE_OP | OPCODE_LUI);
            let rd = (w >> 7) & 0x1f;
            if is_pure && rd != 0 && !reads.contains(&rd) {
                alive[i] = false;
                changed = true;
            }
        }
        if !changed {
            break;
        }
    }
    let mut remap = vec![usize::MAX; f.code.len()];
    let mut out = Vec::with_capacity(f.code.len());
    for (i, &w) in f.code.iter().enumerate() {
        if alive[i] {
            remap[i] = out.len();
            out.push(w);
        }
    }
    (out, remap)
}

fn calc_stack_bytes(funcs: &[FuncLayout], depth_cap: usize) -> usize {
    let calls: Vec<Vec<u16>> = funcs
        .iter()
        .map(|f| {
            f.calls
                .iter()
                .copied()
                .filter(|&c| (c as usize) < funcs.len() && c != 0)
                .collect()
        })
        .collect();
    let frame: Vec<usize> = funcs
        .iter()
        .map(|f| align8(8 + 4 * f.num_slots as usize))
        .collect();
    // Longest call path by byte budget, bounded by STACK_DEPTH_BUDGET active
    // frames so recursive cycles contribute cap * frame instead of stopping.
    // Worklist over (func, depth) states: polynomial and cycle-safe.
    let mut best = frame.first().copied().unwrap_or(64);
    let mut dist = vec![vec![None; depth_cap + 1]; funcs.len()];
    let mut queue = std::collections::VecDeque::new();
    if !funcs.is_empty() {
        dist[0][1] = Some(frame[0]);
        queue.push_back((0usize, 1usize));
        while let Some((u, depth)) = queue.pop_front() {
            let Some(bytes) = dist[u][depth] else {
                continue;
            };
            if bytes > best {
                best = bytes;
            }
            if depth >= depth_cap {
                continue;
            }
            for &v in &calls[u] {
                let v = v as usize;
                let next_bytes = bytes + frame[v];
                if dist[v][depth + 1].is_none_or(|old| next_bytes > old) {
                    dist[v][depth + 1] = Some(next_bytes);
                    queue.push_back((v, depth + 1));
                }
            }
        }
    }
    align8(best.max(64))
}

fn collect_assigned(stmts: &[Stmt], e: &mut Emitter) {
    for stmt in stmts {
        match &stmt.kind {
            StmtKind::Assign { target, .. } => {
                if let ExprKind::Variable { name } = &target.kind {
                    e.global_slot(name);
                }
            }
            StmtKind::For { spec, body } => {
                if let ForSpec::Range { variable, .. } = spec {
                    e.global_slot(variable);
                }
                collect_assigned(body, e);
            }
            StmtKind::If {
                branches,
                else_body,
            } => {
                for b in branches {
                    collect_assigned(&b.body, e);
                }
                if let Some(body) = else_body {
                    collect_assigned(body, e);
                }
            }
            StmtKind::While { body, .. } | StmtKind::Until { body, .. } => {
                collect_assigned(body, e);
            }
            _ => {}
        }
    }
}

fn collect_names(stmts: &[Stmt], out: &mut Vec<String>) {
    fn note(out: &mut Vec<String>, n: &str) {
        if !out.iter().any(|x| x == n) {
            out.push(n.to_owned());
        }
    }
    fn walk(e: &Expr, out: &mut Vec<String>) {
        match &e.kind {
            ExprKind::Variable { name } => note(out, name),
            ExprKind::Parenthesized(i) | ExprKind::Unary { operand: i, .. } => walk(i, out),
            ExprKind::Binary { left, right, .. } => {
                walk(left, out);
                walk(right, out);
            }
            ExprKind::Call { args, .. } => {
                for a in args {
                    walk(a, out);
                }
            }
            _ => {}
        }
    }
    for stmt in stmts {
        match &stmt.kind {
            StmtKind::Assign { target, value, .. } => {
                walk(target, out);
                walk(value, out);
            }
            StmtKind::ConstDecl { value, .. } => walk(value, out),
            StmtKind::If {
                branches,
                else_body,
            } => {
                for b in branches {
                    walk(&b.condition, out);
                    collect_names(&b.body, out);
                }
                if let Some(body) = else_body {
                    collect_names(body, out);
                }
            }
            StmtKind::While { condition, body } | StmtKind::Until { condition, body } => {
                walk(condition, out);
                collect_names(body, out);
            }
            StmtKind::For { spec, body } => {
                match spec {
                    ForSpec::Range {
                        variable, from, to, ..
                    } => {
                        note(out, variable);
                        walk(from, out);
                        walk(to, out);
                    }
                    ForSpec::Count(n) => walk(n, out),
                    ForSpec::Infinite => {}
                }
                collect_names(body, out);
            }
            StmtKind::Return(Some(e)) | StmtKind::Wait(e) => walk(e, out),
            StmtKind::KeyPress {
                duration: Some(d), ..
            }
            | StmtKind::StickPress {
                duration: Some(d), ..
            } => walk(d, out),
            StmtKind::Call { args, .. } => {
                for a in args {
                    walk(a, out);
                }
            }
            _ => {}
        }
    }
}

fn const_fold_bin(op: BinaryOp, a: i32, b: i32) -> Option<i32> {
    Some(match op {
        BinaryOp::Add => a.wrapping_add(b),
        BinaryOp::Sub => a.wrapping_sub(b),
        BinaryOp::Mul => a.wrapping_mul(b),
        BinaryOp::Div => {
            if b == 0 {
                return None;
            }
            a.wrapping_div(b)
        }
        BinaryOp::Rem => {
            if b == 0 {
                return None;
            }
            a.wrapping_rem(b)
        }
        BinaryOp::IntDiv => {
            if b == 0 {
                return None;
            }
            a.wrapping_add(b / 2).wrapping_div(b)
        }
        BinaryOp::BitAnd => a & b,
        BinaryOp::BitOr => a | b,
        BinaryOp::Xor => a ^ b,
        BinaryOp::Shl => a.wrapping_shl((b & 31) as u32),
        BinaryOp::Shr => a.wrapping_shr((b & 31) as u32),
        BinaryOp::Eq => i32::from(a == b),
        BinaryOp::Ne => i32::from(a != b),
        BinaryOp::Lt => i32::from(a < b),
        BinaryOp::Le => i32::from(a <= b),
        BinaryOp::Gt => i32::from(a > b),
        BinaryOp::Ge => i32::from(a >= b),
        BinaryOp::LogicAnd => i32::from(a != 0 && b != 0),
        BinaryOp::LogicOr => i32::from(a != 0 || b != 0),
        _ => return None,
    })
}
