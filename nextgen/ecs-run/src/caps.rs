//! MCU compilability gate (capability check).
//!
//! A script may only be lowered to MCU bytecode if every builtin it uses is
//! MCU-available. Vision / OCR / ONNX / audio / FFI / most file syscalls are
//! PC-only. This is a **compile-time hard reject**, not a runtime degradation.
//!
//! The classification is ported from the .NET single source of truth
//! `src/EasyCon.Script/Binding/BuiltinFunctions.cs` (`BuiltinDescriptor.McuAvailable`).
//! Keep the two in sync; when in doubt, the .NET manifest wins.
//!
//! M1 limitation: this scans every function body directly (no call-graph
//! reachability yet), so it may over-reject a script that *defines* but never
//! calls a PC-only function. Reachability refinement lands with the linker (M4).

use easycon_ecs::{Callee, Expr, ExprKind, ForSpec, Stmt, StmtKind, Unit};

/// Outcome of the MCU capability check.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct McuCheck {
    /// True when every used builtin is MCU-available.
    pub compatible: bool,
    /// Names of the PC-only builtins / constructs that block MCU lowering.
    pub blockers: Vec<String>,
}

/// Builtins the C reference stub can execute (`McuAvailable: true` in .NET).
const MCU_AVAILABLE: &[&str] = &[
    "WAIT", "RAND", "APPEND", "LEN", "STRING", "INT", "ALERT", "ARG", "ENV", "AMIIBO", "FREAD",
    "FWRITE", "PRINT", "TIME", "BEEP",
];

/// Known builtins that are **not** MCU-available (`McuAvailable: false`).
const MCU_UNAVAILABLE: &[&str] = &[
    // stdlib utilities that punch native holes / file conveniences
    "ENCODE",
    "JQ",
    "READFILE",
    "WRITEFILE",
    "APPENDFILE",
    // file syscalls beyond FREAD/FWRITE
    "FOPEN",
    "FCLOSE",
    "FEOF",
    "FILE_EXISTS",
    // OCR / basic vision (capture / crop / template match / OCR)
    "FRAME",
    "ROI",
    "OCR",
    "OCR_INIT",
    "OCR_CONF",
    // audio
    "AUDIO_LOAD",
    "AUDIO_SCORE",
    "AUDIO_UNLOAD",
    // ONNX / vision net
    "NET_LOAD",
    "NET_OUT",
    "NET_RUNH",
    "NET_SCALE",
    "NET_FREE",
    "NET_UNLOAD",
    "NET_ARGMAX",
    "NET_ROWS",
    "NET_NORM",
    "NET_LABELS",
    "NET_LABEL",
    // YOLO / detection
    "YOLO_COUNT",
    "YOLO_CLS",
    "YOLO_SCORE",
    "YOLO_X1",
    "YOLO_Y1",
    "YOLO_X2",
    "YOLO_Y2",
    "DET_COUNT",
    "DET_X",
    "DET_Y",
    "DET_W",
    "DET_H",
    // lib-only capability holes (not user-visible, listed for completeness)
    "__CAPTURE__",
    "__TESSERACT__",
    "__ROI__",
    "__TESSERACT_INIT__",
    "__CTC_FOLD__",
    "__ENCODE__",
    "__JQ__",
    "__NET_IMAGE__",
    "__NET_IMAGE_FILE__",
    "__YOLO_DECODE__",
    "__DET_BOXES__",
];

/// `Some(true)`/`Some(false)` for known builtins, `None` for user functions.
fn builtin_mcu_available(name: &str) -> Option<bool> {
    let upper = name.to_ascii_uppercase();
    if MCU_AVAILABLE.contains(&upper.as_str()) {
        Some(true)
    } else if MCU_UNAVAILABLE.contains(&upper.as_str()) {
        Some(false)
    } else {
        None
    }
}

/// Checks whether `unit` can be lowered to MCU bytecode.
pub fn check_mcu(unit: &Unit) -> McuCheck {
    let mut blockers: Vec<String> = Vec::new();
    for stmt in &unit.statements {
        walk_stmt(stmt, &mut blockers);
    }
    McuCheck {
        compatible: blockers.is_empty(),
        blockers,
    }
}

fn note(blockers: &mut Vec<String>, name: String) {
    if !blockers.contains(&name) {
        blockers.push(name);
    }
}

fn walk_stmt(stmt: &Stmt, blockers: &mut Vec<String>) {
    match &stmt.kind {
        StmtKind::Empty
        | StmtKind::Import { .. }
        | StmtKind::StructField(_)
        | StmtKind::StructDecl { .. }
        | StmtKind::Break { .. }
        | StmtKind::Continue
        | StmtKind::KeyAction { .. }
        | StmtKind::StickAction { .. } => {}
        StmtKind::ConstDecl { value, .. } => walk_expr(value, blockers),
        StmtKind::Assign { target, value, .. } => {
            walk_expr(target, blockers);
            walk_expr(value, blockers);
        }
        StmtKind::If {
            branches,
            else_body,
        } => {
            for branch in branches {
                walk_expr(&branch.condition, blockers);
                walk_block(&branch.body, blockers);
            }
            if let Some(body) = else_body {
                walk_block(body, blockers);
            }
        }
        StmtKind::While { condition, body } | StmtKind::Until { condition, body } => {
            walk_expr(condition, blockers);
            walk_block(body, blockers);
        }
        StmtKind::For { spec, body } => {
            match spec {
                ForSpec::Infinite => {}
                ForSpec::Count(n) => walk_expr(n, blockers),
                ForSpec::Range { from, to, .. } => {
                    walk_expr(from, blockers);
                    walk_expr(to, blockers);
                }
            }
            walk_block(body, blockers);
        }
        StmtKind::Func { body, .. } => walk_block(body, blockers),
        StmtKind::ExternFunc { name, .. } => {
            // FFI is never MCU-available.
            note(blockers, format!("EXTERN:{name}"));
        }
        StmtKind::Return(Some(expr)) => walk_expr(expr, blockers),
        StmtKind::Return(None) => {}
        StmtKind::Wait(expr) => walk_expr(expr, blockers),
        StmtKind::KeyPress { duration, .. } | StmtKind::StickPress { duration, .. } => {
            if let Some(d) = duration {
                walk_expr(d, blockers);
            }
        }
        StmtKind::Call { name, args, .. } => {
            classify_call(name, blockers);
            for arg in args {
                walk_expr(arg, blockers);
            }
        }
    }
}

fn walk_block(body: &[Stmt], blockers: &mut Vec<String>) {
    for stmt in body {
        walk_stmt(stmt, blockers);
    }
}

fn walk_expr(expr: &Expr, blockers: &mut Vec<String>) {
    match &expr.kind {
        ExprKind::Literal(_)
        | ExprKind::Variable { .. }
        | ExprKind::Constant { .. }
        | ExprKind::RuntimeValue { .. }
        | ExprKind::StructInit { .. }
        | ExprKind::Discard
        | ExprKind::Error => {}
        ExprKind::ImageLabel { name } => {
            // @label implies capture/vision.
            note(blockers, format!("@{name}"));
        }
        ExprKind::Unary { operand, .. } => walk_expr(operand, blockers),
        ExprKind::Binary { left, right, .. } => {
            walk_expr(left, blockers);
            walk_expr(right, blockers);
        }
        ExprKind::Parenthesized(inner) => walk_expr(inner, blockers),
        ExprKind::ArrayLiteral { elements, .. } => {
            for el in elements {
                walk_expr(el, blockers);
            }
        }
        ExprKind::Index { base, index } => {
            walk_expr(base, blockers);
            walk_expr(index, blockers);
        }
        ExprKind::Slice { base, start, end } => {
            walk_expr(base, blockers);
            if let Some(s) = start {
                walk_expr(s, blockers);
            }
            if let Some(e) = end {
                walk_expr(e, blockers);
            }
        }
        ExprKind::Field { base, .. } => walk_expr(base, blockers),
        ExprKind::Call { callee, args } => {
            if let Callee::Name { name, .. } = callee {
                classify_call(name, blockers);
            }
            for arg in args {
                walk_expr(arg, blockers);
            }
        }
    }
}

fn classify_call(name: &str, blockers: &mut Vec<String>) {
    if builtin_mcu_available(name) == Some(false) {
        note(blockers, name.to_ascii_uppercase());
    }
}
