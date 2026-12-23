//! AST → MCU lean **register-based, fixed-length** bytecode (M4).
//!
//! Consumes the [`easycon_ecs`] front end. The capability gate ([`crate::caps`])
//! rejects PC-only scripts first. Each function owns a register file: parameters
//! and named locals get fixed registers, expression temporaries are bump-allocated
//! and reused across statements. Globals are a shared array (`LoadG`/`StoreG`).
//! User functions are called by index with arguments in consecutive registers.

use std::collections::HashMap;

use easycon_ecs::{
    AssignOp, BinaryOp, Expr, ExprKind, ForSpec, KeyDirection, Literal, Stmt, StmtKind, Unit,
};

use crate::interp::Interp;
use crate::keys;
use crate::lean::{CompileError, FuncCode, Image, Op, StructDef, assign_bin, syscall};
use crate::value::{Value, strip_quotes};

const DEFAULT_KEY_MS: i32 = 50;

/// A resolved assignment base.
enum Base {
    Local(u8),
    Global(u16),
}

/// A path step; index steps carry their (pre-evaluated) index register.
enum Step {
    Field(u8),
    Index(u8),
}

struct Loop {
    breaks: Vec<usize>,
    continues: Vec<usize>,
}

struct Codegen {
    consts: Vec<Value>,
    const_vals: HashMap<String, Value>,
    structs: Vec<StructDef>,
    struct_names: HashMap<String, u16>,
    func_names: HashMap<String, u8>,
    global_slots: HashMap<String, u16>,
    num_globals: u32,
    names: Vec<String>,
    name_ids: HashMap<String, u8>,
    // current function register state
    regs: HashMap<String, u8>,
    num_fixed: u16,
    temp_ptr: u16,
    max_reg: u16,
    code: Vec<Op>,
    loops: Vec<Loop>,
    // TRE context: enclosing function name + its arity (params occupy regs
    // 0..arity), and the tail-recursion-elimination flag.
    current_func: Option<String>,
    current_arity: u8,
    tre: bool,
}

/// Compiles one or more modules into a lean image (gate + register codegen).
/// `tre` enables tail-recursion elimination (self tail calls reuse the frame).
pub fn compile(units: &[&Unit], tre: bool) -> Result<Image, CompileError> {
    for unit in units {
        let check = crate::caps::check_mcu(unit);
        if !check.compatible {
            return Err(CompileError(format!(
                "MCU-incompatible script: PC-only constructs {:?}",
                check.blockers
            )));
        }
    }

    let mut cg = Codegen {
        consts: Vec::new(),
        const_vals: HashMap::new(),
        structs: Vec::new(),
        struct_names: HashMap::new(),
        func_names: HashMap::new(),
        global_slots: HashMap::new(),
        num_globals: 0,
        names: Vec::new(),
        name_ids: HashMap::new(),
        regs: HashMap::new(),
        num_fixed: 0,
        temp_ptr: 0,
        max_reg: 0,
        code: Vec::new(),
        loops: Vec::new(),
        current_func: None,
        current_arity: 0,
        tre,
    };

    // Pass 1: register struct/function names; reject FFI.
    let mut funcs: Vec<(String, Vec<easycon_ecs::Param>, Vec<Stmt>)> = Vec::new();
    for unit in units {
        for stmt in &unit.statements {
            match &stmt.kind {
                StmtKind::StructDecl { name, fields } => {
                    let sid = cg.structs.len() as u16;
                    cg.struct_names.insert(name.clone(), sid);
                    cg.structs.push(StructDef {
                        name: name.clone(),
                        fields: fields.clone(),
                    });
                }
                StmtKind::Func {
                    name, params, body, ..
                } => {
                    let idx = (cg.func_names.len() + 1) as u8;
                    cg.func_names.insert(name.clone(), idx);
                    funcs.push((name.clone(), params.clone(), body.clone()));
                }
                StmtKind::ExternFunc { name, .. } => {
                    return Err(CompileError(format!(
                        "EXTERN '{name}' is not MCU-available"
                    )));
                }
                StmtKind::ConstDecl { name, value } => {
                    let v = cg.const_eval(value)?;
                    cg.const_vals.insert(name.clone(), v);
                }
                _ => {}
            }
        }
    }

    // Pass 2: collect global variables (top-level assignments across modules).
    for unit in units {
        collect_assigned(&unit.statements, &mut cg, true);
    }

    // Entry function (index 0): run each module's top-level in compile order.
    cg.begin_function(None, 0);
    for unit in units {
        cg.block(&unit.statements)?;
    }
    cg.emit(Op::Halt);
    let entry = cg.end_function(0);

    let mut func_codes = vec![entry];
    for (name, params, body) in funcs {
        let idx = cg.func_names[&name];
        cg.begin_function(Some(name.clone()), params.len() as u8);
        for (i, p) in params.iter().enumerate() {
            let r = cg.alloc_fixed()?;
            debug_assert_eq!(r as usize, i);
            cg.regs.insert(p.name.clone(), r);
        }
        // named locals used in the body (globals stay global; only genuinely
        // local names get a register, so a global read is not shadowed by an
        // uninitialized local slot).
        let mut locals = Vec::new();
        collect_names(&body, &mut locals);
        for n in locals {
            if !cg.regs.contains_key(&n) && !cg.global_slots.contains_key(&n) {
                let r = cg.alloc_fixed()?;
                cg.regs.insert(n, r);
            }
        }
        cg.block(&body)?;
        cg.emit(Op::RetVoid);
        func_codes.push(cg.end_function(params.len() as u8));
        let _ = idx;
    }

    Ok(Image {
        consts: cg.consts,
        num_globals: cg.num_globals,
        structs: cg.structs,
        names: cg.names,
        funcs: func_codes,
    })
}

/// Collects top-level assigned variable names as globals.
fn collect_assigned(stmts: &[Stmt], cg: &mut Codegen, globals: bool) {
    for stmt in stmts {
        match &stmt.kind {
            StmtKind::Assign { target, .. } => {
                if let ExprKind::Variable { name } = &target.kind
                    && globals
                {
                    cg.global_slot(name);
                }
            }
            StmtKind::For { spec, body } => {
                if let ForSpec::Range { variable, .. } = spec
                    && globals
                {
                    cg.global_slot(variable);
                }
                collect_assigned(body, cg, globals);
            }
            StmtKind::If {
                branches,
                else_body,
            } => {
                for b in branches {
                    collect_assigned(&b.body, cg, globals);
                }
                if let Some(e) = else_body {
                    collect_assigned(e, cg, globals);
                }
            }
            StmtKind::While { body, .. } | StmtKind::Until { body, .. } => {
                collect_assigned(body, cg, globals);
            }
            _ => {}
        }
    }
}

/// Collects variable names assigned/read in a function body (for local regs).
fn collect_names(stmts: &[Stmt], out: &mut Vec<String>) {
    fn note(out: &mut Vec<String>, n: &str) {
        if !out.iter().any(|x| x == n) {
            out.push(n.to_owned());
        }
    }
    fn walk_expr(e: &Expr, out: &mut Vec<String>) {
        match &e.kind {
            ExprKind::Variable { name } => note(out, name),
            ExprKind::Unary { operand, .. } => walk_expr(operand, out),
            ExprKind::Binary { left, right, .. } => {
                walk_expr(left, out);
                walk_expr(right, out);
            }
            ExprKind::Parenthesized(i) => walk_expr(i, out),
            ExprKind::Index { base, index } => {
                walk_expr(base, out);
                walk_expr(index, out);
            }
            ExprKind::Slice { base, start, end } => {
                walk_expr(base, out);
                if let Some(s) = start {
                    walk_expr(s, out);
                }
                if let Some(e) = end {
                    walk_expr(e, out);
                }
            }
            ExprKind::Field { base, .. } => walk_expr(base, out),
            ExprKind::ArrayLiteral { elements, .. } => {
                for el in elements {
                    walk_expr(el, out);
                }
            }
            ExprKind::Call { args, .. } => {
                for a in args {
                    walk_expr(a, out);
                }
            }
            _ => {}
        }
    }
    for stmt in stmts {
        match &stmt.kind {
            StmtKind::Assign { target, value, .. } => {
                walk_expr(target, out);
                walk_expr(value, out);
            }
            StmtKind::ConstDecl { value, .. } => walk_expr(value, out),
            StmtKind::If {
                branches,
                else_body,
            } => {
                for b in branches {
                    walk_expr(&b.condition, out);
                    collect_names(&b.body, out);
                }
                if let Some(e) = else_body {
                    collect_names(e, out);
                }
            }
            StmtKind::While { condition, body } | StmtKind::Until { condition, body } => {
                walk_expr(condition, out);
                collect_names(body, out);
            }
            StmtKind::For { spec, body } => {
                match spec {
                    ForSpec::Range {
                        variable, from, to, ..
                    } => {
                        note(out, variable);
                        walk_expr(from, out);
                        walk_expr(to, out);
                    }
                    ForSpec::Count(n) => walk_expr(n, out),
                    ForSpec::Infinite => {}
                }
                collect_names(body, out);
            }
            StmtKind::Return(Some(e)) => walk_expr(e, out),
            StmtKind::Wait(e) => walk_expr(e, out),
            StmtKind::KeyPress { duration, .. } | StmtKind::StickPress { duration, .. } => {
                if let Some(d) = duration {
                    walk_expr(d, out);
                }
            }
            StmtKind::Call { args, .. } => {
                for a in args {
                    walk_expr(a, out);
                }
            }
            _ => {}
        }
    }
}

impl Codegen {
    // ---- register allocation ----
    fn alloc_fixed(&mut self) -> Result<u8, CompileError> {
        if self.num_fixed >= 256 {
            return Err(CompileError("register overflow (>256 fixed)".into()));
        }
        let r = self.num_fixed as u8;
        self.num_fixed += 1;
        self.temp_ptr = self.temp_ptr.max(self.num_fixed);
        self.max_reg = self.max_reg.max(self.num_fixed);
        Ok(r)
    }

    fn alloc_temp(&mut self) -> Result<u8, CompileError> {
        if self.temp_ptr >= 256 {
            return Err(CompileError("register overflow (>256 temps)".into()));
        }
        let r = self.temp_ptr as u8;
        self.temp_ptr += 1;
        self.max_reg = self.max_reg.max(self.temp_ptr);
        Ok(r)
    }

    fn release_temps(&mut self) {
        self.temp_ptr = self.num_fixed;
    }

    fn begin_function(&mut self, name: Option<String>, arity: u8) {
        self.regs.clear();
        self.num_fixed = 0;
        self.temp_ptr = 0;
        self.max_reg = 0;
        self.code = Vec::new();
        self.loops.clear();
        self.current_func = name;
        self.current_arity = arity;
    }

    fn end_function(&mut self, arity: u8) -> FuncCode {
        FuncCode {
            arity,
            num_regs: self.max_reg,
            code: std::mem::take(&mut self.code),
        }
    }

    // ---- pools ----
    fn konst(&mut self, v: Value) -> u16 {
        if let Some(i) = self.consts.iter().position(|c| *c == v) {
            return i as u16;
        }
        let i = self.consts.len() as u16;
        self.consts.push(v);
        i
    }

    /// Compile-time evaluation of a constant declaration / reference (literals,
    /// other constants, and pure scalar arithmetic on them).
    fn const_eval(&self, e: &Expr) -> Result<Value, CompileError> {
        match &e.kind {
            ExprKind::Literal(lit) => Ok(match lit {
                Literal::Int(n) => Value::Int(*n),
                Literal::Float(f) => Value::Double(*f),
                Literal::Str(s) => Value::Str(strip_quotes(s)),
                Literal::Bool(b) => Value::Bool(*b),
            }),
            ExprKind::Constant { name } => self
                .const_vals
                .get(name)
                .cloned()
                .ok_or_else(|| CompileError(format!("undefined constant '_{name}'"))),
            ExprKind::Parenthesized(inner) => self.const_eval(inner),
            ExprKind::Unary { op, operand } => {
                let v = self.const_eval(operand)?;
                Interp::eval_unary(*op, v).map_err(CompileError)
            }
            ExprKind::Binary { op, left, right } => {
                let l = self.const_eval(left)?;
                let r = self.const_eval(right)?;
                Interp::eval_binary(*op, l, r).map_err(CompileError)
            }
            other => Err(CompileError(format!(
                "constant expression not supported on MCU: {other:?}"
            ))),
        }
    }

    fn name_id(&mut self, name: &str) -> u8 {
        if let Some(&i) = self.name_ids.get(name) {
            return i;
        }
        let i = self.names.len() as u8;
        self.name_ids.insert(name.to_owned(), i);
        self.names.push(name.to_owned());
        i
    }

    fn global_slot(&mut self, name: &str) -> u16 {
        if let Some(&g) = self.global_slots.get(name) {
            return g;
        }
        let g = self.num_globals as u16;
        self.num_globals += 1;
        self.global_slots.insert(name.to_owned(), g);
        g
    }

    fn emit(&mut self, op: Op) -> usize {
        let i = self.code.len();
        self.code.push(op);
        i
    }

    // ---- variable access ----
    fn read_var(&mut self, name: &str) -> Result<u8, CompileError> {
        if let Some(&r) = self.regs.get(name) {
            return Ok(r);
        }
        if let Some(&g) = self.global_slots.get(name) {
            let t = self.alloc_temp()?;
            self.emit(Op::LoadG { dst: t, g });
            return Ok(t);
        }
        Err(CompileError(format!("undefined variable '${name}'")))
    }

    fn store_var(&mut self, name: &str, src: u8) -> Result<(), CompileError> {
        if let Some(&r) = self.regs.get(name) {
            self.emit(Op::Move { dst: r, src });
            return Ok(());
        }
        if let Some(&g) = self.global_slots.get(name) {
            self.emit(Op::StoreG { g, src });
            return Ok(());
        }
        Err(CompileError(format!("undefined variable '${name}'")))
    }

    fn base_of(&mut self, name: &str) -> Result<Base, CompileError> {
        if let Some(&r) = self.regs.get(name) {
            return Ok(Base::Local(r));
        }
        if let Some(&g) = self.global_slots.get(name) {
            return Ok(Base::Global(g));
        }
        Err(CompileError(format!("undefined variable '${name}'")))
    }

    fn copy_base(&mut self, base: &Base) -> Result<u8, CompileError> {
        let t = self.alloc_temp()?;
        match base {
            Base::Local(r) => self.emit(Op::Move { dst: t, src: *r }),
            Base::Global(g) => self.emit(Op::LoadG { dst: t, g: *g }),
        };
        Ok(t)
    }

    fn store_base(&mut self, base: &Base, src: u8) {
        match base {
            Base::Local(r) => self.emit(Op::Move { dst: *r, src }),
            Base::Global(g) => self.emit(Op::StoreG { g: *g, src }),
        };
    }

    // ---- statements ----
    fn block(&mut self, stmts: &[Stmt]) -> Result<(), CompileError> {
        for s in stmts {
            self.stmt(s)?;
            self.release_temps();
        }
        Ok(())
    }

    fn stmt(&mut self, stmt: &Stmt) -> Result<(), CompileError> {
        match &stmt.kind {
            StmtKind::Empty
            | StmtKind::Import { .. }
            | StmtKind::StructDecl { .. }
            | StmtKind::StructField(_)
            | StmtKind::Func { .. } => Ok(()),
            StmtKind::ConstDecl { .. } => Ok(()), // hoisted in pass 1
            StmtKind::Assign {
                target, op, value, ..
            } => self.assign(target, *op, value),
            StmtKind::If {
                branches,
                else_body,
            } => self.if_chain(branches, else_body.as_deref()),
            StmtKind::While { condition, body } => {
                let start = self.code.len();
                let c = self.expr(condition)?;
                let jz = self.emit(Op::Jz { reg: c, t: 0 });
                self.loops.push(Loop {
                    breaks: Vec::new(),
                    continues: Vec::new(),
                });
                self.block(body)?;
                let lp = self.loops.pop().unwrap();
                self.emit(Op::Jump { t: start as u32 });
                let end = self.code.len() as u32;
                self.code[jz] = Op::Jz { reg: c, t: end };
                for b in lp.breaks {
                    self.code[b] = Op::Jump { t: end };
                }
                for ct in lp.continues {
                    self.code[ct] = Op::Jump { t: start as u32 };
                }
                Ok(())
            }
            StmtKind::Until { condition, body } => {
                let start = self.code.len();
                self.loops.push(Loop {
                    breaks: Vec::new(),
                    continues: Vec::new(),
                });
                self.block(body)?;
                let c = self.expr(condition)?;
                let jnz = self.emit(Op::Jnz { reg: c, t: 0 });
                self.emit(Op::Jump { t: start as u32 });
                let lp = self.loops.pop().unwrap();
                let end = self.code.len() as u32;
                self.code[jnz] = Op::Jnz { reg: c, t: end };
                for b in lp.breaks {
                    self.code[b] = Op::Jump { t: end };
                }
                for ct in lp.continues {
                    self.code[ct] = Op::Jump { t: start as u32 };
                }
                Ok(())
            }
            StmtKind::For { spec, body } => self.for_loop(spec, body),
            StmtKind::Return(Some(e)) => {
                // TRE: a direct self tail call reuses the frame — evaluate args
                // into temps, move them onto the param registers (0..arity), then
                // jump back to the function entry instead of Call+Ret. Args are
                // fully evaluated before any param register is overwritten, so
                // `f(n-1, acc+n)` reads the old params. The C VM needs no change
                // (Jump already exists); locals carry over (frame reuse).
                if self.tre
                    && let Some(args) =
                        crate::tailcall::self_call_args(e, self.current_func.as_deref())
                    && args.len() == self.current_arity as usize
                {
                    let base = self.arg_block(args)?;
                    for i in 0..self.current_arity {
                        self.emit(Op::Move {
                            dst: i,
                            src: base + i,
                        });
                    }
                    self.emit(Op::Jump { t: 0 });
                    return Ok(());
                }
                let r = self.expr(e)?;
                self.emit(Op::Ret { src: r });
                Ok(())
            }
            StmtKind::Return(None) => {
                self.emit(Op::RetVoid);
                Ok(())
            }
            StmtKind::Break { .. } => {
                let i = self.emit(Op::Jump { t: 0 });
                if let Some(lp) = self.loops.last_mut() {
                    lp.breaks.push(i);
                }
                Ok(())
            }
            StmtKind::Continue => {
                let i = self.emit(Op::Jump { t: 0 });
                if let Some(lp) = self.loops.last_mut() {
                    lp.continues.push(i);
                }
                Ok(())
            }
            StmtKind::Wait(e) => {
                let r = self.expr(e)?;
                self.emit(Op::Wait { src: r });
                Ok(())
            }
            StmtKind::KeyPress { key, duration } => {
                let code = keys::key_code(key).ok_or_else(|| CompileError(format!("key {key}")))?;
                let kc = self.konst(Value::Int(code as i32));
                let cr = self.alloc_temp()?;
                self.emit(Op::Const { dst: cr, k: kc });
                let dr = match duration {
                    Some(d) => self.expr(d)?,
                    None => {
                        let k = self.konst(Value::Int(DEFAULT_KEY_MS));
                        let r = self.alloc_temp()?;
                        self.emit(Op::Const { dst: r, k });
                        r
                    }
                };
                self.emit(Op::KeyClick { code: cr, dur: dr });
                Ok(())
            }
            StmtKind::KeyAction { key, direction } => {
                let code = keys::key_code(key).ok_or_else(|| CompileError(format!("key {key}")))?;
                let kc = self.konst(Value::Int(code as i32));
                let cr = self.alloc_temp()?;
                self.emit(Op::Const { dst: cr, k: kc });
                let down = matches!(direction, KeyDirection::Down);
                let k = self.konst(Value::Bool(down));
                let dr = self.alloc_temp()?;
                self.emit(Op::Const { dst: dr, k });
                self.emit(Op::KeyState { code: cr, down: dr });
                Ok(())
            }
            StmtKind::StickAction { stick, direction } => {
                let (x, y) = self.stick_xy(direction)?;
                let s = keys::stick_index(stick)
                    .ok_or_else(|| CompileError(format!("stick {stick}")))?;
                let sr = self.const_reg(Value::Int(s as i32))?;
                let xr = self.const_reg(Value::Int(x as i32))?;
                let yr = self.const_reg(Value::Int(y as i32))?;
                self.emit(Op::StickSet {
                    stick: sr,
                    x: xr,
                    y: yr,
                });
                Ok(())
            }
            StmtKind::StickPress {
                stick,
                direction,
                duration,
            } => {
                let (x, y) = self.stick_xy(direction)?;
                let s = keys::stick_index(stick)
                    .ok_or_else(|| CompileError(format!("stick {stick}")))?;
                let base = self.alloc_temp()?;
                let _ = self.alloc_temp()?;
                let _ = self.alloc_temp()?;
                let _ = self.alloc_temp()?;
                let sr = self.konst(Value::Int(s as i32));
                let xr = self.konst(Value::Int(x as i32));
                let yr = self.konst(Value::Int(y as i32));
                self.emit(Op::Const { dst: base, k: sr });
                self.emit(Op::Const {
                    dst: base + 1,
                    k: xr,
                });
                self.emit(Op::Const {
                    dst: base + 2,
                    k: yr,
                });
                let dr = match duration {
                    Some(d) => self.expr(d)?,
                    None => {
                        let k = self.konst(Value::Int(DEFAULT_KEY_MS));
                        let r = self.alloc_temp()?;
                        self.emit(Op::Const { dst: r, k });
                        r
                    }
                };
                self.emit(Op::Move {
                    dst: base + 3,
                    src: dr,
                });
                self.emit(Op::StickClick { base });
                Ok(())
            }
            StmtKind::Call { name, args, .. } => {
                if name.eq_ignore_ascii_case("print")
                    || name.eq_ignore_ascii_case("alert")
                    || name.eq_ignore_ascii_case("beep")
                {
                    // PRINT/ALERT/BEEP are console/buzzer output: elided from MCU
                    // bytecode (the MCU has no console or buzzer). Arguments are
                    // not evaluated.
                    Ok(())
                } else if name.eq_ignore_ascii_case("amiibo") {
                    let a = self.expr(&args[0])?;
                    self.emit(Op::Syscall {
                        num: syscall::AMIIBO,
                        a,
                        b: 0,
                        c: 0,
                    });
                    Ok(())
                } else {
                    self.call_expr(name, args)?;
                    Ok(())
                }
            }
            other => Err(CompileError(format!("statement not supported: {other:?}"))),
        }
    }

    fn const_reg(&mut self, v: Value) -> Result<u8, CompileError> {
        let k = self.konst(v);
        let r = self.alloc_temp()?;
        self.emit(Op::Const { dst: r, k });
        Ok(r)
    }

    /// First argument evaluated into a register, or a constant `default` when the
    /// call omits it (used by `RAND`/`WAIT` default parameters).
    fn default_arg(&mut self, args: &[Expr], default: i32) -> Result<u8, CompileError> {
        if args.is_empty() {
            self.const_reg(Value::Int(default))
        } else {
            self.expr(&args[0])
        }
    }

    fn stick_xy(&self, direction: &str) -> Result<(u8, u8), CompileError> {
        let degree = keys::direction_degree(direction)
            .ok_or_else(|| CompileError(format!("unknown direction '{direction}'")))?;
        Ok(keys::degree_to_xy(degree, 1.0))
    }

    fn if_chain(
        &mut self,
        branches: &[easycon_ecs::IfBranch],
        else_body: Option<&[Stmt]>,
    ) -> Result<(), CompileError> {
        let mut end_jumps = Vec::new();
        for (i, b) in branches.iter().enumerate() {
            let c = self.expr(&b.condition)?;
            let jz = self.emit(Op::Jz { reg: c, t: 0 });
            self.block(&b.body)?;
            let j = self.emit(Op::Jump { t: 0 });
            end_jumps.push(j);
            let next = self.code.len() as u32;
            self.code[jz] = Op::Jz { reg: c, t: next };
            let _ = i;
        }
        if let Some(e) = else_body {
            self.block(e)?;
        }
        let end = self.code.len() as u32;
        for j in end_jumps {
            self.code[j] = Op::Jump { t: end };
        }
        Ok(())
    }

    fn for_loop(&mut self, spec: &ForSpec, body: &[Stmt]) -> Result<(), CompileError> {
        match spec {
            ForSpec::Infinite => {
                let start = self.code.len();
                self.loops.push(Loop {
                    breaks: Vec::new(),
                    continues: Vec::new(),
                });
                self.block(body)?;
                let lp = self.loops.pop().unwrap();
                self.emit(Op::Jump { t: start as u32 });
                let end = self.code.len() as u32;
                for b in lp.breaks {
                    self.code[b] = Op::Jump { t: end };
                }
                for ct in lp.continues {
                    self.code[ct] = Op::Jump { t: start as u32 };
                }
                Ok(())
            }
            ForSpec::Count(n) => {
                let cnt = self.alloc_fixed()?;
                let nr = self.expr(n)?;
                self.emit(Op::Move { dst: cnt, src: nr });
                self.release_temps();
                let start = self.code.len();
                let jz = self.emit(Op::Jz { reg: cnt, t: 0 });
                self.loops.push(Loop {
                    breaks: Vec::new(),
                    continues: Vec::new(),
                });
                self.block(body)?;
                let lp = self.loops.pop().unwrap();
                let dec = self.code.len();
                let one = self.const_reg(Value::Int(1))?;
                let t = self.alloc_temp()?;
                self.emit(Op::Bin {
                    op: BinaryOp::Sub,
                    dst: t,
                    a: cnt,
                    b: one,
                });
                self.emit(Op::Move { dst: cnt, src: t });
                self.emit(Op::Jump { t: start as u32 });
                let end = self.code.len() as u32;
                self.code[jz] = Op::Jz { reg: cnt, t: end };
                for b in lp.breaks {
                    self.code[b] = Op::Jump { t: end };
                }
                for ct in lp.continues {
                    self.code[ct] = Op::Jump { t: dec as u32 };
                }
                Ok(())
            }
            ForSpec::Range {
                variable, from, to, ..
            } => {
                // A hidden counter register drives iteration; the loop variable
                // is a per-iteration snapshot, so body writes to it do NOT affect
                // iteration (.NET binds the FOR variable read-only). Upper bound
                // fixed at entry; zero iterations leave the variable at `lo`.
                let hi = self.alloc_fixed()?;
                let cnt = self.alloc_fixed()?;
                let fr = self.expr(from)?;
                self.emit(Op::Move { dst: cnt, src: fr });
                self.store_var(variable, fr)?;
                let tr = self.expr(to)?;
                self.emit(Op::Move { dst: hi, src: tr });
                self.release_temps();
                let start = self.code.len();
                let cond = self.alloc_temp()?;
                self.emit(Op::Bin {
                    op: BinaryOp::Le,
                    dst: cond,
                    a: cnt,
                    b: hi,
                });
                let jz = self.emit(Op::Jz { reg: cond, t: 0 });
                // Snapshot the counter into the loop variable each iteration.
                self.store_var(variable, cnt)?;
                self.loops.push(Loop {
                    breaks: Vec::new(),
                    continues: Vec::new(),
                });
                self.block(body)?;
                let lp = self.loops.pop().unwrap();
                let inc = self.code.len();
                let one = self.const_reg(Value::Int(1))?;
                let t = self.alloc_temp()?;
                self.emit(Op::Bin {
                    op: BinaryOp::Add,
                    dst: t,
                    a: cnt,
                    b: one,
                });
                self.emit(Op::Move { dst: cnt, src: t });
                self.emit(Op::Jump { t: start as u32 });
                let end = self.code.len() as u32;
                self.code[jz] = Op::Jz { reg: cond, t: end };
                for b in lp.breaks {
                    self.code[b] = Op::Jump { t: end };
                }
                for ct in lp.continues {
                    self.code[ct] = Op::Jump { t: inc as u32 };
                }
                Ok(())
            }
        }
    }

    // ---- assignment ----
    fn assign(&mut self, target: &Expr, op: AssignOp, value: &Expr) -> Result<(), CompileError> {
        match &target.kind {
            ExprKind::Variable { name } => {
                let mut v = self.expr(value)?;
                if let Some(bin) = assign_bin(op) {
                    let cur = self.read_var(name)?;
                    let t = self.alloc_temp()?;
                    self.emit(Op::Bin {
                        op: bin,
                        dst: t,
                        a: cur,
                        b: v,
                    });
                    v = t;
                }
                self.store_var(name, v)
            }
            ExprKind::Discard => {
                self.expr(value)?;
                Ok(())
            }
            ExprKind::Index { .. } | ExprKind::Field { .. } => {
                let (base, steps) = self.resolve_place(target)?;
                let mut v = self.expr(value)?;
                if let Some(bin) = assign_bin(op) {
                    let cur = self.read_place(&base, &steps)?;
                    let t = self.alloc_temp()?;
                    self.emit(Op::Bin {
                        op: bin,
                        dst: t,
                        a: cur,
                        b: v,
                    });
                    v = t;
                }
                self.write_place(&base, &steps, v)
            }
            other => Err(CompileError(format!(
                "assignment target not supported: {other:?}"
            ))),
        }
    }

    /// Resolves a place expression to a base + steps, evaluating index exprs once.
    fn resolve_place(&mut self, target: &Expr) -> Result<(Base, Vec<Step>), CompileError> {
        let mut steps = Vec::new();
        let mut cur = target;
        loop {
            match &cur.kind {
                ExprKind::Field { base, name } => {
                    let nid = self.name_id(name);
                    steps.push(Step::Field(nid));
                    cur = base;
                }
                ExprKind::Index { base, index } => {
                    let ir = self.expr(index)?;
                    steps.push(Step::Index(ir));
                    cur = base;
                }
                ExprKind::Variable { name } => {
                    let b = self.base_of(name)?;
                    steps.reverse();
                    return Ok((b, steps));
                }
                other => {
                    return Err(CompileError(format!("place base not supported: {other:?}")));
                }
            }
        }
    }

    fn read_place(&mut self, base: &Base, steps: &[Step]) -> Result<u8, CompileError> {
        let mut r = self.copy_base(base)?;
        for step in steps {
            let t = self.alloc_temp()?;
            match step {
                Step::Field(n) => self.emit(Op::GetField {
                    dst: t,
                    src: r,
                    name: *n,
                }),
                Step::Index(ir) => self.emit(Op::Index {
                    dst: t,
                    base: r,
                    idx: *ir,
                }),
            };
            r = t;
        }
        Ok(r)
    }

    fn write_place(&mut self, base: &Base, steps: &[Step], v: u8) -> Result<(), CompileError> {
        if steps.is_empty() {
            self.store_base(base, v);
            return Ok(());
        }
        // chain[0] = copy of base; navigate down copying each level.
        let mut chain = vec![self.copy_base(base)?];
        for step in &steps[..steps.len() - 1] {
            let t = self.alloc_temp()?;
            let prev = *chain.last().unwrap();
            match step {
                Step::Field(n) => self.emit(Op::GetField {
                    dst: t,
                    src: prev,
                    name: *n,
                }),
                Step::Index(ir) => self.emit(Op::Index {
                    dst: t,
                    base: prev,
                    idx: *ir,
                }),
            };
            chain.push(t);
        }
        // mutate the deepest container in place
        let last = *chain.last().unwrap();
        match steps.last().unwrap() {
            Step::Field(n) => self.emit(Op::SetField {
                dst: last,
                name: *n,
                src: v,
            }),
            Step::Index(ir) => self.emit(Op::SetIndex {
                dst: last,
                idx: *ir,
                src: v,
            }),
        };
        // write back up the chain
        for i in (0..steps.len() - 1).rev() {
            let parent = chain[i];
            let child = chain[i + 1];
            match &steps[i] {
                Step::Field(n) => self.emit(Op::SetField {
                    dst: parent,
                    name: *n,
                    src: child,
                }),
                Step::Index(ir) => self.emit(Op::SetIndex {
                    dst: parent,
                    idx: *ir,
                    src: child,
                }),
            };
        }
        self.store_base(base, chain[0]);
        Ok(())
    }

    // ---- expressions ----
    fn expr(&mut self, e: &Expr) -> Result<u8, CompileError> {
        match &e.kind {
            ExprKind::Literal(lit) => {
                let v = match lit {
                    Literal::Int(n) => Value::Int(*n),
                    Literal::Float(f) => Value::Double(*f),
                    Literal::Str(s) => Value::Str(strip_quotes(s)),
                    Literal::Bool(b) => Value::Bool(*b),
                };
                Ok(self.const_reg(v)?)
            }
            ExprKind::Variable { name } => self.read_var(name),
            ExprKind::Constant { name } => {
                let v = self
                    .const_vals
                    .get(name)
                    .cloned()
                    .ok_or_else(|| CompileError(format!("undefined constant '_{name}'")))?;
                Ok(self.const_reg(v)?)
            }
            ExprKind::Unary { op, operand } => {
                let r = self.expr(operand)?;
                let t = self.alloc_temp()?;
                self.emit(Op::Un {
                    op: *op,
                    dst: t,
                    src: r,
                });
                Ok(t)
            }
            ExprKind::Binary { op, left, right } => self.binary_expr(*op, left, right),
            ExprKind::Parenthesized(i) => self.expr(i),
            ExprKind::ArrayLiteral { elements, .. } => {
                let block = self.arg_block(elements)?;
                let t = self.alloc_temp()?;
                self.emit(Op::Array {
                    dst: t,
                    src: block,
                    n: elements.len() as u8,
                });
                Ok(t)
            }
            ExprKind::Index { base, index } => {
                let b = self.expr(base)?;
                let i = self.expr(index)?;
                let t = self.alloc_temp()?;
                self.emit(Op::Index {
                    dst: t,
                    base: b,
                    idx: i,
                });
                Ok(t)
            }
            ExprKind::Slice { base, start, end } => {
                let b = self.expr(base)?;
                let lo = match start {
                    Some(s) => self.expr(s)?,
                    None => self.const_reg(Value::Void)?,
                };
                let hi = match end {
                    Some(s) => self.expr(s)?,
                    None => self.const_reg(Value::Void)?,
                };
                let pair = self.alloc_temp()?;
                let _ = self.alloc_temp()?;
                self.emit(Op::Move { dst: pair, src: lo });
                self.emit(Op::Move {
                    dst: pair + 1,
                    src: hi,
                });
                let arr = self.alloc_temp()?;
                self.emit(Op::Array {
                    dst: arr,
                    src: pair,
                    n: 2,
                });
                let t = self.alloc_temp()?;
                self.emit(Op::Slice {
                    dst: t,
                    base: b,
                    pair: arr,
                });
                Ok(t)
            }
            ExprKind::Field { base, name } => {
                let b = self.expr(base)?;
                let nid = self.name_id(name);
                let t = self.alloc_temp()?;
                self.emit(Op::GetField {
                    dst: t,
                    src: b,
                    name: nid,
                });
                Ok(t)
            }
            ExprKind::StructInit { name } => {
                let sid = *self
                    .struct_names
                    .get(name)
                    .ok_or_else(|| CompileError(format!("unknown struct '{name}'")))?;
                let t = self.alloc_temp()?;
                self.emit(Op::NewStruct { dst: t, s: sid });
                Ok(t)
            }
            ExprKind::Call { callee, args } => match callee {
                easycon_ecs::Callee::Name { name, .. } => self.call_expr(name, args),
                easycon_ecs::Callee::Expr(_) => {
                    Err(CompileError("call through expression not supported".into()))
                }
            },
            ExprKind::RuntimeValue { name } => match name.as_str() {
                // __TIME__ is the runtime-value form of TIME(): elapsed ms via syscall.
                "__TIME__" => {
                    let t = self.alloc_temp()?;
                    self.emit(Op::Syscall {
                        num: syscall::TIME,
                        a: t,
                        b: 0,
                        c: 0,
                    });
                    Ok(t)
                }
                other => Err(CompileError(format!("unknown runtime value '{other}'"))),
            },
            other => Err(CompileError(format!("expression not supported: {other:?}"))),
        }
    }

    fn binary_expr(&mut self, op: BinaryOp, left: &Expr, right: &Expr) -> Result<u8, CompileError> {
        if matches!(op, BinaryOp::LogicAnd | BinaryOp::LogicOr) {
            return self.short_circuit(op, left, right);
        }
        let a = self.expr(left)?;
        let b = self.expr(right)?;
        let t = self.alloc_temp()?;
        self.emit(Op::Bin { op, dst: t, a, b });
        Ok(t)
    }

    fn short_circuit(
        &mut self,
        op: BinaryOp,
        left: &Expr,
        right: &Expr,
    ) -> Result<u8, CompileError> {
        // result register initialized to the short-circuit value
        let dst = self.alloc_temp()?;
        let sc = self.konst(Value::Bool(matches!(op, BinaryOp::LogicOr)));
        self.emit(Op::Const { dst, k: sc });
        let a = self.expr(left)?;
        let jmp = if matches!(op, BinaryOp::LogicAnd) {
            self.emit(Op::Jz { reg: a, t: 0 })
        } else {
            self.emit(Op::Jnz { reg: a, t: 0 })
        };
        let b = self.expr(right)?;
        // dst = truthy(b)
        let truth = self.konst(Value::Bool(true));
        let tr = self.alloc_temp()?;
        self.emit(Op::Const { dst: tr, k: truth });
        // dst = b ? true : false  -> use Jz on b
        let jz2 = self.emit(Op::Jz { reg: b, t: 0 });
        self.emit(Op::Move { dst, src: tr });
        let jend = self.emit(Op::Jump { t: 0 });
        let false_pos = self.code.len() as u32;
        let fals = self.konst(Value::Bool(false));
        self.emit(Op::Const { dst, k: fals });
        let end = self.code.len() as u32;
        self.code[jmp] = if matches!(op, BinaryOp::LogicAnd) {
            Op::Jz { reg: a, t: end }
        } else {
            Op::Jnz { reg: a, t: end }
        };
        self.code[jz2] = Op::Jz {
            reg: b,
            t: false_pos,
        };
        self.code[jend] = Op::Jump { t: end };
        Ok(dst)
    }

    /// Evaluates args into a consecutive register block, returns the base reg.
    fn arg_block(&mut self, args: &[Expr]) -> Result<u8, CompileError> {
        let base = self.temp_ptr as u8;
        for _ in 0..args.len() {
            self.alloc_temp()?;
        }
        for (i, a) in args.iter().enumerate() {
            let r = self.expr(a)?;
            self.emit(Op::Move {
                dst: base + i as u8,
                src: r,
            });
        }
        Ok(base)
    }

    fn call_expr(&mut self, name: &str, args: &[Expr]) -> Result<u8, CompileError> {
        if name.eq_ignore_ascii_case("LEN") {
            let a = self.expr(&args[0])?;
            let t = self.alloc_temp()?;
            self.emit(Op::Len { dst: t, src: a });
            return Ok(t);
        }
        if name.eq_ignore_ascii_case("INT") {
            let a = self.expr(&args[0])?;
            let t = self.alloc_temp()?;
            self.emit(Op::Int { dst: t, src: a });
            return Ok(t);
        }
        if name.eq_ignore_ascii_case("STRING") {
            let a = self.expr(&args[0])?;
            let t = self.alloc_temp()?;
            self.emit(Op::Str { dst: t, src: a });
            return Ok(t);
        }
        if name.eq_ignore_ascii_case("APPEND") {
            let a = self.expr(&args[0])?;
            let b = self.expr(&args[1])?;
            let t = self.alloc_temp()?;
            self.emit(Op::Append {
                dst: t,
                arr: a,
                item: b,
            });
            return Ok(t);
        }
        if name.eq_ignore_ascii_case("TIME") {
            // TIME() -> elapsed ms since script start, via syscall (destination
            // register `a` is the only operand). Takes no arguments.
            if !args.is_empty() {
                return Err(CompileError("TIME takes no arguments".into()));
            }
            let t = self.alloc_temp()?;
            self.emit(Op::Syscall {
                num: syscall::TIME,
                a: t,
                b: 0,
                c: 0,
            });
            return Ok(t);
        }
        if name.eq_ignore_ascii_case("BEEP") {
            // BEEP is silent on MCU (elided like PRINT); the expression form
            // yields VOID without emitting any instruction.
            return self.alloc_temp();
        }
        if name.eq_ignore_ascii_case("RAND") {
            // RAND(max) -> [0, max); default max = 100. Always emitted.
            let a = self.default_arg(args, 100)?;
            let t = self.alloc_temp()?;
            self.emit(Op::Rand { dst: t, src: a });
            return Ok(t);
        }
        if name.eq_ignore_ascii_case("WAIT") {
            // WAIT(ms) as a call form; default ms = 50. Result is VOID.
            let a = self.default_arg(args, 50)?;
            self.emit(Op::Wait { src: a });
            return self.alloc_temp();
        }
        let idx = *self
            .func_names
            .get(name)
            .ok_or_else(|| CompileError(format!("unknown function '{name}'")))?;
        let block = self.arg_block(args)?;
        let t = self.alloc_temp()?;
        self.emit(Op::Call {
            func: idx,
            src: block,
            dst: t,
        });
        Ok(t)
    }
}
