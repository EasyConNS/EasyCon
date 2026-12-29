//! ECS script tokenizer and parser.
//!
//! The ECS language is line oriented: every line is a statement, blocks are
//! opened and closed by keywords (`IF`/`ENDIF`, `FOR`/`NEXT`, ...), and most
//! statements are dedicated forms (key presses, waits, assignments) rather
//! than general expressions. This crate is a dependency-free front end that
//! turns source text into tokens plus a nested AST; it does not resolve names,
//! type-check or execute anything.
//!
//! The grammar is a faithful port of `src/EasyCon.Script/Syntax` from the .NET
//! implementation, including its historically ambiguous constructs. Those
//! constructs are gated behind [`LegacySyntax`] so a host can opt into a
//! stricter grammar:
//!
//! * `PRINT`/`ALERT` reading unquoted words separated by `&` (`PRINT 共 & $n`)
//! * `IF $a = 1` treating `=` as `==`
//! * lenient keyword case (`if`, `EndIf`, `a`, `ls up`)
//! * a bare integer line acting as `WAIT` (`500`)
//! * bare call statements (`AUDIO_LOAD "track"`, `greet "World"`)
//!
//! [`SyntaxOptions::default`] is [`SyntaxOptions::compatible`]: every legacy
//! construct is enabled so existing scripts parse unchanged. Use
//! [`SyntaxOptions::strict`] or disable single fields to parse canonical
//! syntax only.
//!
//! ```
//! use easycon_ecs::{parse, parse_with_options, SyntaxOptions};
//!
//! let result = parse("$a = 1\nPRINT $a\n");
//! assert!(result.diagnostics.is_empty());
//! assert_eq!(result.unit.statements.len(), 2);
//!
//! // `AUDIO_LOAD "track"` without parentheses is a legacy form.
//! let strict = parse_with_options("AUDIO_LOAD \"track\"", &SyntaxOptions::strict());
//! assert!(!strict.diagnostics.is_empty());
//!
//! // `AUDIO_LOAD("track")` is accepted in both profiles.
//! let canonical = parse_with_options("AUDIO_LOAD(\"track\")", &SyntaxOptions::strict());
//! assert!(!canonical.has_errors());
//! ```

mod ast;
mod diagnostic;
mod format;
mod lexer;
mod options;
mod parser;
mod source;
mod token;

pub use ast::{
    ArrayShape, AssignOp, BinaryOp, Callee, Expr, ExprKind, FieldType, ForSpec, IfBranch,
    KeyDirection, Literal, Param, Stmt, StmtKind, StructField, TypeClause, UnaryOp, Unit,
};
pub use diagnostic::{Diagnostic, Severity, codes};
pub use format::format_source;
pub use options::{LegacySyntax, SyntaxOptions};
pub use source::{SourceText, Span, TextLocation};
pub use token::{Token, TokenKind};

/// Outcome of tokenizing and parsing one source file.
#[derive(Clone, Debug)]
pub struct ParseResult {
    /// Source text with BOM removed, used for line/column lookups.
    pub source: SourceText,
    /// Token stream including newline, comment and EOF tokens.
    pub tokens: Vec<Token>,
    /// Parsed program. Recovery nodes (`ExprKind::Error`, empty statements)
    /// appear where the parser could not build a meaningful node.
    pub unit: Unit,
    /// Lexical and syntactic diagnostics, in source order.
    pub diagnostics: Vec<Diagnostic>,
}

impl ParseResult {
    /// True when at least one diagnostic has [`Severity::Error`].
    pub fn has_errors(&self) -> bool {
        self.diagnostics
            .iter()
            .any(|diagnostic| diagnostic.severity == Severity::Error)
    }

    /// Renders every diagnostic as `path:line:column: severity: message [code]`.
    pub fn render_diagnostics(&self) -> String {
        self.diagnostics
            .iter()
            .map(|diagnostic| diagnostic.render(&self.source))
            .collect::<Vec<_>>()
            .join("\n")
    }
}

/// Parses ECS source with the compatibility profile.
pub fn parse(text: &str) -> ParseResult {
    parse_with_options(text, &SyntaxOptions::default())
}

/// Parses ECS source and records `name` for diagnostics.
pub fn parse_named(name: &str, text: &str) -> ParseResult {
    parse_named_with_options(name, text, &SyntaxOptions::default())
}

/// Parses ECS source with an explicit syntax profile.
pub fn parse_with_options(text: &str, options: &SyntaxOptions) -> ParseResult {
    let source = SourceText::new(text);
    run(source, options)
}

/// Parses ECS source with a file name and an explicit syntax profile.
pub fn parse_named_with_options(name: &str, text: &str, options: &SyntaxOptions) -> ParseResult {
    let source = SourceText::named(name, text);
    run(source, options)
}

fn run(source: SourceText, options: &SyntaxOptions) -> ParseResult {
    let (tokens, mut diagnostics) = lexer::tokenize(&source, options);
    let (unit, parser_diagnostics) = parser::parse(&tokens, options, &source);
    diagnostics.extend(parser_diagnostics);
    ParseResult {
        source,
        tokens,
        unit,
        diagnostics,
    }
}
