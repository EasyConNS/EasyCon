//! AST-level optimization passes shared by the PC TreeWalk interpreter and the
//! MCU lean codegen.
//!
//! Phase 1 is **conservative constant folding** on the nested AST — no SSA, no
//! CFG, no phi (the PC path deliberately interprets the tree directly). It borrows
//! the *intent* of .NET's SCCP / algebraic simplification but stays provably
//! semantics-preserving:
//!
//! * Literal scalar arithmetic / comparisons / unary ops fold by reusing the
//!   interpreter's own [`Interp::eval_binary`] / [`Interp::eval_unary`]. A fold is
//!   applied **only when evaluation succeeds and yields a scalar** (INT/DOUBLE/
//!   BOOL). Division-by-zero, unsupported operand types and string/array results
//!   are left untouched, so the runtime error fires at exactly the same point.
//! * Top-level `_NAME` constants whose value folds to a literal are inlined into
//!   *later* top-level statements, threading a constant environment in execution
//!   order (a redeclaration updates the environment). Function bodies get literal
//!   folding only — constant inlining there is deferred until binding/call-order
//!   analysis lands, because a function may run before a constant it reads is
//!   declared.
//!
//! Spans are preserved on folded nodes so diagnostics still point at the source.
//! The whole pass is gated by [`OptimizeOptions`] and the `ECS_OPT_DISABLE=1`
//! kill-switch (mirrors .NET's `ECS_DISABLE_GLOBAL_PROMOTION` discipline); the
//! opt-on / opt-off `RunOutput` equivalence test is the safety net.

use std::collections::{HashMap, HashSet};

use easycon_ecs::{Callee, Expr, ExprKind, ForSpec, IfBranch, Literal, Stmt, StmtKind, Unit};
use serde::{Deserialize, Serialize};

use crate::interp::Interp;
use crate::value::{Value, strip_quotes};

/// Optimization configuration. The default enables every landed pass; hosts can
/// disable individual passes (or set `ECS_OPT_DISABLE=1` to disable all).
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, deny_unknown_fields)]
pub struct OptimizeOptions {
    /// Fold literal scalar expressions and inline top-level literal constants.
    pub constant_folding: bool,
    /// Eliminate provably-dead code: constant-false branches, zero-iteration
    /// loops, and statements after a `RETURN`/`BREAK`/`CONTINUE` terminator.
    pub dead_code: bool,
    /// Drop user functions unreachable from the entry (top-level) call graph.
    pub unreachable_functions: bool,
    /// Eliminate direct self tail recursion (`RETURN f(args)` inside `f`) by
    /// reusing the frame instead of recursing. Unlike the AST passes above, this
    /// is lowered per-backend (PC trampoline / MCU `Jump 0`); the flag is threaded
    /// into both. **Semantic note:** an eliminated tail call no longer counts
    /// against the PC `MAX_CALL_DEPTH` guard, so a runaway tail-recursive script
    /// loops instead of erroring at the cap (matches .NET TRE and the C VM, which
    /// never capped depth). Well-formed scripts (depth < cap) are unaffected.
    pub tail_recursion: bool,
}

impl Default for OptimizeOptions {
    fn default() -> Self {
        Self {
            constant_folding: true,
            dead_code: true,
            unreachable_functions: true,
            tail_recursion: true,
        }
    }
}

impl OptimizeOptions {
    /// Effective TRE flag after the `ECS_OPT_DISABLE=1` kill-switch. The backends
    /// read this (the AST passes inline the same `&& !kill_switch()` guard).
    pub fn tre_enabled(&self) -> bool {
        self.tail_recursion && !kill_switch()
    }
}

fn kill_switch() -> bool {
    std::env::var("ECS_OPT_DISABLE").as_deref() == Ok("1")
}

/// Runs the enabled optimization pipeline over one parsed unit, in .NET's pass
/// order: constant folding → structured dead-code elimination → unreachable
/// function removal. Returns a clone unchanged when every pass is disabled.
pub fn optimize_unit(unit: &Unit, opts: &OptimizeOptions) -> Unit {
    let mut unit = if opts.constant_folding && !kill_switch() {
        fold_unit_consts(unit)
    } else {
        unit.clone()
    };
    if opts.dead_code && !kill_switch() {
        unit.statements = dce_stmts(&unit.statements);
    }
    if opts.unreachable_functions && !kill_switch() {
        unit = eliminate_unreachable_functions(unit);
    }
    unit
}

/// Runs the pipeline over a multi-module project. Constant folding threads one
/// environment across modules in compile order; unreachable-function removal
/// uses the whole-project call graph (entry = every module's top level).
pub fn optimize_units(units: &[&Unit], opts: &OptimizeOptions) -> Vec<Unit> {
    let mut folded: Vec<Unit> = if opts.constant_folding && !kill_switch() {
        fold_units_consts(units)
    } else {
        units.iter().map(|u| (*u).clone()).collect()
    };
    if opts.dead_code && !kill_switch() {
        for unit in &mut folded {
            unit.statements = dce_stmts(&unit.statements);
        }
    }
    if opts.unreachable_functions && !kill_switch() {
        folded = eliminate_unreachable_functions_project(folded);
    }
    folded
}

fn fold_unit_consts(unit: &Unit) -> Unit {
    let mut consts = HashMap::new();
    Unit {
        statements: fold_stmts(&unit.statements, &mut consts, true),
    }
}

fn fold_units_consts(units: &[&Unit]) -> Vec<Unit> {
    let mut consts = HashMap::new();
    units
        .iter()
        .map(|u| Unit {
            statements: fold_stmts(&u.statements, &mut consts, true),
        })
        .collect()
}

fn fold_stmts(stmts: &[Stmt], consts: &mut HashMap<String, Value>, inline: bool) -> Vec<Stmt> {
    stmts.iter().map(|s| fold_stmt(s, consts, inline)).collect()
}

fn fold_stmt(stmt: &Stmt, consts: &mut HashMap<String, Value>, inline: bool) -> Stmt {
    let kind = match &stmt.kind {
        StmtKind::ConstDecl { name, value } => {
            let value = fold_expr(value, consts, inline);
            // Record only literal-valued constants for inlining into later uses.
            match literal_value(&value) {
                Some(v) => {
                    consts.insert(name.clone(), v);
                }
                None => {
                    consts.remove(name);
                }
            }
            StmtKind::ConstDecl {
                name: name.clone(),
                value,
            }
        }
        StmtKind::Assign {
            target,
            op,
            value,
            type_clause,
        } => StmtKind::Assign {
            target: fold_expr(target, consts, inline),
            op: *op,
            value: fold_expr(value, consts, inline),
            type_clause: type_clause.clone(),
        },
        StmtKind::If {
            branches,
            else_body,
        } => StmtKind::If {
            branches: branches
                .iter()
                .map(|b| IfBranch {
                    condition: fold_expr(&b.condition, consts, inline),
                    body: fold_stmts(&b.body, consts, inline),
                    span: b.span,
                })
                .collect(),
            else_body: else_body.as_ref().map(|b| fold_stmts(b, consts, inline)),
        },
        StmtKind::While { condition, body } => StmtKind::While {
            condition: fold_expr(condition, consts, inline),
            body: fold_stmts(body, consts, inline),
        },
        StmtKind::Until { condition, body } => StmtKind::Until {
            condition: fold_expr(condition, consts, inline),
            body: fold_stmts(body, consts, inline),
        },
        StmtKind::For { spec, body } => StmtKind::For {
            spec: fold_for_spec(spec, consts, inline),
            body: fold_stmts(body, consts, inline),
        },
        StmtKind::Func {
            name,
            params,
            returns,
            body,
        } => StmtKind::Func {
            name: name.clone(),
            params: params.clone(),
            returns: returns.clone(),
            // Literal folding only inside functions: no constant inlining, since
            // call order relative to top-level constant initialization is unknown.
            body: fold_stmts(body, &mut HashMap::new(), false),
        },
        StmtKind::Return(expr) => {
            StmtKind::Return(expr.as_ref().map(|e| fold_expr(e, consts, inline)))
        }
        StmtKind::Wait(expr) => StmtKind::Wait(fold_expr(expr, consts, inline)),
        StmtKind::KeyPress { key, duration } => StmtKind::KeyPress {
            key: key.clone(),
            duration: duration.as_ref().map(|e| fold_expr(e, consts, inline)),
        },
        StmtKind::StickPress {
            stick,
            direction,
            duration,
        } => StmtKind::StickPress {
            stick: stick.clone(),
            direction: direction.clone(),
            duration: duration.as_ref().map(|e| fold_expr(e, consts, inline)),
        },
        StmtKind::Call {
            namespace,
            name,
            args,
        } => StmtKind::Call {
            namespace: namespace.clone(),
            name: name.clone(),
            args: args.iter().map(|a| fold_expr(a, consts, inline)).collect(),
        },
        // Empty / Import / StructField / StructDecl / ExternFunc / KeyAction /
        // StickAction / Break / Continue carry no foldable expression.
        other => other.clone(),
    };
    Stmt {
        kind,
        span: stmt.span,
        comment: stmt.comment.clone(),
    }
}

fn fold_for_spec(spec: &ForSpec, consts: &HashMap<String, Value>, inline: bool) -> ForSpec {
    match spec {
        ForSpec::Infinite => ForSpec::Infinite,
        ForSpec::Count(e) => ForSpec::Count(fold_expr(e, consts, inline)),
        ForSpec::Range { variable, from, to } => ForSpec::Range {
            variable: variable.clone(),
            from: fold_expr(from, consts, inline),
            to: fold_expr(to, consts, inline),
        },
    }
}

fn fold_expr(expr: &Expr, consts: &HashMap<String, Value>, inline: bool) -> Expr {
    let span = expr.span;
    let kind = match &expr.kind {
        ExprKind::Parenthesized(inner) => {
            ExprKind::Parenthesized(Box::new(fold_expr(inner, consts, inline)))
        }
        ExprKind::Constant { name } if inline => match consts.get(name).and_then(value_literal) {
            Some(lit) => ExprKind::Literal(lit),
            None => expr.kind.clone(),
        },
        ExprKind::Unary { op, operand } => {
            let operand = fold_expr(operand, consts, inline);
            if let ExprKind::Literal(lit) = &operand.kind
                && let Ok(v) = Interp::eval_unary(*op, literal_value_of(lit))
                && let Some(folded) = value_literal(&v)
            {
                ExprKind::Literal(folded)
            } else {
                ExprKind::Unary {
                    op: *op,
                    operand: Box::new(operand),
                }
            }
        }
        ExprKind::Binary { op, left, right } => {
            let left = fold_expr(left, consts, inline);
            let right = fold_expr(right, consts, inline);
            if let (ExprKind::Literal(l), ExprKind::Literal(r)) = (&left.kind, &right.kind)
                && let Ok(v) = Interp::eval_binary(*op, literal_value_of(l), literal_value_of(r))
                && let Some(folded) = value_literal(&v)
            {
                ExprKind::Literal(folded)
            } else {
                ExprKind::Binary {
                    op: *op,
                    left: Box::new(left),
                    right: Box::new(right),
                }
            }
        }
        ExprKind::ArrayLiteral {
            elements,
            element_type,
        } => ExprKind::ArrayLiteral {
            elements: elements
                .iter()
                .map(|e| fold_expr(e, consts, inline))
                .collect(),
            element_type: element_type.clone(),
        },
        ExprKind::Index { base, index } => ExprKind::Index {
            base: Box::new(fold_expr(base, consts, inline)),
            index: Box::new(fold_expr(index, consts, inline)),
        },
        ExprKind::Slice { base, start, end } => ExprKind::Slice {
            base: Box::new(fold_expr(base, consts, inline)),
            start: start
                .as_ref()
                .map(|e| Box::new(fold_expr(e, consts, inline))),
            end: end.as_ref().map(|e| Box::new(fold_expr(e, consts, inline))),
        },
        ExprKind::Field { base, name } => ExprKind::Field {
            base: Box::new(fold_expr(base, consts, inline)),
            name: name.clone(),
        },
        ExprKind::Call { callee, args } => ExprKind::Call {
            callee: match callee {
                Callee::Expr(e) => Callee::Expr(Box::new(fold_expr(e, consts, inline))),
                name => name.clone(),
            },
            args: args.iter().map(|a| fold_expr(a, consts, inline)).collect(),
        },
        _ => expr.kind.clone(),
    };
    Expr::new(kind, span)
}

/// The runtime value of a literal expression, if it is one.
fn literal_value(expr: &Expr) -> Option<Value> {
    match &expr.kind {
        ExprKind::Literal(lit) => Some(literal_value_of(lit)),
        _ => None,
    }
}

fn literal_value_of(lit: &Literal) -> Value {
    match lit {
        Literal::Int(n) => Value::Int(*n),
        Literal::Float(f) => Value::Double(*f),
        Literal::Bool(b) => Value::Bool(*b),
        Literal::Str(s) => Value::Str(strip_quotes(s)),
    }
}

/// Converts a scalar runtime value back to a literal. Strings/arrays/structs/void
/// are intentionally not folded back (quote round-tripping is lossy), so those
/// expressions stay for the interpreter to evaluate.
fn value_literal(v: &Value) -> Option<Literal> {
    match v {
        Value::Int(n) => Some(Literal::Int(*n)),
        Value::Double(f) => Some(Literal::Float(*f)),
        Value::Bool(b) => Some(Literal::Bool(*b)),
        _ => None,
    }
}

// ---------------------------------------------------------------------------
// Phase 2a: structured dead-code elimination.
//
// Only provably-never-executed code is removed, so no side effect is lost and no
// purity classifier is needed: a constant-false branch body never runs, a
// zero-iteration loop body never runs, and statements after a RETURN/BREAK/
// CONTINUE in the same block never run. Conditions are inspected *after* constant
// folding, so a folded literal condition drives the decision; a non-literal
// condition (e.g. a side-effecting call) is never treated as constant.
// ---------------------------------------------------------------------------

/// A hoisted declaration: `Interp::register` (and MCU codegen pass 1) collect
/// these from the top level before execution, so they survive even when they sit
/// after a terminator in the source order.
fn is_hoisted_decl(stmt: &Stmt) -> bool {
    matches!(
        stmt.kind,
        StmtKind::Func { .. } | StmtKind::StructDecl { .. } | StmtKind::ExternFunc { .. }
    )
}

fn is_terminator(stmt: &Stmt) -> bool {
    matches!(
        stmt.kind,
        StmtKind::Return(_) | StmtKind::Break { .. } | StmtKind::Continue
    )
}

fn is_falsy_literal(expr: &Expr) -> bool {
    literal_value(expr).is_some_and(|v| !v.truthy())
}

fn is_truthy_literal(expr: &Expr) -> bool {
    literal_value(expr).is_some_and(|v| v.truthy())
}

fn rebuild(stmt: &Stmt, kind: StmtKind) -> Stmt {
    Stmt {
        kind,
        span: stmt.span,
        comment: stmt.comment.clone(),
    }
}

fn dce_stmts(stmts: &[Stmt]) -> Vec<Stmt> {
    let mut out = Vec::new();
    let mut terminated = false;
    for stmt in stmts {
        // After a terminator only hoisted declarations remain reachable.
        if terminated && !is_hoisted_decl(stmt) {
            continue;
        }
        for folded in dce_stmt(stmt) {
            if terminated {
                if is_hoisted_decl(&folded) {
                    out.push(folded);
                }
            } else {
                let term = is_terminator(&folded);
                out.push(folded);
                if term {
                    terminated = true;
                }
            }
        }
    }
    out
}

/// DCE one statement, returning zero or more replacement statements (an `IF`
/// with an always-taken leading branch splices its body into the parent block).
fn dce_stmt(stmt: &Stmt) -> Vec<Stmt> {
    match &stmt.kind {
        StmtKind::If {
            branches,
            else_body,
        } => dce_if(stmt, branches, else_body),
        StmtKind::While { condition, body } => {
            if is_falsy_literal(condition) {
                return Vec::new();
            }
            vec![rebuild(
                stmt,
                StmtKind::While {
                    condition: condition.clone(),
                    body: dce_stmts(body),
                },
            )]
        }
        StmtKind::Until { condition, body } => vec![rebuild(
            stmt,
            StmtKind::Until {
                condition: condition.clone(),
                body: dce_stmts(body),
            },
        )],
        StmtKind::For { spec, body } => {
            // `FOR n` with a literal count whose integer value is <= 0 runs zero
            // times and binds no variable, so the whole loop is dead. (A non-int
            // count would error at run time; that error is preserved.)
            if let ForSpec::Count(count) = spec
                && let Some(v) = literal_value(count)
                && let Some(n) = v.as_int()
                && n <= 0
            {
                return Vec::new();
            }
            vec![rebuild(
                stmt,
                StmtKind::For {
                    spec: spec.clone(),
                    body: dce_stmts(body),
                },
            )]
        }
        StmtKind::Func {
            name,
            params,
            returns,
            body,
        } => vec![rebuild(
            stmt,
            StmtKind::Func {
                name: name.clone(),
                params: params.clone(),
                returns: returns.clone(),
                body: dce_stmts(body),
            },
        )],
        _ => vec![stmt.clone()],
    }
}

fn dce_if(stmt: &Stmt, branches: &[IfBranch], else_body: &Option<Vec<Stmt>>) -> Vec<Stmt> {
    let mut bs: Vec<IfBranch> = branches
        .iter()
        .map(|b| IfBranch {
            condition: b.condition.clone(),
            body: dce_stmts(&b.body),
            span: b.span,
        })
        .collect();
    let els: Option<Vec<Stmt>> = else_body.as_ref().map(|b| dce_stmts(b));

    // Constant-false branches never run; drop them wherever they sit.
    bs.retain(|b| !is_falsy_literal(&b.condition));

    // The first constant-true branch always wins when reached: everything after
    // it (later branches and ELSE) is dead.
    if let Some(pos) = bs.iter().position(|b| is_truthy_literal(&b.condition)) {
        let taken_body = bs[pos].body.clone();
        bs.truncate(pos);
        if bs.is_empty() {
            // Leading branch always taken: splice its body in place of the IF.
            return taken_body;
        }
        // Preceding non-constant branches stay; the taken branch becomes ELSE.
        return vec![rebuild(
            stmt,
            StmtKind::If {
                branches: bs,
                else_body: Some(taken_body),
            },
        )];
    }

    if bs.is_empty() {
        // Every branch was constant-false: the ELSE (or nothing) is all that runs.
        return els.unwrap_or_default();
    }
    vec![rebuild(
        stmt,
        StmtKind::If {
            branches: bs,
            else_body: els,
        },
    )]
}

// ---------------------------------------------------------------------------
// Phase 2b: unreachable user-function elimination (link-time DCE on the AST).
//
// ECS has no indirect calls (`Callee::Expr` is rejected at run time), so the
// static call graph over named user functions is closed. A breadth-first walk
// from the entry (every module's top level) marks reachable functions; the rest
// are dropped. This mirrors .NET's link-time DCE and shrinks the MCU ROM image.
// Namespace-qualified calls are matched by function name (conservative: keeps
// more), and struct/extern declarations are never removed here.
// ---------------------------------------------------------------------------

fn eliminate_unreachable_functions(unit: Unit) -> Unit {
    let reachable = reachable_functions(std::slice::from_ref(&unit));
    Unit {
        statements: filter_funcs(unit.statements, &reachable),
    }
}

fn eliminate_unreachable_functions_project(units: Vec<Unit>) -> Vec<Unit> {
    let reachable = reachable_functions(&units);
    units
        .into_iter()
        .map(|u| Unit {
            statements: filter_funcs(u.statements, &reachable),
        })
        .collect()
}

fn reachable_functions(units: &[Unit]) -> HashSet<String> {
    let mut declared: HashSet<String> = HashSet::new();
    for unit in units {
        for stmt in &unit.statements {
            if let StmtKind::Func { name, .. } = &stmt.kind {
                declared.insert(name.clone());
            }
        }
    }

    let mut calls: HashMap<String, HashSet<String>> = HashMap::new();
    let mut entry: HashSet<String> = HashSet::new();
    for unit in units {
        for stmt in &unit.statements {
            match &stmt.kind {
                StmtKind::Func { name, body, .. } => {
                    let mut set = HashSet::new();
                    collect_calls_stmts(body, &declared, &mut set);
                    calls.entry(name.clone()).or_default().extend(set);
                }
                _ => collect_calls_stmt(stmt, &declared, &mut entry),
            }
        }
    }

    let mut reachable: HashSet<String> = HashSet::new();
    let mut queue: Vec<String> = entry.into_iter().collect();
    while let Some(f) = queue.pop() {
        if reachable.insert(f.clone())
            && let Some(callees) = calls.get(&f)
        {
            for c in callees {
                queue.push(c.clone());
            }
        }
    }
    reachable
}

fn filter_funcs(stmts: Vec<Stmt>, reachable: &HashSet<String>) -> Vec<Stmt> {
    stmts
        .into_iter()
        .filter(|s| match &s.kind {
            StmtKind::Func { name, .. } => reachable.contains(name),
            _ => true,
        })
        .collect()
}

fn note_call(name: &str, declared: &HashSet<String>, out: &mut HashSet<String>) {
    if declared.contains(name) {
        out.insert(name.to_string());
    }
}

fn collect_calls_stmts(stmts: &[Stmt], declared: &HashSet<String>, out: &mut HashSet<String>) {
    for stmt in stmts {
        collect_calls_stmt(stmt, declared, out);
    }
}

fn collect_calls_stmt(stmt: &Stmt, declared: &HashSet<String>, out: &mut HashSet<String>) {
    match &stmt.kind {
        StmtKind::Call { name, args, .. } => {
            note_call(name, declared, out);
            for a in args {
                collect_calls_expr(a, declared, out);
            }
        }
        StmtKind::Assign { target, value, .. } => {
            collect_calls_expr(target, declared, out);
            collect_calls_expr(value, declared, out);
        }
        StmtKind::ConstDecl { value, .. } => collect_calls_expr(value, declared, out),
        StmtKind::If {
            branches,
            else_body,
        } => {
            for b in branches {
                collect_calls_expr(&b.condition, declared, out);
                collect_calls_stmts(&b.body, declared, out);
            }
            if let Some(e) = else_body {
                collect_calls_stmts(e, declared, out);
            }
        }
        StmtKind::While { condition, body } | StmtKind::Until { condition, body } => {
            collect_calls_expr(condition, declared, out);
            collect_calls_stmts(body, declared, out);
        }
        StmtKind::For { spec, body } => {
            match spec {
                ForSpec::Count(e) => collect_calls_expr(e, declared, out),
                ForSpec::Range { from, to, .. } => {
                    collect_calls_expr(from, declared, out);
                    collect_calls_expr(to, declared, out);
                }
                ForSpec::Infinite => {}
            }
            collect_calls_stmts(body, declared, out);
        }
        StmtKind::Return(Some(e)) | StmtKind::Wait(e) => collect_calls_expr(e, declared, out),
        StmtKind::KeyPress {
            duration: Some(e), ..
        }
        | StmtKind::StickPress {
            duration: Some(e), ..
        } => collect_calls_expr(e, declared, out),
        StmtKind::Func { body, .. } => collect_calls_stmts(body, declared, out),
        _ => {}
    }
}

fn collect_calls_expr(expr: &Expr, declared: &HashSet<String>, out: &mut HashSet<String>) {
    match &expr.kind {
        ExprKind::Call { callee, args } => {
            match callee {
                Callee::Name { name, .. } => note_call(name, declared, out),
                Callee::Expr(inner) => collect_calls_expr(inner, declared, out),
            }
            for a in args {
                collect_calls_expr(a, declared, out);
            }
        }
        ExprKind::Binary { left, right, .. } => {
            collect_calls_expr(left, declared, out);
            collect_calls_expr(right, declared, out);
        }
        ExprKind::Unary { operand, .. } | ExprKind::Parenthesized(operand) => {
            collect_calls_expr(operand, declared, out)
        }
        ExprKind::Index { base, index } => {
            collect_calls_expr(base, declared, out);
            collect_calls_expr(index, declared, out);
        }
        ExprKind::Slice { base, start, end } => {
            collect_calls_expr(base, declared, out);
            if let Some(s) = start {
                collect_calls_expr(s, declared, out);
            }
            if let Some(e) = end {
                collect_calls_expr(e, declared, out);
            }
        }
        ExprKind::Field { base, .. } => collect_calls_expr(base, declared, out),
        ExprKind::ArrayLiteral { elements, .. } => {
            for el in elements {
                collect_calls_expr(el, declared, out);
            }
        }
        _ => {}
    }
}
