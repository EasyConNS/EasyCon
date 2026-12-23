//! Tokenizer behaviour, including the legacy word-scanning used by `PRINT`.

mod common;

use common::{error_codes, error_codes_with, token_texts};
use easycon_ecs::{SyntaxOptions, TokenKind, codes, parse, parse_with_options};

fn kinds(code: &str) -> Vec<TokenKind> {
    parse(code)
        .tokens
        .into_iter()
        .filter(|token| {
            !matches!(
                token.kind,
                TokenKind::Newline | TokenKind::Comment | TokenKind::Eof
            )
        })
        .map(|token| token.kind)
        .collect()
}

#[test]
fn keywords_are_matched_in_either_single_case() {
    for source in ["IF $a == 1\nENDIF", "if $a == 1\nendif"] {
        assert_eq!(token_texts(source), ["IF", "$a", "==", "1", "ENDIF"]);
        assert!(parse(source).diagnostics.is_empty());
    }
}

#[test]
fn mixed_case_words_are_never_keywords() {
    // `.NET` accepts `if` and `IF`, but `If` stays an identifier and therefore
    // becomes a call statement instead of a conditional block.
    use easycon_ecs::StmtKind;
    let result = parse("If $a == 1");
    assert_eq!(result.tokens[0].kind, TokenKind::Ident);
    assert!(matches!(
        result.unit.statements[0].kind,
        StmtKind::Call { .. }
    ));
}

#[test]
fn strict_profile_requires_canonical_keyword_case() {
    let strict = SyntaxOptions::strict();
    assert_eq!(
        kinds_with("IF $a == 1", &strict)[0],
        TokenKind::If,
        "canonical uppercase still works"
    );
    assert_eq!(
        kinds_with("if $a == 1", &strict)[0],
        TokenKind::Ident,
        "lowercase keywords are plain identifiers in strict mode"
    );
}

fn kinds_with(code: &str, options: &SyntaxOptions) -> Vec<TokenKind> {
    parse_with_options(code, options)
        .tokens
        .into_iter()
        .filter(|token| {
            !matches!(
                token.kind,
                TokenKind::Newline | TokenKind::Comment | TokenKind::Eof
            )
        })
        .map(|token| token.kind)
        .collect()
}

#[test]
fn logic_words_are_lowercase_and_booleans_report_case() {
    assert_eq!(
        kinds("$a = not $b and $c or $d"),
        [
            TokenKind::Var,
            TokenKind::Assign,
            TokenKind::LogicNot,
            TokenKind::Var,
            TokenKind::LogicAnd,
            TokenKind::Var,
            TokenKind::LogicOr,
            TokenKind::Var,
        ]
    );
    assert!(parse("$a = not $b").diagnostics.is_empty());

    // `TRUE` is still a boolean token so recovery can continue, but it is an
    // error because only lowercase spellings are legal.
    let upper = parse("$a = TRUE");
    assert_eq!(error_codes("$a = TRUE"), [codes::KEYWORD_MUST_BE_LOWERCASE]);
    assert_eq!(upper.tokens[2].kind, TokenKind::True);
    assert!(parse("$a = true").diagnostics.is_empty());
}

#[test]
fn pad_words_are_recognized_with_either_single_case() {
    assert_eq!(kinds("A"), [TokenKind::Button]);
    assert_eq!(kinds("a"), [TokenKind::Button]);
    assert_eq!(
        kinds("LS UP, 100"),
        [
            TokenKind::Stick,
            TokenKind::Direction,
            TokenKind::Comma,
            TokenKind::Int,
        ]
    );
    assert_eq!(kinds("ls up"), [TokenKind::Stick, TokenKind::Direction]);
    // `Ls` is neither all-upper nor all-lower, so it stays an identifier.
    assert_eq!(kinds("Ls Up"), [TokenKind::Ident, TokenKind::Ident]);

    let strict = SyntaxOptions::strict();
    assert_eq!(kinds_with("a", &strict), [TokenKind::Ident]);
    assert_eq!(
        kinds_with("ls up", &strict),
        [TokenKind::Ident, TokenKind::Ident]
    );
    assert_eq!(kinds_with("A", &strict), [TokenKind::Button]);
}

#[test]
fn print_line_is_scanned_as_raw_words() {
    let result = parse("PRINT 总数: & $count & 个对象");
    assert!(result.diagnostics.is_empty());
    assert_eq!(
        result
            .tokens
            .iter()
            .filter(|token| token.kind != TokenKind::Eof)
            .map(|token| (token.kind, token.text.as_str()))
            .collect::<Vec<_>>(),
        [
            (TokenKind::Ident, "PRINT"),
            (TokenKind::String, "总数:"),
            (TokenKind::BitAnd, "&"),
            (TokenKind::Var, "$count"),
            (TokenKind::BitAnd, "&"),
            (TokenKind::String, "个对象"),
        ]
    );
}

#[test]
fn print_raw_word_spans_point_at_the_trimmed_text() {
    let source = "PRINT   共 & $n";
    let result = parse(source);
    for token in &result.tokens {
        if token.kind == TokenKind::String {
            assert_eq!(&source[token.span.start..token.span.end], token.text);
        }
    }
}

#[test]
fn print_scanning_only_happens_at_line_start() {
    // Mid-line `PRINT` is an ordinary identifier, so `&` stays an operator.
    assert_eq!(
        kinds("$a = PRINT & $b"),
        [
            TokenKind::Var,
            TokenKind::Assign,
            TokenKind::Ident,
            TokenKind::BitAnd,
            TokenKind::Var,
        ]
    );
}

#[test]
fn print_scanning_is_off_in_strict_mode() {
    let strict = SyntaxOptions::strict();
    assert_eq!(
        kinds_with("PRINT 共 & $n", &strict),
        [
            TokenKind::Ident,
            TokenKind::Ident,
            TokenKind::BitAnd,
            TokenKind::Var,
        ]
    );
}

#[test]
fn print_arguments_swallow_hash_comments() {
    // Historical quirk: the `#` is not a comment once the raw scan started.
    assert_eq!(
        token_texts("PRINT $a & # note"),
        ["PRINT", "$a", "&", "# note"]
    );
    assert!(parse("PRINT $a & # note").diagnostics.is_empty());
}

#[test]
fn numbers_split_int_and_float() {
    assert_eq!(kinds("1"), [TokenKind::Int]);
    assert_eq!(kinds("1.5"), [TokenKind::Number]);
    assert_eq!(
        kinds("1..2"),
        [
            TokenKind::Int,
            TokenKind::Dot,
            TokenKind::Dot,
            TokenKind::Int,
        ]
    );
    // Out-of-range integers keep the token but report a diagnostic.
    assert_eq!(error_codes("$a = 99999999999"), [codes::INVALID_NUMBER]);
}

#[test]
fn strings_keep_their_quotes_and_escapes() {
    assert_eq!(token_texts(r#"$a = "tab\t""#), ["$a", "=", r#""tab\t""#]);
    assert_eq!(token_texts("$a = 'single'"), ["$a", "=", "'single'"]);
    assert!(parse(r#"$a = "tab\t""#).diagnostics.is_empty());
}

#[test]
fn unterminated_strings_are_reported_unless_inside_print() {
    assert_eq!(error_codes("$a = \"abc"), [codes::UNTERMINATED_STRING]);
    // The print scanner has no notion of quotes, so the raw word is accepted.
    assert!(parse("PRINT \"abc").diagnostics.is_empty());
}

#[test]
fn lone_bang_is_a_bad_character_but_ne_is_an_operator() {
    assert_eq!(kinds("!!"), [TokenKind::Bad, TokenKind::Bad]);
    assert!(error_codes("$a = !").contains(&codes::BAD_CHARACTER));
    assert_eq!(
        kinds("$a != $b"),
        [TokenKind::Var, TokenKind::Ne, TokenKind::Var]
    );
}

#[test]
fn assignment_operators_are_lexed_as_single_tokens() {
    let cases = [
        ("+=", TokenKind::AddAssign),
        ("-=", TokenKind::SubAssign),
        ("*=", TokenKind::MulAssign),
        ("/=", TokenKind::DivAssign),
        ("\\=", TokenKind::IntDivAssign),
        ("%=", TokenKind::RemAssign),
        ("&=", TokenKind::BitAndAssign),
        ("|=", TokenKind::BitOrAssign),
        ("^=", TokenKind::XorAssign),
        ("<<=", TokenKind::ShlAssign),
        (">>=", TokenKind::ShrAssign),
    ];
    for (text, kind) in cases {
        assert_eq!(kinds(&format!("$a {text} 1"))[1], kind, "{text}");
    }
}

#[test]
fn comparison_operators_are_lexed_as_single_tokens() {
    let cases = [
        ("==", TokenKind::Eq),
        ("!=", TokenKind::Ne),
        ("<", TokenKind::Lt),
        ("<=", TokenKind::Le),
        (">", TokenKind::Gt),
        (">=", TokenKind::Ge),
        ("<<", TokenKind::Shl),
        (">>", TokenKind::Shr),
    ];
    for (text, kind) in cases {
        assert_eq!(kinds(&format!("$a = 1 {text} 2"))[3], kind, "{text}");
    }
}

#[test]
fn equals_after_if_means_equality() {
    assert_eq!(kinds("IF $a = 1")[2], TokenKind::Eq);
    assert_eq!(kinds("ELIF $a = 1")[2], TokenKind::Eq);
    // Only the first `=` on the line is rewritten.
    assert_eq!(
        kinds("IF $a = 1 = 2"),
        [
            TokenKind::If,
            TokenKind::Var,
            TokenKind::Eq,
            TokenKind::Int,
            TokenKind::Assign,
            TokenKind::Int,
        ]
    );
    // Outside a condition `=` assigns.
    assert_eq!(kinds("$a = 1")[1], TokenKind::Assign);

    let strict = SyntaxOptions::strict();
    assert_eq!(kinds_with("IF $a = 1", &strict)[2], TokenKind::Assign);
}

#[test]
fn every_line_terminator_becomes_a_newline() {
    for source in ["$a = 1\n$b = 2", "$a = 1\r\n$b = 2", "$a = 1\r$b = 2"] {
        let newlines = parse(source)
            .tokens
            .iter()
            .filter(|token| token.kind == TokenKind::Newline)
            .count();
        assert_eq!(newlines, 1, "{source:?}");
    }
    // Exotic separators are treated as line breaks too.
    let separators = parse("$a = 1\u{2028}$b = 2")
        .tokens
        .iter()
        .filter(|token| token.kind == TokenKind::Newline)
        .count();
    assert_eq!(separators, 1);
}

#[test]
fn variables_constants_and_image_labels() {
    assert_eq!(token_texts("$a _b @c $$d"), ["$a", "_b", "@c", "$$d"]);
    assert_eq!(
        kinds("$a _b @c $$d"),
        [
            TokenKind::Var,
            TokenKind::Const,
            TokenKind::ExternVar,
            TokenKind::Var
        ]
    );
    assert_eq!(
        token_texts("__FILE__ __TIME__ __APP__"),
        ["__FILE__", "__TIME__", "__APP__"]
    );
}

#[test]
fn cjk_identifiers_are_accepted() {
    assert_eq!(kinds("字符 $变量"), [TokenKind::Ident, TokenKind::Var]);
}

#[test]
fn keywords_win_over_field_names_after_dot() {
    // `.NET` looks up keywords before `_expectIdent`.
    assert_eq!(
        kinds("$a.IF"),
        [TokenKind::Var, TokenKind::Dot, TokenKind::If]
    );
    assert_eq!(
        kinds("$a.field"),
        [TokenKind::Var, TokenKind::Dot, TokenKind::Ident]
    );
}

#[test]
fn comments_are_trimmed_and_terminated_by_lines() {
    let result = parse("# hello world\n$a = 1");
    assert_eq!(result.tokens[0].kind, TokenKind::Comment);
    assert_eq!(result.tokens[0].text, "# hello world");
}

#[test]
fn leading_bom_is_ignored() {
    assert_eq!(kinds("\u{feff}$a = 1")[0], TokenKind::Var);
}

#[test]
fn strict_profile_reports_legacy_forms_but_still_parses() {
    let strict = SyntaxOptions::strict();
    let codes = error_codes_with("PRINT 共 & $n", &strict);
    assert!(!codes.is_empty());
    assert!(codes.contains(&codes::UNEXPECTED_TOKEN));
}
