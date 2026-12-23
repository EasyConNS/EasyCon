//! Configuration surface: serde wiring and per-feature legacy toggles.

mod common;

use common::error_codes_with;
use easycon_ecs::{LegacySyntax, SyntaxOptions, codes, parse_with_options};

#[test]
fn defaults_enable_every_legacy_form() {
    let options = SyntaxOptions::default();
    assert_eq!(options, SyntaxOptions::compatible());
    assert_eq!(options.legacy, LegacySyntax::all());
    assert!(options.legacy.lenient_keyword_case);
    assert!(options.legacy.equals_in_condition);
    assert!(options.legacy.print_word_arguments);
    assert!(options.legacy.implicit_wait);
    assert!(options.legacy.bare_call_statements);
}

#[test]
fn strict_disables_every_legacy_form() {
    assert_eq!(SyntaxOptions::strict().legacy, LegacySyntax::none());
}

#[test]
fn options_deserialize_from_partial_json() {
    let options: SyntaxOptions =
        serde_json::from_str(r#"{"legacy":{"implicit_wait":false}}"#).unwrap();
    assert!(!options.legacy.implicit_wait);
    // Everything else keeps the compatibility default.
    assert!(options.legacy.equals_in_condition);
    assert!(options.legacy.print_word_arguments);
    assert!(options.legacy.bare_call_statements);
    assert!(options.legacy.lenient_keyword_case);
}

#[test]
fn options_round_trip_through_json() {
    let options = SyntaxOptions::strict();
    let json = serde_json::to_string(&options).unwrap();
    let back: SyntaxOptions = serde_json::from_str(&json).unwrap();
    assert_eq!(back, options);
}

#[test]
fn unknown_keys_are_rejected() {
    let error = serde_json::from_str::<SyntaxOptions>(r#"{"legacy":{"nope":true}}"#);
    assert!(error.is_err());

    let error = serde_json::from_str::<SyntaxOptions>(r#"{"typo":{}}"#);
    assert!(error.is_err());
}

#[test]
fn keyword_case_toggle_is_isolated() {
    let options = SyntaxOptions {
        legacy: LegacySyntax {
            lenient_keyword_case: false,
            ..LegacySyntax::all()
        },
    };
    // `if` becomes a plain call and `endif` a bare identifier.
    let codes = error_codes_with("if 1\nendif", &options);
    assert!(
        codes.contains(&codes::INVALID_EXPRESSION_STATEMENT),
        "{codes:?}"
    );
    assert!(!parse_with_options("IF 1\nENDIF", &options).has_errors());
    // Pad words follow the same switch.
    assert!(parse_with_options("LS UP", &options).diagnostics.is_empty());
    assert!(parse_with_options("ls up", &options).has_errors());
}

#[test]
fn equality_toggle_is_isolated() {
    let options = SyntaxOptions {
        legacy: LegacySyntax {
            equals_in_condition: false,
            ..LegacySyntax::all()
        },
    };
    assert!(!parse_with_options("IF $a == 1\nENDIF", &options).has_errors());
    assert!(parse_with_options("IF $a = 1\nENDIF", &options).has_errors());
    // Plain assignment is unaffected.
    assert!(!parse_with_options("$a = 1", &options).has_errors());
}

#[test]
fn print_words_toggle_is_isolated() {
    let options = SyntaxOptions {
        legacy: LegacySyntax {
            print_word_arguments: false,
            ..LegacySyntax::all()
        },
    };
    assert!(
        parse_with_options("PRINT \"共\" & $n", &options)
            .diagnostics
            .is_empty()
    );
    assert!(parse_with_options("PRINT 共 & $n", &options).has_errors());
}

#[test]
fn implicit_wait_toggle_is_isolated() {
    let options = SyntaxOptions {
        legacy: LegacySyntax {
            implicit_wait: false,
            ..LegacySyntax::all()
        },
    };
    assert!(
        parse_with_options("WAIT 500", &options)
            .diagnostics
            .is_empty()
    );
    assert!(parse_with_options("500", &options).has_errors());
}

#[test]
fn bare_call_toggle_is_isolated() {
    let options = SyntaxOptions {
        legacy: LegacySyntax {
            bare_call_statements: false,
            ..LegacySyntax::all()
        },
    };
    assert!(
        parse_with_options("AUDIO_LOAD(\"x\")", &options)
            .diagnostics
            .is_empty()
    );
    assert!(parse_with_options("AUDIO_LOAD \"x\"", &options).has_errors());
    // Statement forms of WAIT/CALL are canonical, not legacy.
    assert!(
        parse_with_options("WAIT 100", &options)
            .diagnostics
            .is_empty()
    );
    assert!(
        parse_with_options("CALL f", &options)
            .diagnostics
            .is_empty()
    );
    // `PRINT` is handled by its own toggle.
    assert!(
        parse_with_options("PRINT \"x\"", &options)
            .diagnostics
            .is_empty()
    );
}

#[test]
fn disabling_one_form_does_not_affect_the_others() {
    let options = SyntaxOptions {
        legacy: LegacySyntax {
            implicit_wait: false,
            ..LegacySyntax::all()
        },
    };
    assert!(
        parse_with_options("PRINT 共 & $n", &options)
            .diagnostics
            .is_empty()
    );
    assert!(
        parse_with_options("IF $a = 1\nENDIF", &options)
            .diagnostics
            .is_empty()
    );
    assert!(
        parse_with_options("AUDIO_LOAD \"x\"", &options)
            .diagnostics
            .is_empty()
    );
    assert!(
        parse_with_options("if 1\nendif", &options)
            .diagnostics
            .is_empty()
    );
}
