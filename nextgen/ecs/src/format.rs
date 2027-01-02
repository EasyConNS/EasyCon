//! Whitespace-and-keyword-case ECS formatter (design §3.5; user direction
//! m01518 / m01550 / m01688).
//!
//! This is deliberately **not** a canonicalizing pretty-printer. It normalizes
//! *indentation* (four spaces per block nesting level), uppercases **keyword
//! tokens** to their canonical spelling (`if`→`IF`, `a`→`A`, `ls`→`LS`), and
//! otherwise preserves every source line's content **verbatim** — expression
//! spacing (`$x=1` stays `$x=1`), call forms, identifier/variable case, and **all
//! comments** (trailing, standalone, `ELIF`/`ELSE`/terminator lines, struct
//! fields). Lowercase logic words (`and`/`or`/`not`) and booleans (`true`/`false`)
//! stay lowercase. Because only leading whitespace and keyword case change, the
//! output re-parses to the same program and still compiles.
//!
//! The single intra-line whitespace fix is separating the word operator `not`
//! from its operand: `not$x` becomes `not $x` (a space is inserted only when one
//! is missing; existing spacing is otherwise untouched).
//!
//! Block nesting is recovered from the lexer token stream (line-leading
//! `IF`/`WHILE`/`UNTIL`/`FOR`/`FUNC`/`STRUCT` open a level; `ENDIF`/`END`/`NEXT`/
//! `ENDFUNC` close one; `ELSE`/`ELIF` sit one level out). Keyword tokens are
//! emitted from the lexer's canonical uppercase `token.text`; all other token
//! text is taken from the original source spans, so spelling and comments
//! survive byte-for-byte.

use crate::{SourceText, Token, TokenKind};

/// Formats `source` given its lexer `tokens`, adjusting only indentation and the
/// `not` operand space. The result preserves all original tokens and comments
/// and re-parses to the same program.
pub fn format_source(source: &SourceText, tokens: &[Token]) -> String {
    let text = source.text();
    let mut out = String::new();
    let mut depth: usize = 0;
    let mut line: Vec<&Token> = Vec::new();

    for token in tokens {
        match token.kind {
            TokenKind::Newline => {
                emit_line(&mut out, text, &line, &mut depth);
                line.clear();
            }
            TokenKind::Eof => {}
            _ => line.push(token),
        }
    }
    if !line.is_empty() {
        emit_line(&mut out, text, &line, &mut depth);
    }

    // Trim trailing blank lines / whitespace (no final newline; the CLI prints
    // the buffer raw, matching .NET FormatCode's whole-buffer Trim).
    while out.ends_with('\n') || out.ends_with(' ') || out.ends_with('\t') {
        out.pop();
    }
    out
}

/// Emits one source line at its computed indentation, reconstructing the line
/// content verbatim from the source spans of its tokens.
fn emit_line(out: &mut String, text: &str, line: &[&Token], depth: &mut usize) {
    if line.is_empty() {
        // Blank / whitespace-only line: keep it empty (no trailing indent).
        out.push('\n');
        return;
    }

    // The first non-comment token decides the line's nesting role.
    let first_kind = line
        .iter()
        .find(|token| token.kind != TokenKind::Comment)
        .map(|token| token.kind);

    let line_depth = match first_kind {
        Some(TokenKind::EndIf | TokenKind::End | TokenKind::Next | TokenKind::EndFunc) => {
            *depth = depth.saturating_sub(1);
            *depth
        }
        Some(TokenKind::Else | TokenKind::Elif) => depth.saturating_sub(1),
        Some(
            TokenKind::If
            | TokenKind::While
            | TokenKind::Until
            | TokenKind::For
            | TokenKind::Func
            | TokenKind::Struct,
        ) => {
            let current = *depth;
            *depth += 1;
            current
        }
        _ => *depth,
    };

    // Reconstruct the line verbatim, preserving the original inter-token
    // whitespace and comments. Only force a space after the word `not` when one
    // is missing.
    let mut content = String::new();
    let mut prev_end = line[0].span.start;
    for (index, token) in line.iter().enumerate() {
        if index > 0 {
            let gap = &text[prev_end..token.span.start];
            let previous = line[index - 1];
            let previous_text = &text[previous.span.start..previous.span.end];
            if previous.kind == TokenKind::LogicNot
                && previous_text.eq_ignore_ascii_case("not")
                && gap.is_empty()
            {
                content.push(' ');
            } else {
                content.push_str(gap);
            }
        }
        content.push_str(&token_display(text, token));
        prev_end = token.span.end;
    }
    let content = content.trim_end();

    for _ in 0..line_depth {
        out.push_str("    ");
    }
    out.push_str(content);
    out.push('\n');
}

/// The display text of one token. Keyword tokens (reserved words and pad words)
/// are emitted in their canonical **uppercase** form (`token.text`, which the
/// lexer normalizes); every other token — variables, identifiers, numbers,
/// operators, strings, comments, lowercase logic words (`and`/`or`/`not`) and
/// lowercase booleans (`true`/`false`) — is preserved verbatim from its source
/// span. Uppercasing ASCII keywords never changes byte length, so the surrounding
/// inter-token whitespace stays aligned and the output still re-parses.
fn token_display(text: &str, token: &Token) -> String {
    if is_uppercase_keyword(token.kind) {
        token.text.clone()
    } else {
        text[token.span.start..token.span.end].to_owned()
    }
}

/// Reserved words (`KEYWORDS`) and pad words (button/stick/direction) whose
/// canonical spelling is uppercase. Booleans and logic words are deliberately
/// excluded: they must stay lowercase to re-parse.
fn is_uppercase_keyword(kind: TokenKind) -> bool {
    matches!(
        kind,
        TokenKind::Import
            | TokenKind::If
            | TokenKind::Elif
            | TokenKind::Else
            | TokenKind::EndIf
            | TokenKind::While
            | TokenKind::Until
            | TokenKind::End
            | TokenKind::For
            | TokenKind::To
            | TokenKind::In
            | TokenKind::Step
            | TokenKind::Break
            | TokenKind::Continue
            | TokenKind::Next
            | TokenKind::Func
            | TokenKind::EndFunc
            | TokenKind::Return
            | TokenKind::Reset
            | TokenKind::Extern
            | TokenKind::As
            | TokenKind::From
            | TokenKind::Struct
            | TokenKind::Button
            | TokenKind::Stick
            | TokenKind::Direction
    )
}

#[cfg(test)]
mod tests {
    use super::format_source;
    use crate::{SyntaxOptions, parse_named_with_options};

    /// Parse `text` and format it whitespace-only.
    fn fmt(text: &str) -> String {
        let result = parse_named_with_options("test.ecs", text, &SyntaxOptions::default());
        assert!(
            !result.has_errors(),
            "input should parse: {:?}",
            result.diagnostics
        );
        format_source(&result.source, &result.tokens)
    }

    /// The formatted output must re-parse without errors (still compiles).
    fn assert_reparses(formatted: &str) {
        let result = parse_named_with_options("out.ecs", formatted, &SyntaxOptions::default());
        assert!(
            !result.has_errors(),
            "formatted output must re-parse:\n{formatted}\n{:?}",
            result.diagnostics
        );
    }

    #[test]
    fn normalizes_indentation_to_four_spaces_per_level() {
        let input = "IF $x>0\nA 50\nFOR 3\nB\nNEXT\nELSE\nX\nENDIF\n";
        let expected = "IF $x>0\n    A 50\n    FOR 3\n        B\n    NEXT\nELSE\n    X\nENDIF";
        assert_eq!(fmt(input), expected);
    }

    #[test]
    fn preserves_expression_spacing_verbatim() {
        // No canonicalization: `$x=1` keeps its lack of spaces around `=`.
        let input = "$x=1\n$y = $x+2\n";
        assert_eq!(fmt(input), "$x=1\n$y = $x+2");
    }

    #[test]
    fn preserves_keyword_spelling_end_vs_endif() {
        // WHILE closes with END; the formatter must not rewrite it to anything.
        let input = "WHILE $x>0\nA\nEND\n";
        assert_eq!(fmt(input), "WHILE $x>0\n    A\nEND");
    }

    #[test]
    fn uppercases_lowercase_keywords() {
        let input = "if $x>0\na 50\nfor 3\nb\nnext\nelse\nx\nendif\n";
        let expected = "IF $x>0\n    A 50\n    FOR 3\n        B\n    NEXT\nELSE\n    X\nENDIF";
        assert_eq!(fmt(input), expected);
    }

    #[test]
    fn uppercases_lowercase_block_keywords_keeps_user_names() {
        // The lexer accepts keywords all-upper or all-lower (not mixed case), so
        // lowercase block keywords are uppercased while the user function `f`
        // keeps its case.
        let input = "if $x>0\na\nendif\nfunc f()\nreturn 1\nendfunc\n";
        let expected = "IF $x>0\n    A\nENDIF\nFUNC f()\n    RETURN 1\nENDFUNC";
        assert_eq!(fmt(input), expected);
    }

    #[test]
    fn uppercases_pad_words_but_not_identifiers() {
        // Stick/direction/button keywords uppercase; user function names do not.
        let input = "ls up\nrs down,50\na\nfunc foo()\nreturn 1\nendfunc\n";
        let expected = "LS UP\nRS DOWN,50\nA\nFUNC foo()\n    RETURN 1\nENDFUNC";
        assert_eq!(fmt(input), expected);
    }

    #[test]
    fn keeps_booleans_and_logic_words_lowercase() {
        let input = "$x=true\n$y=false\nif $x and $y or not$x\na\nendif\n";
        let expected = "$x=true\n$y=false\nIF $x and $y or not $x\n    A\nENDIF";
        assert_eq!(fmt(input), expected);
    }

    #[test]
    fn keyword_uppercasing_reparses_and_is_idempotent() {
        let input = "if not$x\na 50 # press\nelif $y<0 # elif\nb\nelse # else\nx\nendif # end\n";
        let formatted = fmt(input);
        assert_reparses(&formatted);
        assert_eq!(fmt(&formatted), formatted);
    }

    #[test]
    fn preserves_call_forms_verbatim() {
        let input = "PRINT \"hi\"\nRAND (100)\nfoo(1,2)\n";
        assert_eq!(fmt(input), "PRINT \"hi\"\nRAND (100)\nfoo(1,2)");
    }

    #[test]
    fn not_keyword_gets_a_space_before_operand() {
        assert_eq!(fmt("IF not$x\nA\nENDIF\n"), "IF not $x\n    A\nENDIF");
        // Existing space is preserved (not doubled).
        assert_eq!(fmt("IF not $x\nA\nENDIF\n"), "IF not $x\n    A\nENDIF");
    }

    #[test]
    fn preserves_trailing_comments_verbatim() {
        let input = "A 50 # press\nB # another\n";
        assert_eq!(fmt(input), "A 50 # press\nB # another");
    }

    #[test]
    fn preserves_standalone_comment_lines() {
        let input = "# header comment\nA 50\n# tail comment\n";
        assert_eq!(fmt(input), "# header comment\nA 50\n# tail comment");
    }

    #[test]
    fn preserves_elif_else_terminator_comments() {
        let input = "IF $x>0 # if c\nA\nELIF $x<0 # elif c\nB\nELSE # else c\nX\nENDIF # end c\n";
        let expected =
            "IF $x>0 # if c\n    A\nELIF $x<0 # elif c\n    B\nELSE # else c\n    X\nENDIF # end c";
        assert_eq!(fmt(input), expected);
    }

    #[test]
    fn preserves_block_header_and_terminator_comments() {
        let input = "FOR 3 # loop c\nA\nNEXT # next c\n";
        assert_eq!(fmt(input), "FOR 3 # loop c\n    A\nNEXT # next c");
        let func = "FUNC f() # func c\nRETURN 1\nENDFUNC # endfunc c\n";
        assert_eq!(
            fmt(func),
            "FUNC f() # func c\n    RETURN 1\nENDFUNC # endfunc c"
        );
    }

    #[test]
    fn preserves_struct_field_comments() {
        let input = "STRUCT Box # struct c\n$w: INT # width c\n$h: INT # height c\nEND # end c\n";
        let expected =
            "STRUCT Box # struct c\n    $w: INT # width c\n    $h: INT # height c\nEND # end c";
        assert_eq!(fmt(input), expected);
    }

    #[test]
    fn preserves_blank_lines() {
        let input = "A\n\nB\n";
        assert_eq!(fmt(input), "A\n\nB");
    }

    #[test]
    fn indents_comment_only_lines_inside_blocks() {
        let input = "IF $x>0\n# inside comment\nA\nENDIF\n";
        assert_eq!(fmt(input), "IF $x>0\n    # inside comment\n    A\nENDIF");
    }

    #[test]
    fn nested_blocks_indent_correctly() {
        let input = "FUNC f(): INT\nIF $x>0\nFOR 2\nA\nNEXT\nENDIF\nRETURN 1\nENDFUNC\n";
        let expected = "FUNC f(): INT\n    IF $x>0\n        FOR 2\n            A\n        NEXT\n    ENDIF\n    RETURN 1\nENDFUNC";
        assert_eq!(fmt(input), expected);
    }

    #[test]
    fn output_still_compiles() {
        let input = "IF not$x\nA 50 # press\nELIF $y<0 # elif\nB\nELSE # else\nX\nENDIF # end\n";
        let formatted = fmt(input);
        assert_reparses(&formatted);
    }

    #[test]
    fn format_is_idempotent() {
        let input = "  IF $x>0\n        A 50 # c\n   FOR 3\n  B\n    NEXT\n  ELSE\n X\n ENDIF\n";
        let first = fmt(input);
        let second = fmt(&first);
        assert_eq!(first, second, "not idempotent:\n{first}");
    }

    #[test]
    fn messy_indentation_is_normalized_and_reparses() {
        let input = "\tIF $x>0\n\t\t\tA\n  FOR 2\n\tB\n\t\tNEXT\n\tENDIF\n";
        let formatted = fmt(input);
        assert_eq!(
            formatted,
            "IF $x>0\n    A\n    FOR 2\n        B\n    NEXT\nENDIF"
        );
        assert_reparses(&formatted);
    }
}
