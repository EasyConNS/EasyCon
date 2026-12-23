//! TreeWalk interpreter over the `easycon-ecs` AST (PC execution path).
//!
//! M0: scalar variables/constants, assignment, `FOR` (range/count),
//! `IF`/`WHILE`/`UNTIL`, key/stick/wait events and `PRINT`/`ALERT`.
//! M1: arrays, string ops (`&`/`in`/index), slices, `LEN`, `AMIIBO`.
//! M2: named functions (recursion), structs (nested field access), wide values
//! (DOUBLE) and `APPEND`/`INT`/`STRING`. Imports are a later milestone and fail
//! loudly here rather than being silently mis-executed.

use std::collections::{HashMap, HashSet};
use std::rc::Rc;

use easycon_ecs::{
    ArrayShape, AssignOp, BinaryOp, Callee, Expr, ExprKind, FieldType, ForSpec, KeyDirection,
    Literal, Param, Stmt, StmtKind, StructField, UnaryOp,
};

use crate::host::Host;
use crate::keys;
use crate::value::{Value, strip_quotes};

/// Default key press duration in ms (`RCLICK` with no argument).
const DEFAULT_KEY_MS: i32 = 50;

/// Recursion guard so a runaway script errors instead of overflowing the stack.
const MAX_CALL_DEPTH: usize = 1024;

/// Loop control flow propagated out of a statement block.
enum Flow {
    Normal,
    Break,
    Continue,
    Return(Value),
    /// A direct self tail call (`RETURN f(args)` inside `f`) with its arguments
    /// already evaluated in the current frame. Propagates to `call_user` like
    /// `Return`, but there it rebinds the params and re-runs the body instead of
    /// recursing (tail-recursion elimination). See [`crate::tailcall`].
    TailCall(Vec<Value>),
}

/// A registered user function.
struct FuncDef {
    params: Vec<Param>,
    body: Vec<Stmt>,
}

/// A registered struct type.
struct StructDef {
    fields: Vec<StructField>,
}

/// One step of a resolved assignment place (lvalue).
enum Step {
    Var(String),
    Field(String),
    Index(i32),
}

/// A TreeWalk interpreter with a dynamic environment.
pub struct Interp<'h> {
    /// Scope stack; `scopes[0]` is the global scope. Function calls swap in a
    /// fresh `[global, local]` stack (frame-private locals, lexical isolation);
    /// reads fall through to the global scope only.
    scopes: Vec<HashMap<String, Value>>,
    consts: HashMap<String, Value>,
    funcs: HashMap<String, Rc<FuncDef>>,
    structs: HashMap<String, Rc<StructDef>>,
    externs: HashSet<String>,
    depth: usize,
    /// Name of the function whose body is currently executing (the enclosing
    /// frame), used to recognize a direct self tail call. `None` at top level.
    current_func: Option<String>,
    /// Tail-recursion elimination flag (threaded from `OptimizeOptions`).
    tre: bool,
    /// In project mode `IMPORT` is resolved by module discovery, so the statement
    /// itself is a no-op at run time; single-file mode rejects it loudly.
    project_mode: bool,
    host: &'h mut Host,
}

impl<'h> Interp<'h> {
    /// Creates an interpreter writing into `host`.
    pub fn new(host: &'h mut Host) -> Self {
        Self {
            scopes: vec![HashMap::new()],
            consts: HashMap::new(),
            funcs: HashMap::new(),
            structs: HashMap::new(),
            externs: HashSet::new(),
            depth: 0,
            current_func: None,
            tre: true,
            project_mode: false,
            host,
        }
    }

    /// Enables/disables tail-recursion elimination (from `OptimizeOptions`).
    pub fn set_tail_recursion(&mut self, on: bool) {
        self.tre = on;
    }

    /// Executes a whole compilation unit.
    pub fn exec_unit(&mut self, stmts: &[Stmt]) -> Result<(), String> {
        self.register(stmts);
        self.exec_block(stmts)?;
        Ok(())
    }

    /// Executes a multi-module project: every module's declarations are hoisted
    /// first (so functions/structs are visible across the closure), then each
    /// module's top-level code runs in compile order (main last, so library
    /// constants are initialized before main uses them).
    pub fn exec_project(&mut self, units: &[&easycon_ecs::Unit]) -> Result<(), String> {
        self.project_mode = true;
        for unit in units {
            self.register(&unit.statements);
        }
        for unit in units {
            self.exec_block(&unit.statements)?;
        }
        Ok(())
    }

    /// Hoists function/struct/extern declarations so they are visible regardless
    /// of source order (matches .NET binding, which collects declarations first).
    fn register(&mut self, stmts: &[Stmt]) {
        for stmt in stmts {
            match &stmt.kind {
                StmtKind::Func {
                    name, params, body, ..
                } => {
                    self.funcs.insert(
                        name.clone(),
                        Rc::new(FuncDef {
                            params: params.clone(),
                            body: body.clone(),
                        }),
                    );
                }
                StmtKind::StructDecl { name, fields } => {
                    self.structs.insert(
                        name.clone(),
                        Rc::new(StructDef {
                            fields: fields.clone(),
                        }),
                    );
                }
                StmtKind::ExternFunc { name, .. } => {
                    self.externs.insert(name.clone());
                }
                _ => {}
            }
        }
    }

    // ---- scope helpers ----

    fn lookup(&self, name: &str) -> Option<Value> {
        self.scopes.iter().rev().find_map(|s| s.get(name).cloned())
    }

    fn set_var(&mut self, name: &str, v: Value) {
        self.scopes.last_mut().unwrap().insert(name.to_owned(), v);
    }

    /// Assignment store: reuse the scope that already declares `name` (walking
    /// outward, so an existing global is written in place), else declare in the
    /// current scope. Mirrors .NET `BindVariableDeclaration` (TryLookupVar first).
    fn store_var(&mut self, name: &str, v: Value) {
        for scope in self.scopes.iter_mut().rev() {
            if scope.contains_key(name) {
                scope.insert(name.to_owned(), v);
                return;
            }
        }
        self.scopes.last_mut().unwrap().insert(name.to_owned(), v);
    }

    fn var_mut(&mut self, name: &str) -> Result<&mut Value, String> {
        for scope in self.scopes.iter_mut().rev() {
            if let Some(v) = scope.get_mut(name) {
                return Ok(v);
            }
        }
        Err(format!("undefined variable '${name}'"))
    }

    fn exec_block(&mut self, stmts: &[Stmt]) -> Result<Flow, String> {
        for stmt in stmts {
            match self.exec_stmt(stmt)? {
                Flow::Normal => {}
                flow => return Ok(flow),
            }
        }
        Ok(Flow::Normal)
    }

    fn exec_stmt(&mut self, stmt: &Stmt) -> Result<Flow, String> {
        match &stmt.kind {
            StmtKind::Empty => Ok(Flow::Normal),
            StmtKind::Import { .. } => {
                if self.project_mode {
                    // Already resolved by module discovery.
                    Ok(Flow::Normal)
                } else {
                    Err("IMPORT requires the project path (run_project)".into())
                }
            }
            // Declarations were hoisted in `exec_unit`.
            StmtKind::Func { .. } | StmtKind::StructDecl { .. } | StmtKind::ExternFunc { .. } => {
                Ok(Flow::Normal)
            }
            StmtKind::ConstDecl { name, value } => {
                let v = self.eval(value)?;
                self.consts.insert(name.clone(), v);
                Ok(Flow::Normal)
            }
            StmtKind::Assign {
                target, op, value, ..
            } => {
                self.exec_assign(target, *op, value)?;
                Ok(Flow::Normal)
            }
            StmtKind::For { spec, body } => self.exec_for(spec, body),
            StmtKind::While { condition, body } => {
                while self.eval(condition)?.truthy() {
                    match self.exec_block(body)? {
                        Flow::Break => break,
                        Flow::Normal | Flow::Continue => {}
                        flow => return Ok(flow),
                    }
                }
                Ok(Flow::Normal)
            }
            StmtKind::Until { condition, body } => {
                loop {
                    match self.exec_block(body)? {
                        Flow::Break => break,
                        Flow::Normal | Flow::Continue => {}
                        flow => return Ok(flow),
                    }
                    if self.eval(condition)?.truthy() {
                        break;
                    }
                }
                Ok(Flow::Normal)
            }
            StmtKind::If {
                branches,
                else_body,
            } => {
                for branch in branches {
                    if self.eval(&branch.condition)?.truthy() {
                        return self.exec_block(&branch.body);
                    }
                }
                if let Some(body) = else_body {
                    return self.exec_block(body);
                }
                Ok(Flow::Normal)
            }
            StmtKind::Return(expr) => {
                let Some(e) = expr else {
                    return Ok(Flow::Return(Value::Void));
                };
                // TRE: a direct self tail call evaluates its args in this frame
                // and signals the trampoline instead of recursing.
                if self.tre
                    && let Some(args) =
                        crate::tailcall::self_call_args(e, self.current_func.as_deref())
                {
                    let mut vals = Vec::with_capacity(args.len());
                    for a in args {
                        vals.push(self.eval(a)?);
                    }
                    return Ok(Flow::TailCall(vals));
                }
                let v = self.eval(e)?;
                Ok(Flow::Return(v))
            }
            StmtKind::Wait(expr) => {
                let ms = self.eval(expr)?.as_int().ok_or("WAIT needs an integer")?;
                self.host.wait(ms);
                Ok(Flow::Normal)
            }
            StmtKind::KeyPress { key, duration } => {
                let code = keys::key_code(key).ok_or_else(|| format!("unknown key '{key}'"))?;
                let ms = match duration {
                    None => DEFAULT_KEY_MS,
                    Some(e) => self
                        .eval(e)?
                        .as_int()
                        .ok_or("key duration needs an integer")?,
                };
                self.host.key(code, ms);
                Ok(Flow::Normal)
            }
            StmtKind::KeyAction { key, direction } => {
                let code = keys::key_code(key).ok_or_else(|| format!("unknown key '{key}'"))?;
                let down = matches!(direction, KeyDirection::Down);
                self.host.key_state(code, down);
                Ok(Flow::Normal)
            }
            StmtKind::StickPress {
                stick,
                direction,
                duration,
            } => {
                let s =
                    keys::stick_index(stick).ok_or_else(|| format!("unknown stick '{stick}'"))?;
                let (x, y) = self.stick_xy(direction)?;
                match duration {
                    None => self.host.stick_set(s, x, y),
                    Some(e) => {
                        let ms = self
                            .eval(e)?
                            .as_int()
                            .ok_or("stick duration needs an integer")?;
                        self.host.stick_click(s, x, y, ms);
                    }
                }
                Ok(Flow::Normal)
            }
            StmtKind::StickAction { stick, direction } => {
                let s =
                    keys::stick_index(stick).ok_or_else(|| format!("unknown stick '{stick}'"))?;
                let (x, y) = self.stick_xy(direction)?;
                self.host.stick_set(s, x, y);
                Ok(Flow::Normal)
            }
            StmtKind::Call {
                namespace,
                name,
                args,
            } => {
                self.exec_call(namespace.as_deref(), name, args)?;
                Ok(Flow::Normal)
            }
            StmtKind::Break { .. } => Ok(Flow::Break),
            StmtKind::Continue => Ok(Flow::Continue),
            other => Err(format!("statement not supported yet: {other:?}")),
        }
    }

    fn exec_for(&mut self, spec: &ForSpec, body: &[Stmt]) -> Result<Flow, String> {
        match spec {
            ForSpec::Range { variable, from, to } => {
                let lo = self
                    .eval(from)?
                    .as_int()
                    .ok_or("FOR bound needs an integer")?;
                let hi = self
                    .eval(to)?
                    .as_int()
                    .ok_or("FOR bound needs an integer")?;
                // A hidden counter drives iteration; the loop variable is a
                // per-iteration snapshot, so a body that writes it does NOT
                // affect iteration. (.NET binds the FOR variable read-only and
                // rejects body writes; for valid programs iteration is therefore
                // independent of the variable's body value.) Upper bound fixed at
                // entry; zero iterations leave the variable at `lo` (.NET init).
                let mut counter = lo;
                self.store_var(variable, Value::Int(lo));
                while counter <= hi {
                    self.store_var(variable, Value::Int(counter));
                    match self.exec_block(body)? {
                        Flow::Break => break,
                        Flow::Normal | Flow::Continue => {}
                        flow => return Ok(flow),
                    }
                    counter += 1;
                }
            }
            ForSpec::Count(count) => {
                let n = self
                    .eval(count)?
                    .as_int()
                    .ok_or("FOR count needs an integer")?;
                for _ in 0..n.max(0) {
                    match self.exec_block(body)? {
                        Flow::Break => break,
                        Flow::Normal | Flow::Continue => {}
                        flow => return Ok(flow),
                    }
                }
            }
            ForSpec::Infinite => loop {
                match self.exec_block(body)? {
                    Flow::Break => break,
                    Flow::Normal | Flow::Continue => {}
                    flow => return Ok(flow),
                }
            },
        }
        Ok(Flow::Normal)
    }

    // ---- assignment ----

    fn exec_assign(&mut self, target: &Expr, op: AssignOp, value: &Expr) -> Result<(), String> {
        if matches!(target.kind, ExprKind::Discard) {
            self.eval(value)?;
            return Ok(());
        }
        let rhs = self.eval(value)?;
        match &target.kind {
            ExprKind::Variable { name } => {
                let result = if op == AssignOp::Assign {
                    rhs
                } else {
                    let cur = self
                        .lookup(name)
                        .ok_or_else(|| format!("undefined variable '${name}'"))?;
                    Self::apply_assign_op(op, cur, rhs)?
                };
                self.store_var(name, result);
                Ok(())
            }
            ExprKind::Index { .. } | ExprKind::Field { .. } => {
                let place = self.resolve_place(target)?;
                let slot = self.place_slot_mut(&place)?;
                let result = if op == AssignOp::Assign {
                    rhs
                } else {
                    Self::apply_assign_op(op, slot.clone(), rhs)?
                };
                *slot = result;
                Ok(())
            }
            other => Err(format!("assignment target not supported yet: {other:?}")),
        }
    }

    /// Resolves an lvalue into a chain of steps, evaluating any index
    /// expressions up front so the later mutable navigation needs no `eval`.
    fn resolve_place(&mut self, target: &Expr) -> Result<Vec<Step>, String> {
        match &target.kind {
            ExprKind::Variable { name } => Ok(vec![Step::Var(name.clone())]),
            ExprKind::Field { base, name } => {
                let mut place = self.resolve_place(base)?;
                place.push(Step::Field(name.clone()));
                Ok(place)
            }
            ExprKind::Index { base, index } => {
                let mut place = self.resolve_place(base)?;
                let i = self
                    .eval(index)?
                    .as_int()
                    .ok_or("index must be an integer")?;
                place.push(Step::Index(i));
                Ok(place)
            }
            other => Err(format!("not an assignable place: {other:?}")),
        }
    }

    /// Navigates a resolved place to a mutable slot (bounds-checked).
    fn place_slot_mut(&mut self, place: &[Step]) -> Result<&mut Value, String> {
        let name = match place.first() {
            Some(Step::Var(n)) => n.clone(),
            _ => return Err("place must start at a variable".into()),
        };
        let mut cur = self.var_mut(&name)?;
        for step in &place[1..] {
            cur = match step {
                Step::Field(fname) => match cur {
                    Value::Struct { fields, .. } => fields
                        .iter_mut()
                        .find(|(n, _)| n == fname)
                        .map(|(_, v)| v)
                        .ok_or_else(|| format!("no field '{fname}'"))?,
                    other => return Err(format!("field access on non-struct {other:?}")),
                },
                Step::Index(i) => match cur {
                    Value::Array(items) => {
                        if *i < 0 || *i as usize >= items.len() {
                            return Err(format!("index {i} out of bounds (len {})", items.len()));
                        }
                        &mut items[*i as usize]
                    }
                    other => return Err(format!("index on non-array {other:?}")),
                },
                Step::Var(_) => return Err("nested variable step".into()),
            };
        }
        Ok(cur)
    }

    // ---- calls ----

    fn exec_call(
        &mut self,
        namespace: Option<&str>,
        name: &str,
        args: &[Expr],
    ) -> Result<(), String> {
        match name.to_ascii_lowercase().as_str() {
            "print" | "alert" => {
                let mut line = String::new();
                for arg in args {
                    line.push_str(&self.eval(arg)?.to_display());
                }
                if name.eq_ignore_ascii_case("print") {
                    self.host.print(line);
                } else {
                    self.host.alert(line);
                }
                Ok(())
            }
            "amiibo" => {
                if args.len() != 1 {
                    return Err("AMIIBO takes exactly one slot argument".into());
                }
                let slot = self
                    .eval(&args[0])?
                    .as_int()
                    .ok_or("AMIIBO slot must be an integer")?;
                // Slots 0-19 are valid; out-of-range is silently ignored by the
                // host (S contract), matching the golden mock.
                if (0..=19).contains(&slot) {
                    self.host.amiibo(slot as u32);
                }
                Ok(())
            }
            _ => {
                self.eval_call(namespace, name, args)?;
                Ok(())
            }
        }
    }

    /// Calls a user function: fresh local scope, params bound, body executed,
    /// `RETURN` value captured. Recursion is depth-guarded.
    fn call_user(&mut self, name: &str, args: &[Expr]) -> Result<Value, String> {
        if self.externs.contains(name) {
            return Err(format!(
                "EXTERN/FFI function '{name}' not supported on the PC path"
            ));
        }
        let f = self
            .funcs
            .get(name)
            .cloned()
            .ok_or_else(|| format!("undefined function '{name}'"))?;
        if args.len() != f.params.len() {
            return Err(format!(
                "function '{name}' expects {} argument(s), got {}",
                f.params.len(),
                args.len()
            ));
        }
        let mut vals = Vec::with_capacity(args.len());
        for a in args {
            vals.push(self.eval(a)?);
        }
        if self.depth >= MAX_CALL_DEPTH {
            return Err(format!(
                "call depth exceeded ({MAX_CALL_DEPTH}) in '{name}'"
            ));
        }
        self.depth += 1;
        // Function frames are lexically isolated: the callee sees only its own
        // locals plus the global scope, never the caller's locals (matches .NET
        // binding and the C VM's per-frame registers). A dynamic chain let a
        // callee clobber same-named caller locals — e.g. recursive bitwise
        // nqueens, where `$avail` in the callee overwrote the caller's loop state.
        let mut caller = std::mem::take(&mut self.scopes);
        let global = caller.remove(0);
        self.scopes = vec![global, HashMap::new()];
        let prev_func = self.current_func.replace(name.to_owned());
        for (p, v) in f.params.iter().zip(vals) {
            self.set_var(&p.name, v);
        }
        // TRE trampoline: a direct self tail call rebinds the params and re-runs
        // the body in this same frame instead of recursing, so tail recursion
        // uses constant stack depth (and no longer counts against MAX_CALL_DEPTH).
        // Locals carry over between iterations (frame reuse, as in .NET TRE);
        // well-formed scripts assign locals before use.
        let result = loop {
            match self.exec_block(&f.body) {
                Ok(Flow::Return(v)) => break Ok(v),
                Ok(Flow::Normal) => break Ok(Value::Void),
                Ok(Flow::TailCall(new_vals)) => {
                    if new_vals.len() != f.params.len() {
                        break Err(format!(
                            "function '{name}' expects {} argument(s), got {}",
                            f.params.len(),
                            new_vals.len()
                        ));
                    }
                    for (p, v) in f.params.iter().zip(new_vals) {
                        self.set_var(&p.name, v);
                    }
                }
                Ok(_) => break Err(format!("BREAK/CONTINUE outside a loop in '{name}'")),
                Err(e) => break Err(e),
            }
        };
        self.current_func = prev_func;
        let global = self.scopes.remove(0);
        caller.insert(0, global);
        self.scopes = caller;
        self.depth -= 1;
        result
    }

    fn stick_xy(&self, direction: &str) -> Result<(u8, u8), String> {
        let degree = keys::direction_degree(direction)
            .ok_or_else(|| format!("unknown direction '{direction}'"))?;
        Ok(keys::degree_to_xy(degree, 1.0))
    }

    // ---- expressions ----

    fn eval(&mut self, expr: &Expr) -> Result<Value, String> {
        match &expr.kind {
            ExprKind::Literal(lit) => Ok(match lit {
                Literal::Int(n) => Value::Int(*n),
                Literal::Float(f) => Value::Double(*f),
                Literal::Str(s) => Value::Str(strip_quotes(s)),
                Literal::Bool(b) => Value::Bool(*b),
            }),
            ExprKind::Variable { name } => self
                .lookup(name)
                .ok_or_else(|| format!("undefined variable '${name}'")),
            ExprKind::Constant { name } => self
                .consts
                .get(name)
                .cloned()
                .ok_or_else(|| format!("undefined constant '_{name}'")),
            ExprKind::Parenthesized(inner) => self.eval(inner),
            ExprKind::Unary { op, operand } => {
                let v = self.eval(operand)?;
                Self::eval_unary(*op, v)
            }
            ExprKind::Binary { op, left, right } => {
                // `and`/`or` short-circuit.
                if *op == BinaryOp::LogicAnd {
                    let l = self.eval(left)?;
                    return Ok(Value::Bool(l.truthy() && self.eval(right)?.truthy()));
                }
                if *op == BinaryOp::LogicOr {
                    let l = self.eval(left)?;
                    return Ok(Value::Bool(l.truthy() || self.eval(right)?.truthy()));
                }
                let l = self.eval(left)?;
                let r = self.eval(right)?;
                Self::eval_binary(*op, l, r)
            }
            ExprKind::ArrayLiteral { elements, .. } => {
                let mut items = Vec::with_capacity(elements.len());
                for el in elements {
                    items.push(self.eval(el)?);
                }
                Ok(Value::Array(items))
            }
            ExprKind::Index { base, index } => {
                let base = self.eval(base)?;
                let idx = self.eval(index)?;
                Self::index_value(&base, &idx)
            }
            ExprKind::Slice { base, start, end } => {
                let base = self.eval(base)?;
                let lo = match start {
                    Some(e) => Some(self.eval(e)?),
                    None => None,
                };
                let hi = match end {
                    Some(e) => Some(self.eval(e)?),
                    None => None,
                };
                Self::slice_value(&base, lo.as_ref(), hi.as_ref())
            }
            ExprKind::StructInit { name } => self.init_struct(name),
            ExprKind::Field { base, name } => {
                let b = self.eval(base)?;
                b.field(name)
                    .cloned()
                    .ok_or_else(|| format!("no field '{name}' on {b:?}"))
            }
            ExprKind::Call { callee, args } => match callee {
                Callee::Name { namespace, name } => {
                    self.eval_call(namespace.as_deref(), name, args)
                }
                Callee::Expr(_) => Err("call through an expression not supported yet".into()),
            },
            ExprKind::RuntimeValue { name } => match name.as_str() {
                "__TIME__" => Ok(Value::Int(self.host.time())),
                other => Err(format!("runtime value '{other}' not supported yet")),
            },
            ExprKind::ImageLabel { name } => match self.host.vision.as_mut() {
                Some(v) => Ok(Value::Int(v.match_label(name).unwrap_or(0))),
                None => Err("图像标签匹配器未初始化".into()),
            },
            other => Err(format!("expression not supported yet: {other:?}")),
        }
    }

    /// Creates a struct instance, defaulting each field by its declared type
    /// (struct-typed fields are recursively initialized so `$b.it.v = …` works).
    fn init_struct(&mut self, name: &str) -> Result<Value, String> {
        let def = self
            .structs
            .get(name)
            .cloned()
            .ok_or_else(|| format!("undefined struct '{name}'"))?;
        let mut fields = Vec::with_capacity(def.fields.len());
        for f in &def.fields {
            let v = self.default_field(&f.field_type)?;
            fields.push((f.name.clone(), v));
        }
        Ok(Value::Struct {
            name: name.to_owned(),
            fields,
        })
    }

    fn default_field(&mut self, ft: &FieldType) -> Result<Value, String> {
        match &ft.shape {
            ArrayShape::None => self.default_scalar(&ft.name),
            ArrayShape::Dynamic => Ok(Value::Array(Vec::new())),
            ArrayShape::Fixed(n) => {
                let count = n.parse::<usize>().unwrap_or(0);
                let elem = self.default_scalar(&ft.name)?;
                Ok(Value::Array(vec![elem; count]))
            }
        }
    }

    fn default_scalar(&mut self, name: &str) -> Result<Value, String> {
        if self.structs.contains_key(name) {
            return self.init_struct(name);
        }
        Ok(match name.to_ascii_uppercase().as_str() {
            "INT" | "UINT" | "BYTE" => Value::Int(0),
            "DOUBLE" => Value::Double(0.0),
            "STRING" => Value::Str(String::new()),
            "BOOL" => Value::Bool(false),
            _ => Value::Void,
        })
    }

    /// `base[index]` for arrays and strings (0-based, bounds-checked).
    fn index_value(base: &Value, idx: &Value) -> Result<Value, String> {
        let i = idx.as_int().ok_or("index must be an integer")?;
        match base {
            Value::Array(items) => {
                if i < 0 || i as usize >= items.len() {
                    return Err(format!("index {i} out of bounds (len {})", items.len()));
                }
                Ok(items[i as usize].clone())
            }
            Value::Str(s) => {
                let ch = s
                    .chars()
                    .nth(i.max(0) as usize)
                    .filter(|_| i >= 0)
                    .ok_or_else(|| format!("string index {i} out of bounds"))?;
                Ok(Value::Str(ch.to_string()))
            }
            other => Err(format!("cannot index {other:?}")),
        }
    }

    /// `base[start:end]` for arrays (end exclusive; omitted bounds clamp to ends).
    fn slice_value(base: &Value, lo: Option<&Value>, hi: Option<&Value>) -> Result<Value, String> {
        let items = match base {
            Value::Array(items) => items,
            other => return Err(format!("cannot slice {other:?}")),
        };
        let len = items.len() as i32;
        let start = match lo {
            Some(v) => v.as_int().ok_or("slice bound must be an integer")?,
            None => 0,
        };
        let end = match hi {
            Some(v) => v.as_int().ok_or("slice bound must be an integer")?,
            None => len,
        };
        if start < 0 || end > len || start > end {
            return Err(format!("slice [{start}:{end}] out of bounds (len {len})"));
        }
        Ok(Value::Array(items[start as usize..end as usize].to_vec()))
    }

    /// Expression-level calls: builtins (`LEN`/`APPEND`/`INT`/`STRING`) and user
    /// functions. Statement-only output forms go through [`Self::exec_call`].
    fn eval_call(
        &mut self,
        namespace: Option<&str>,
        name: &str,
        args: &[Expr],
    ) -> Result<Value, String> {
        if namespace.is_some() {
            return Err(format!("namespaced call not supported yet: {name}"));
        }
        match name.to_ascii_uppercase().as_str() {
            "LEN" => {
                if args.len() != 1 {
                    return Err("LEN takes exactly one argument".into());
                }
                let v = self.eval(&args[0])?;
                let n = match &v {
                    Value::Str(s) => s.encode_utf16().count(),
                    Value::Array(items) => items.len(),
                    other => return Err(format!("LEN not defined for {other:?}")),
                };
                Ok(Value::Int(n as i32))
            }
            "APPEND" => {
                if args.len() != 2 {
                    return Err("APPEND takes exactly two arguments".into());
                }
                let arr = self.eval(&args[0])?;
                let item = self.eval(&args[1])?;
                let mut items = match arr {
                    Value::Array(items) => items,
                    other => return Err(format!("APPEND expects an array, got {other:?}")),
                };
                items.push(item);
                Ok(Value::Array(items))
            }
            "INT" => {
                if args.len() != 1 {
                    return Err("INT takes exactly one argument".into());
                }
                let v = self.eval(&args[0])?;
                let n = match &v {
                    Value::Int(n) => *n,
                    Value::Double(f) => *f as i32,
                    Value::Bool(b) => i32::from(*b),
                    Value::Str(s) => s
                        .trim()
                        .parse::<i32>()
                        .map_err(|_| format!("INT cannot parse '{s}'"))?,
                    other => return Err(format!("INT not defined for {other:?}")),
                };
                Ok(Value::Int(n))
            }
            "STRING" => {
                if args.len() != 1 {
                    return Err("STRING takes exactly one argument".into());
                }
                let v = self.eval(&args[0])?;
                Ok(Value::Str(v.to_display()))
            }
            "RAND" => {
                if args.len() > 1 {
                    return Err("RAND takes at most one argument".into());
                }
                let max = if args.is_empty() {
                    100
                } else {
                    self.eval(&args[0])?
                        .as_int()
                        .ok_or("RAND max must be an integer")?
                };
                if max < 0 {
                    return Err("RAND argument must be non-negative".into());
                }
                let v = if max == 0 {
                    0
                } else {
                    self.host.random(max as u32)
                };
                Ok(Value::Int(v))
            }
            "WAIT" => {
                if args.len() > 1 {
                    return Err("WAIT takes at most one argument".into());
                }
                let ms = if args.is_empty() {
                    50
                } else {
                    self.eval(&args[0])?
                        .as_int()
                        .ok_or("WAIT duration must be an integer")?
                };
                self.host.wait(ms);
                Ok(Value::Void)
            }
            "TIME" => {
                if !args.is_empty() {
                    return Err("TIME takes no arguments".into());
                }
                Ok(Value::Int(self.host.time()))
            }
            "BEEP" => {
                if args.len() != 2 {
                    return Err("BEEP takes exactly two arguments (freq, duration)".into());
                }
                let freq = self
                    .eval(&args[0])?
                    .as_int()
                    .ok_or("BEEP frequency must be an integer")?;
                let duration = self
                    .eval(&args[1])?
                    .as_int()
                    .ok_or("BEEP duration must be an integer")?;
                self.host.beep(freq, duration);
                Ok(Value::Void)
            }
            // stdlib native holes, wired as direct PC primitives like LEN/STRING/INT
            // (MCU-unavailable per caps.rs). The `__JQ__`/`__ENCODE__` hole names are
            // constant tokens to the lexer, so JQ/ENCODE are the callable forms.
            "JQ" => {
                if args.len() != 2 {
                    return Err("JQ takes exactly two arguments".into());
                }
                let json = self.eval(&args[0])?;
                let query = self.eval(&args[1])?;
                let json = Self::as_str(&json, "JQ json")?;
                let query = Self::as_str(&query, "JQ query")?;
                Ok(Value::Str(crate::host::jq(json, query)))
            }
            "ENCODE" => {
                if args.is_empty() || args.len() > 2 {
                    return Err("ENCODE takes one or two arguments".into());
                }
                let arr = self.eval(&args[0])?;
                let bytes = Self::byte_array(&arr)?;
                // 1-arg form defaults to "utf8" (.NET StrEncode default param).
                let fmt = if args.len() == 2 {
                    let f = self.eval(&args[1])?;
                    Self::as_str(&f, "ENCODE type")?.to_string()
                } else {
                    "utf8".to_string()
                };
                Ok(Value::Str(crate::host::encode(&bytes, &fmt)))
            }
            // Basic vision via the host capability port (MCU-unavailable per caps.rs).
            // With no port assembled these yield the .NET-style fallback strings.
            "FRAME" => {
                let (x, y, w, h) = match args.len() {
                    0 => (-1, -1, -1, -1),
                    4 => (
                        self.arg_int(&args[0])?,
                        self.arg_int(&args[1])?,
                        self.arg_int(&args[2])?,
                        self.arg_int(&args[3])?,
                    ),
                    _ => return Err("FRAME takes zero or four arguments".into()),
                };
                let s = self
                    .host
                    .vision
                    .as_mut()
                    .and_then(|v| v.frame(x, y, w, h))
                    .unwrap_or_else(|| "ERR!!FRAME NOT SUPPORT".to_string());
                Ok(Value::Str(s))
            }
            "ROI" => {
                if args.len() != 5 {
                    return Err("ROI takes five arguments".into());
                }
                let img = self.eval(&args[0])?;
                let img = Self::as_str(&img, "ROI image")?;
                let x = self.arg_int(&args[1])?;
                let y = self.arg_int(&args[2])?;
                let w = self.arg_int(&args[3])?;
                let h = self.arg_int(&args[4])?;
                let s = self
                    .host
                    .vision
                    .as_mut()
                    .and_then(|v| v.crop(img, x, y, w, h))
                    .unwrap_or_else(|| "ERR!!ROI NOT SUPPORT".to_string());
                Ok(Value::Str(s))
            }
            "OCR" => {
                if args.len() != 4 && args.len() != 5 {
                    return Err("OCR takes four or five arguments".into());
                }
                let x = self.arg_int(&args[0])?;
                let y = self.arg_int(&args[1])?;
                let w = self.arg_int(&args[2])?;
                let h = self.arg_int(&args[3])?;
                let lang = if args.len() == 5 {
                    let l = self.eval(&args[4])?;
                    Self::as_str(&l, "OCR lang")?.to_string()
                } else {
                    "chi_sim".to_string()
                };
                let s = self
                    .host
                    .vision
                    .as_mut()
                    .and_then(|v| v.ocr(x, y, w, h, &lang))
                    .unwrap_or_else(|| "ERR!!OCR NOT SUPPORT".to_string());
                Ok(Value::Str(s))
            }
            "OCR_INIT" => {
                if args.len() != 1 {
                    return Err("OCR_INIT takes one argument".into());
                }
                let lang = self.eval(&args[0])?;
                let lang = Self::as_str(&lang, "OCR_INIT lang")?;
                let ok = self
                    .host
                    .vision
                    .as_mut()
                    .map(|v| v.ocr_init(lang))
                    .unwrap_or(false);
                Ok(Value::Bool(ok))
            }
            "OCR_CONF" => {
                if !args.is_empty() {
                    return Err("OCR_CONF takes no arguments".into());
                }
                let conf = self
                    .host
                    .vision
                    .as_ref()
                    .map(|v| v.ocr_confidence())
                    .unwrap_or(0);
                Ok(Value::Int(conf))
            }
            _ => self.call_user(name, args),
        }
    }

    fn arg_int(&mut self, e: &Expr) -> Result<i32, String> {
        let v = self.eval(e)?;
        v.as_int()
            .ok_or_else(|| format!("expected an integer, got {v:?}"))
    }

    fn as_str<'a>(v: &'a Value, what: &str) -> Result<&'a str, String> {
        match v {
            Value::Str(s) => Ok(s),
            other => Err(format!("{what} must be a string, got {other:?}")),
        }
    }

    fn byte_array(v: &Value) -> Result<Vec<i32>, String> {
        match v {
            Value::Array(items) => items
                .iter()
                .map(|e| {
                    e.as_int()
                        .ok_or_else(|| "ENCODE expects a byte array".to_string())
                })
                .collect(),
            other => Err(format!("ENCODE expects an array, got {other:?}")),
        }
    }

    pub(crate) fn eval_unary(op: UnaryOp, v: Value) -> Result<Value, String> {
        match (op, v) {
            (UnaryOp::Neg, Value::Int(n)) => Ok(Value::Int(n.wrapping_neg())),
            (UnaryOp::Neg, Value::Double(f)) => Ok(Value::Double(-f)),
            (UnaryOp::Not, v) => Ok(Value::Bool(!v.truthy())),
            (UnaryOp::BitNot, Value::Int(n)) => Ok(Value::Int(!n)),
            (op, v) => Err(format!("unary {op:?} not supported for {v:?}")),
        }
    }

    pub(crate) fn eval_binary(op: BinaryOp, l: Value, r: Value) -> Result<Value, String> {
        // `&` on strings is concatenation (PRINT interpolation semantics).
        if op == BinaryOp::BitAnd && (matches!(l, Value::Str(_)) || matches!(r, Value::Str(_))) {
            return Ok(Value::Str(format!("{}{}", l.to_display(), r.to_display())));
        }
        // `in`: substring for strings, membership for arrays.
        if op == BinaryOp::In {
            return match (&l, &r) {
                (Value::Str(needle), Value::Str(hay)) => Ok(Value::Bool(hay.contains(needle))),
                (needle, Value::Array(items)) => Ok(Value::Bool(items.iter().any(|e| e == needle))),
                _ => Err(format!("'in' not defined for {l:?}/{r:?}")),
            };
        }
        // `&&`/`||` are normally short-circuited by the caller; this truthy-based
        // fallback keeps `eval_binary` total for them on any operand types.
        if op == BinaryOp::LogicAnd {
            return Ok(Value::Bool(l.truthy() && r.truthy()));
        }
        if op == BinaryOp::LogicOr {
            return Ok(Value::Bool(l.truthy() || r.truthy()));
        }
        // `+` on arrays concatenates.
        if op == BinaryOp::Add
            && let (Value::Array(a), Value::Array(b)) = (&l, &r)
        {
            let mut out = a.clone();
            out.extend(b.iter().cloned());
            return Ok(Value::Array(out));
        }
        // Mixed numeric: if either side is DOUBLE, promote to float arithmetic.
        if (matches!(l, Value::Double(_)) || matches!(r, Value::Double(_)))
            && let (Some(a), Some(b)) = (l.as_float(), r.as_float())
        {
            return Self::float_binary(op, a, b);
        }
        if let (Value::Int(a), Value::Int(b)) = (&l, &r) {
            let (a, b) = (*a, *b);
            return Ok(match op {
                BinaryOp::Add => Value::Int(a.wrapping_add(b)),
                BinaryOp::Sub => Value::Int(a.wrapping_sub(b)),
                BinaryOp::Mul => Value::Int(a.wrapping_mul(b)),
                BinaryOp::Div => {
                    if b == 0 {
                        return Err("division by zero".into());
                    }
                    Value::Int(a.wrapping_div(b))
                }
                BinaryOp::IntDiv => {
                    if b == 0 {
                        return Err("division by zero".into());
                    }
                    Value::Int((a + b / 2).wrapping_div(b))
                }
                BinaryOp::Rem => {
                    if b == 0 {
                        return Err("division by zero".into());
                    }
                    Value::Int(a.wrapping_rem(b))
                }
                BinaryOp::BitAnd => Value::Int(a & b),
                BinaryOp::BitOr => Value::Int(a | b),
                BinaryOp::Xor => Value::Int(a ^ b),
                BinaryOp::Shl => Value::Int(a.wrapping_shl((b & 31) as u32)),
                BinaryOp::Shr => Value::Int(a.wrapping_shr((b & 31) as u32)),
                BinaryOp::Eq => Value::Bool(a == b),
                BinaryOp::Ne => Value::Bool(a != b),
                BinaryOp::Lt => Value::Bool(a < b),
                BinaryOp::Le => Value::Bool(a <= b),
                BinaryOp::Gt => Value::Bool(a > b),
                BinaryOp::Ge => Value::Bool(a >= b),
                BinaryOp::LogicAnd => Value::Bool(a != 0 && b != 0),
                BinaryOp::LogicOr => Value::Bool(a != 0 || b != 0),
                BinaryOp::In => return Err("'in' requires an array or string on the right".into()),
            });
        }
        if op == BinaryOp::Eq {
            return Ok(Value::Bool(l == r));
        }
        if op == BinaryOp::Ne {
            return Ok(Value::Bool(l != r));
        }
        Err(format!("binary {op:?} not supported for {l:?}/{r:?}"))
    }

    fn float_binary(op: BinaryOp, a: f64, b: f64) -> Result<Value, String> {
        Ok(match op {
            BinaryOp::Add => Value::Double(a + b),
            BinaryOp::Sub => Value::Double(a - b),
            BinaryOp::Mul => Value::Double(a * b),
            BinaryOp::Div => {
                if b == 0.0 {
                    return Err("division by zero".into());
                }
                Value::Double(a / b)
            }
            BinaryOp::Rem => {
                if b == 0.0 {
                    return Err("division by zero".into());
                }
                Value::Double(a % b)
            }
            BinaryOp::Eq => Value::Bool(a == b),
            BinaryOp::Ne => Value::Bool(a != b),
            BinaryOp::Lt => Value::Bool(a < b),
            BinaryOp::Le => Value::Bool(a <= b),
            BinaryOp::Gt => Value::Bool(a > b),
            BinaryOp::Ge => Value::Bool(a >= b),
            _ => return Err(format!("binary {op:?} not supported for DOUBLE")),
        })
    }

    pub(crate) fn apply_assign_op(op: AssignOp, l: Value, r: Value) -> Result<Value, String> {
        let bin = match op {
            AssignOp::Assign => return Ok(r),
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
        };
        Self::eval_binary(bin, l, r)
    }
}
