//! Shared helpers for the integration tests.

#![allow(dead_code)]

use easycon_ecs::{ParseResult, Severity, SyntaxOptions};

/// Parses with the compatibility profile and fails on any error diagnostic.
pub fn parse_ok(code: &str) -> ParseResult {
    let result = easycon_ecs::parse(code);
    assert!(
        !result.has_errors(),
        "expected '{code}' to parse, got:\n{}",
        result.render_diagnostics()
    );
    result
}

/// Parses with the compatibility profile and requires at least one error.
pub fn parse_err(code: &str) -> ParseResult {
    let result = easycon_ecs::parse(code);
    assert!(
        result.has_errors(),
        "expected '{code}' to fail, but it parsed cleanly"
    );
    result
}

/// Error codes produced for `code`, in source order.
pub fn error_codes(code: &str) -> Vec<&'static str> {
    easycon_ecs::parse(code)
        .diagnostics
        .iter()
        .filter(|diagnostic| diagnostic.severity == Severity::Error)
        .map(|diagnostic| diagnostic.code)
        .collect()
}

/// Error codes produced for `code` under `options`.
pub fn error_codes_with(code: &str, options: &SyntaxOptions) -> Vec<&'static str> {
    easycon_ecs::parse_with_options(code, options)
        .diagnostics
        .iter()
        .filter(|diagnostic| diagnostic.severity == Severity::Error)
        .map(|diagnostic| diagnostic.code)
        .collect()
}

/// Lexes without parsing, returning the significant token texts.
pub fn token_texts(code: &str) -> Vec<String> {
    use easycon_ecs::TokenKind;
    easycon_ecs::parse(code)
        .tokens
        .into_iter()
        .filter(|token| {
            !matches!(
                token.kind,
                TokenKind::Newline | TokenKind::Comment | TokenKind::Eof
            )
        })
        .map(|token| token.text)
        .collect()
}
