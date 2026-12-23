//! Compatibility gauntlet: every script that ships with EasyCon must parse
//! with the default (compatible) profile.

mod common;

use common::parse_ok;

macro_rules! script {
    ($path:literal) => {
        ($path, include_str!(concat!("../../../", $path)))
    };
}

/// Real scripts from the bytecode corpus and the example projects.
const SCRIPTS: &[(&str, &str)] = &[
    script!("test/EasyCon.Tests/Bytecode/corpus/amiibo_select.ecs"),
    script!("test/EasyCon.Tests/Bytecode/corpus/arith.ecs"),
    script!("test/EasyCon.Tests/Bytecode/corpus/events.ecs"),
    script!("test/EasyCon.Tests/Bytecode/corpus/key_events.ecs"),
    script!("test/EasyCon.Tests/Bytecode/corpus/key_variable.ecs"),
    script!("test/EasyCon.Tests/Bytecode/corpus/loop_sieve.ecs"),
    script!("test/EasyCon.Tests/Bytecode/corpus/mixed_semantics.ecs"),
    script!("test/EasyCon.Tests/Bytecode/corpus/nested_for.ecs"),
    script!("test/EasyCon.Tests/Bytecode/corpus/nested_structs.ecs"),
    script!("test/EasyCon.Tests/Bytecode/corpus/pinned_strings.ecs"),
    script!("test/EasyCon.Tests/Bytecode/corpus/strings_arrays.ecs"),
    script!("test/EasyCon.Tests/Bytecode/corpus/structs.ecs"),
    script!("test/EasyCon.Tests/Bytecode/corpus/wide_values.ecs"),
    script!("examples/audio-load-score.ecs"),
    script!("examples/audio-observe.ecs"),
    script!("examples/audio-reload.ecs"),
    script!("examples/csv_test/lib/linux/csv_linux.ecs"),
    script!("examples/csv_test/lib/win/csv_windows.ecs"),
    script!("examples/csv_test/main.ecs"),
    script!("examples/import测试/lib/MATH.ecs"),
    script!("examples/nqueens_bitwise.ecs"),
    script!("examples/pokemon-box/lib/pokedex.ecs"),
    script!("examples/pokemon-box/main.ecs"),
    script!("examples/pokemon-stats.ecs"),
    script!("examples/ppocr-det-find.ecs"),
    script!("examples/ZA刷头目利欧路/lib/循环搜图.ecs"),
    script!("examples/ZA刷头目利欧路/main.ecs"),
    script!("vscode-plugin/samples/main.ecs"),
];

#[test]
fn every_shipped_script_parses() {
    for (path, text) in SCRIPTS {
        let result = easycon_ecs::parse_named(path, text);
        assert!(
            !result.has_errors(),
            "{path} does not parse:\n{}",
            result.render_diagnostics()
        );
        assert!(
            !result.unit.statements.is_empty(),
            "{path} produced no statements"
        );
    }
}

#[test]
fn every_shipped_script_tokenizes_without_lexical_errors() {
    for (path, text) in SCRIPTS {
        let result = easycon_ecs::parse_named(path, text);
        let lexical: Vec<_> = result
            .diagnostics
            .iter()
            .filter(|diagnostic| {
                matches!(
                    diagnostic.code,
                    easycon_ecs::codes::BAD_CHARACTER
                        | easycon_ecs::codes::INVALID_NUMBER
                        | easycon_ecs::codes::UNTERMINATED_STRING
                        | easycon_ecs::codes::KEYWORD_MUST_BE_LOWERCASE
                )
            })
            .collect();
        assert!(lexical.is_empty(), "{path}: {lexical:?}");
    }
}

#[test]
fn every_prefix_parses_without_panicking() {
    // Truncated input (partial paste, editor autosave) must end in diagnostics,
    // never in the parser's `advance().expect(...)` guards. Every char-boundary
    // prefix subsumes line prefixes and also cuts mid-token and mid-string.
    for (path, text) in SCRIPTS {
        for end in text
            .char_indices()
            .map(|(index, _)| index)
            .chain(std::iter::once(text.len()))
        {
            let result = easycon_ecs::parse_named(path, &text[..end]);
            // Rendering EOF-anchored spans is part of the robustness surface.
            result.render_diagnostics();
        }
    }
}

#[test]
fn every_line_break_produces_one_newline_token() {
    // A regression guard for the line-oriented lexer: no line may be merged or
    // split, otherwise statements silently change meaning.
    for (path, text) in SCRIPTS {
        let newlines = parse_ok(text)
            .tokens
            .iter()
            .filter(|token| token.kind == easycon_ecs::TokenKind::Newline)
            .count();
        assert_eq!(newlines, count_line_breaks(text), "{path}");
    }
}

fn count_line_breaks(text: &str) -> usize {
    let bytes = text.as_bytes();
    let mut count = 0;
    let mut index = 0;
    while index < bytes.len() {
        match bytes[index] {
            b'\r' => {
                count += 1;
                index += if bytes.get(index + 1) == Some(&b'\n') {
                    2
                } else {
                    1
                };
            }
            b'\n' => {
                count += 1;
                index += 1;
            }
            _ => index += 1,
        }
    }
    count
}
