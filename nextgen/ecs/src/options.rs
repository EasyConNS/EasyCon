//! Syntax profiles: which historical ECS forms are accepted.

use serde::{Deserialize, Serialize};

/// Parser configuration.
///
/// The default is [`SyntaxOptions::compatible`] so existing scripts parse
/// unchanged. Configuration files may disable individual legacy forms:
///
/// ```no_run
/// # use easycon_ecs::SyntaxOptions;
/// let options: SyntaxOptions = serde_json::from_str(
///     r#"{"legacy":{"implicit_wait":false,"print_word_arguments":false}}"#,
/// )
/// .unwrap();
/// assert!(!options.legacy.implicit_wait);
/// assert!(options.legacy.equals_in_condition);
/// ```
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, deny_unknown_fields)]
pub struct SyntaxOptions {
    /// Historical grammar extensions.
    pub legacy: LegacySyntax,
}

impl SyntaxOptions {
    /// Full compatibility with the .NET ECS front end (default).
    pub const fn compatible() -> Self {
        Self {
            legacy: LegacySyntax::all(),
        }
    }

    /// Canonical syntax only; every legacy extension is disabled.
    pub const fn strict() -> Self {
        Self {
            legacy: LegacySyntax::none(),
        }
    }
}

impl Default for SyntaxOptions {
    fn default() -> Self {
        Self::compatible()
    }
}

/// Independently switchable historical syntax forms.
///
/// The defaults enable every form. Each field maps to one construct that the
/// canonical grammar would not need:
///
/// | field | enabled behaviour |
/// |---|---|
/// | `lenient_keyword_case` | `if`/`ENDIF`/`a`/`ls` as well as `IF`/`LS` |
/// | `equals_in_condition` | `IF $a = 1` compares instead of assigning |
/// | `print_word_arguments` | `PRINT word & $var` raw argument scanning |
/// | `implicit_wait` | a line containing only an integer waits that long |
/// | `bare_call_statements` | `greet "World"` without parentheses |
///
/// Effect of each flag when disabled:
///
/// * `lenient_keyword_case` — keywords must be spelled in canonical case:
///   uppercase reserved words (`IF`, `FOR`, `ENDFUNC`), uppercase pad words
///   (`A`, `LS`, `UP`), lowercase logic words (`and`, `or`, `not`) and
///   lowercase `true`/`false`. Lowercase keywords become plain identifiers
///   and therefore fail to parse.
/// * `equals_in_condition` — `=` always assigns; `IF $a = 1` then reports an
///   unexpected token inside the condition. Use `==`.
/// * `print_word_arguments` — `PRINT`/`ALERT` take ordinary expressions, so
///   unquoted words become identifiers and are reported.
/// * `implicit_wait` — a bare integer line is a syntax error; write `WAIT 100`.
/// * `bare_call_statements` — statement calls need parentheses:
///   `AUDIO_LOAD("track")` instead of `AUDIO_LOAD "track"`.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, deny_unknown_fields)]
pub struct LegacySyntax {
    /// Accept keywords, logic words, booleans and pad keys in either single case.
    pub lenient_keyword_case: bool,
    /// Interpret `=` after `IF`/`ELIF` as equality.
    pub equals_in_condition: bool,
    /// Let `PRINT`/`ALERT` consume raw words and `&` separators.
    pub print_word_arguments: bool,
    /// Treat a lone integer line as `WAIT <n>`.
    pub implicit_wait: bool,
    /// Allow call statements without parentheses.
    pub bare_call_statements: bool,
}

impl LegacySyntax {
    /// Every legacy form enabled.
    pub const fn all() -> Self {
        Self {
            lenient_keyword_case: true,
            equals_in_condition: true,
            print_word_arguments: true,
            implicit_wait: true,
            bare_call_statements: true,
        }
    }

    /// Every legacy form disabled.
    pub const fn none() -> Self {
        Self {
            lenient_keyword_case: false,
            equals_in_condition: false,
            print_word_arguments: false,
            implicit_wait: false,
            bare_call_statements: false,
        }
    }
}

impl Default for LegacySyntax {
    fn default() -> Self {
        Self::all()
    }
}
