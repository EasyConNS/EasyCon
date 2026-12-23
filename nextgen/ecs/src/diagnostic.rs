//! Structured diagnostics.

use std::fmt;

use crate::{SourceText, Span};

/// Stable diagnostic codes.
///
/// `ECX0001`–`ECX0013` match the .NET front end's lexical/syntax range.
/// `ECX0014` is new: it marks a legacy-only construct reached while that form
/// is disabled in [`crate::LegacySyntax`].
pub mod codes {
    /// Unrecognized character.
    pub const BAD_CHARACTER: &str = "ECX0001";
    /// Malformed or out-of-range numeric literal.
    pub const INVALID_NUMBER: &str = "ECX0002";
    /// String literal without a closing quote.
    pub const UNTERMINATED_STRING: &str = "ECX0003";
    /// Token does not fit the grammar.
    pub const UNEXPECTED_TOKEN: &str = "ECX0004";
    /// Import target does not exist. Reserved: this front end never touches the
    /// file system, so hosts report it after resolving [`crate::StmtKind::Import`].
    pub const INVALID_IMPORT: &str = "ECX0005";
    /// A bare identifier line that is not a call.
    pub const INVALID_EXPRESSION_STATEMENT: &str = "ECX0006";
    /// Malformed key/stick statement.
    pub const INVALID_KEY_ACTION: &str = "ECX0007";
    /// Tokens remain after the statement ended.
    pub const INVALID_EOF: &str = "ECX0008";
    /// Block structure is inconsistent.
    pub const BAD_STRUCTURE: &str = "ECX0011";
    /// `true`/`false` must be all lowercase.
    pub const KEYWORD_MUST_BE_LOWERCASE: &str = "ECX0012";
    /// Array literal element is not a compile-time constant.
    pub const ARRAY_CONSTANT_REQUIRED: &str = "ECX0013";
    /// Construct requires a legacy syntax form that is currently disabled.
    pub const LEGACY_SYNTAX_DISABLED: &str = "ECX0014";
}

/// Diagnostic severity.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub enum Severity {
    /// Parsing recovered, but the program is questionable.
    Warning,
    /// The program cannot be compiled.
    Error,
}

impl Severity {
    /// Lowercase name used when rendering.
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Warning => "warning",
            Self::Error => "error",
        }
    }
}

/// One lexical or syntactic problem.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Diagnostic {
    /// Stable code such as `ECX0004`.
    pub code: &'static str,
    /// Severity.
    pub severity: Severity,
    /// Human-readable message.
    pub message: String,
    /// Byte range the problem refers to.
    pub span: Span,
}

impl Diagnostic {
    /// Creates an error diagnostic.
    pub fn error(code: &'static str, span: Span, message: impl Into<String>) -> Self {
        Self {
            code,
            severity: Severity::Error,
            message: message.into(),
            span,
        }
    }

    /// Creates a warning diagnostic.
    pub fn warning(code: &'static str, span: Span, message: impl Into<String>) -> Self {
        Self {
            code,
            severity: Severity::Warning,
            message: message.into(),
            span,
        }
    }

    /// Renders `path:line:column: severity: message [code]`.
    pub fn render(&self, source: &SourceText) -> String {
        let location = source.location(self.span.start);
        format!(
            "{}:{}:{}: {}: {} [{}]",
            source.name().unwrap_or("<input>"),
            location.line,
            location.column,
            self.severity.as_str(),
            self.message,
            self.code
        )
    }
}

impl fmt::Display for Diagnostic {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(
            formatter,
            "{} [{}] at {}..{}: {}",
            self.severity.as_str(),
            self.code,
            self.span.start,
            self.span.end,
            self.message
        )
    }
}
