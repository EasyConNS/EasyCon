//! Syntax tree produced by the parser.
//!
//! The tree is nested: `IF`/`FOR`/`WHILE`/`FUNC`/`STRUCT` blocks own their
//! bodies instead of being flattened with `END` markers. Names are stored
//! without their sigil (`$`, `_`, `@`); the enclosing variant records whether
//! the source was a variable, constant or image label.

use crate::Span;

/// A parsed source file.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct Unit {
    /// Top-level statements in source order, including empty lines.
    pub statements: Vec<Stmt>,
}

/// One statement.
#[derive(Clone, Debug, PartialEq)]
pub struct Stmt {
    /// Statement payload.
    pub kind: StmtKind,
    /// Source range covered by the statement (the header for blocks).
    pub span: Span,
    /// Trailing `# ...` comment on the same line, if any.
    pub comment: Option<String>,
}

impl Stmt {
    /// Builds an empty statement at `span`.
    pub fn empty(span: Span) -> Self {
        Self {
            kind: StmtKind::Empty,
            span,
            comment: None,
        }
    }
}

/// Statement payload.
#[derive(Clone, Debug, PartialEq)]
pub enum StmtKind {
    /// Blank line or comment-only line.
    Empty,
    /// `IMPORT "path" [AS name]`
    Import {
        /// Quoted import target with quotes removed.
        path: String,
        /// Optional namespace alias.
        alias: Option<String>,
    },
    /// `_NAME = expression`
    ConstDecl {
        /// Constant name without the leading `_`.
        name: String,
        /// Declared value.
        value: Expr,
    },
    /// `target = expression`, `target += expression`, or `_ = expression`.
    Assign {
        /// Assignment target (variable, index, field or [`ExprKind::Discard`]).
        target: Expr,
        /// `=`, `+=`, ...
        op: AssignOp,
        /// Right-hand side.
        value: Expr,
        /// `:TYPE` / `:TYPE[]` annotation.
        type_clause: Option<TypeClause>,
    },
    /// `$name:TYPE` inside a `STRUCT` body.
    StructField(StructField),
    /// `STRUCT name ... END`
    StructDecl {
        /// Struct name.
        name: String,
        /// Fields in declaration order; non-field statements are dropped.
        fields: Vec<StructField>,
    },
    /// `IF` / `ELIF` / `ELSE` chain.
    If {
        /// First branch plus every `ELIF` branch.
        branches: Vec<IfBranch>,
        /// `ELSE` body, when present.
        else_body: Option<Vec<Stmt>>,
    },
    /// `WHILE condition ... END`
    While {
        /// Loop condition.
        condition: Expr,
        /// Loop body.
        body: Vec<Stmt>,
    },
    /// `UNTIL condition ... END` (body runs before the condition is tested).
    Until {
        /// Loop condition.
        condition: Expr,
        /// Loop body.
        body: Vec<Stmt>,
    },
    /// `FOR ... NEXT`
    For {
        /// Loop form.
        spec: ForSpec,
        /// Loop body.
        body: Vec<Stmt>,
    },
    /// `FUNC name(params):TYPE ... ENDFUNC`
    Func {
        /// Function name.
        name: String,
        /// Parameters in declaration order.
        params: Vec<Param>,
        /// Optional return type.
        returns: Option<TypeClause>,
        /// Function body.
        body: Vec<Stmt>,
    },
    /// `EXTERN FUNC name(params):TYPE [AS "export"] FROM "library"`
    ExternFunc {
        /// ECS-visible function name.
        name: String,
        /// Parameters in declaration order.
        params: Vec<Param>,
        /// Optional return type.
        returns: Option<TypeClause>,
        /// Native export name from `AS "..."`.
        export_name: Option<String>,
        /// Library path from `FROM "..."`, without quotes.
        library: String,
    },
    /// `RETURN` or `RETURN expression`.
    Return(Option<Expr>),
    /// `BREAK` or `BREAK n`.
    Break {
        /// Number of loop levels to leave.
        level: u32,
    },
    /// `CONTINUE`
    Continue,
    /// `WAIT n`
    Wait(Expr),
    /// `A`, `A 100`, `A $duration`
    KeyPress {
        /// Canonical uppercase key name.
        key: String,
        /// Press duration; `None` means the default 50 ms.
        duration: Option<Expr>,
    },
    /// `A DOWN` / `A UP`
    KeyAction {
        /// Canonical uppercase key name.
        key: String,
        /// Held or released.
        direction: KeyDirection,
    },
    /// `LS 45`, `LS UP, 100`, `RS LEFT, $duration`
    StickPress {
        /// `LS` or `RS`.
        stick: String,
        /// Direction word or angle as written.
        direction: String,
        /// Press duration; `None` means "while later statements run".
        duration: Option<Expr>,
    },
    /// `LS UP` / `RS RESET` (no duration).
    StickAction {
        /// `LS` or `RS`.
        stick: String,
        /// Direction word, angle or `RESET`.
        direction: String,
    },
    /// Statement-position call such as `greet "World"` or `PRINT(...)`.
    Call {
        /// Namespace for `ns.name(...)`.
        namespace: Option<String>,
        /// Function name.
        name: String,
        /// Arguments in source order.
        args: Vec<Expr>,
    },
}

/// One `IF`/`ELIF` branch.
#[derive(Clone, Debug, PartialEq)]
pub struct IfBranch {
    /// Branch condition.
    pub condition: Expr,
    /// Branch body.
    pub body: Vec<Stmt>,
    /// `IF` or `ELIF` keyword span.
    pub span: Span,
}

/// Loop form of a `FOR` statement.
#[derive(Clone, Debug, PartialEq)]
pub enum ForSpec {
    /// `FOR` with no counter: repeat forever.
    Infinite,
    /// `FOR n`: repeat `n` times (a literal, constant or variable).
    Count(Expr),
    /// `FOR $i = from TO to`.
    Range {
        /// Loop variable without `$`.
        variable: String,
        /// Inclusive lower bound.
        from: Expr,
        /// Inclusive upper bound.
        to: Expr,
    },
}

/// Key hold/release direction.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum KeyDirection {
    /// `DOWN`
    Down,
    /// `UP`
    Up,
}

/// Function parameter.
#[derive(Clone, Debug, PartialEq)]
pub struct Param {
    /// Parameter name without `$`.
    pub name: String,
    /// Optional `:TYPE` / `:TYPE[]` annotation.
    pub type_clause: Option<TypeClause>,
    /// Parameter span.
    pub span: Span,
}

/// Type annotation attached to a variable, parameter or return value.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct TypeClause {
    /// Type name as written (`INT`, `STRING`, ...).
    pub name: String,
    /// True for the `TYPE[]` form.
    pub array: bool,
}

/// Struct field declaration.
#[derive(Clone, Debug, PartialEq)]
pub struct StructField {
    /// Field name without `$`.
    pub name: String,
    /// Declared field type.
    pub field_type: FieldType,
    /// Field span.
    pub span: Span,
}

/// Struct field type, including fixed/dynamic array shape.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct FieldType {
    /// Element type name as written.
    pub name: String,
    /// Array shape; `None` for a scalar field.
    pub shape: ArrayShape,
}

/// Array shape of a struct field.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum ArrayShape {
    /// Scalar.
    None,
    /// `TYPE[]`
    Dynamic,
    /// `TYPE[N]`; stores `N` as written.
    Fixed(String),
}

/// Assignment operator.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum AssignOp {
    /// `=`
    Assign,
    /// `+=`
    Add,
    /// `-=`
    Sub,
    /// `*=`
    Mul,
    /// `/=`
    Div,
    /// `\=`
    IntDiv,
    /// `%=`
    Rem,
    /// `&=`
    BitAnd,
    /// `|=`
    BitOr,
    /// `^=`
    Xor,
    /// `<<=`
    Shl,
    /// `>>=`
    Shr,
}

/// One expression.
#[derive(Clone, Debug, PartialEq)]
pub struct Expr {
    /// Expression payload.
    pub kind: ExprKind,
    /// Source range.
    pub span: Span,
}

impl Expr {
    /// Builds an expression node.
    pub fn new(kind: ExprKind, span: Span) -> Self {
        Self { kind, span }
    }

    /// Builds a recovery node.
    pub fn error(span: Span) -> Self {
        Self::new(ExprKind::Error, span)
    }
}

/// Expression payload.
#[derive(Clone, Debug, PartialEq)]
pub enum ExprKind {
    /// Number, string or boolean literal.
    Literal(Literal),
    /// `$name`
    Variable {
        /// Name without `$`.
        name: String,
    },
    /// `_name`
    Constant {
        /// Name without `_`.
        name: String,
    },
    /// `__TIME__` / `__APP__`; resolved at run time by the binder.
    RuntimeValue {
        /// Full constant spelling, including underscores.
        name: String,
    },
    /// `@label`
    ImageLabel {
        /// Label name without `@`.
        name: String,
    },
    /// Prefix operator.
    Unary {
        /// Operator.
        op: UnaryOp,
        /// Operand.
        operand: Box<Expr>,
    },
    /// Infix operator.
    Binary {
        /// Operator.
        op: BinaryOp,
        /// Left operand.
        left: Box<Expr>,
        /// Right operand.
        right: Box<Expr>,
    },
    /// `(expression)`
    Parenthesized(Box<Expr>),
    /// `[a, b]` or `[]TYPE`
    ArrayLiteral {
        /// Elements in source order.
        elements: Vec<Expr>,
        /// Optional `[]TYPE` suffix.
        element_type: Option<String>,
    },
    /// `base[index]`
    Index {
        /// Indexed value.
        base: Box<Expr>,
        /// Index expression.
        index: Box<Expr>,
    },
    /// `base[start:end]`; either bound may be omitted.
    Slice {
        /// Sliced value.
        base: Box<Expr>,
        /// Lower bound.
        start: Option<Box<Expr>>,
        /// Upper bound.
        end: Option<Box<Expr>>,
    },
    /// Function call.
    Call {
        /// How the callee was written.
        callee: Callee,
        /// Arguments in source order.
        args: Vec<Expr>,
    },
    /// `Name{}`
    StructInit {
        /// Struct name.
        name: String,
    },
    /// `base.field`
    Field {
        /// Object expression.
        base: Box<Expr>,
        /// Field name.
        name: String,
    },
    /// `_` on the left of an assignment.
    Discard,
    /// Recovery node emitted with a diagnostic.
    Error,
}

/// Callee of a [`ExprKind::Call`].
#[derive(Clone, Debug, PartialEq)]
pub enum Callee {
    /// `name(...)` or `namespace.name(...)`.
    Name {
        /// Namespace for `namespace.name(...)`.
        namespace: Option<String>,
        /// Function name.
        name: String,
    },
    /// Call through a variable/constant token, e.g. `$fn(...)`.
    Expr(Box<Expr>),
}

/// Literal value.
#[derive(Clone, Debug, PartialEq)]
pub enum Literal {
    /// 32-bit signed integer.
    Int(i32),
    /// 64-bit floating point.
    Float(f64),
    /// String contents including the source quotes.
    Str(String),
    /// `true` / `false`
    Bool(bool),
}

/// Prefix operator.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum UnaryOp {
    /// `-`
    Neg,
    /// `~`
    BitNot,
    /// `not`
    Not,
}

/// Infix operator.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum BinaryOp {
    /// `+`
    Add,
    /// `-`
    Sub,
    /// `*`
    Mul,
    /// `/`
    Div,
    /// `\`
    IntDiv,
    /// `%`
    Rem,
    /// `&`
    BitAnd,
    /// `|`
    BitOr,
    /// `^`
    Xor,
    /// `<<`
    Shl,
    /// `>>`
    Shr,
    /// `==`
    Eq,
    /// `!=`
    Ne,
    /// `<`
    Lt,
    /// `<=`
    Le,
    /// `>`
    Gt,
    /// `>=`
    Ge,
    /// `and`
    LogicAnd,
    /// `or`
    LogicOr,
    /// `in`
    In,
}
