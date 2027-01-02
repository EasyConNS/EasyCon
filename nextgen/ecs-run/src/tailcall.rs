//! Self-tail-call detection shared by the PC trampoline ([`crate::interp`]) and
//! the MCU lean codegen ([`crate::codegen`]).
//!
//! Tail-recursion elimination (TRE) rewrites a direct self tail call
//! `RETURN f(args)` inside `f` into a frame-reusing jump back to the function
//! entry, so a tail-recursive function runs in constant stack space. This mirrors
//! the *intent* of .NET's `SsaTailRecursionElimination` (self-recursion only,
//! direct tail position only) without SSA/phi: the nested AST / register ISA
//! needs no phi fixup.
//!
//! Detection is a pure predicate; the lowering is per-backend (PC: a
//! `Flow::TailCall` trampoline in `call_user`; MCU: arg-eval → param-register
//! moves → `Jump 0`). Both consume this one predicate so the trigger stays
//! identical across the dual end.

use easycon_ecs::{Callee, Expr, ExprKind};

/// If `e` is a direct call to `current_func` (no namespace), returns its argument
/// expressions — the TRE trigger for `RETURN f(args)` inside `f`.
///
/// Only a *bare* call qualifies: `RETURN f(x) + 1` (call in a binary) and
/// `t = f(x); RETURN t` are not tail calls and return `None`. Mutual recursion
/// (`current_func != callee`) is deliberately not eliminated.
pub(crate) fn self_call_args<'a>(e: &'a Expr, current_func: Option<&str>) -> Option<&'a [Expr]> {
    let func = current_func?;
    match &e.kind {
        ExprKind::Call { callee, args } => match callee {
            Callee::Name {
                namespace: None,
                name,
            } if name == func => Some(args),
            _ => None,
        },
        _ => None,
    }
}
