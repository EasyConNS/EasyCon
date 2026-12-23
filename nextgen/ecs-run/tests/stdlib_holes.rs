//! stdlib native holes on the PC interpreter: JQ (JSON path query) and ENCODE
//! (byte-array → text). Both are PC-only primitives; the MCU capability gate
//! rejects them at compile time (caps.rs lists them MCU-unavailable).
//!
//! ECS strings use single-quote delimiters for JSON so the inner double quotes
//! need no escaping (the lexer keeps backslash escapes raw, so `\"` would not
//! survive as valid JSON).

use easycon_ecs_run::{compile_mcu, run};

fn stdout(src: &str) -> Vec<String> {
    let out = run(src);
    assert_eq!(out.error, None, "source:\n{src}\nerror: {:?}", out.error);
    out.stdout
}

#[test]
fn jq_nested_object_path() {
    assert_eq!(
        stdout("$r = JQ('{\"a\":1,\"b\":{\"c\":2}}', '.b.c')\nPRINT $r"),
        vec!["2"]
    );
}

#[test]
fn jq_array_index() {
    assert_eq!(stdout("$r = JQ('[10,20,30]', '[1]')\nPRINT $r"), vec!["20"]);
}

#[test]
fn jq_string_value_unquoted() {
    assert_eq!(
        stdout("$r = JQ('{\"name\":\"ash\"}', '.name')\nPRINT $r"),
        vec!["ash"]
    );
}

#[test]
fn jq_missing_key_is_empty() {
    assert_eq!(
        stdout("$r = JQ('{\"a\":1}', '.missing')\nPRINT $r"),
        vec![""]
    );
}

#[test]
fn jq_invalid_json_is_empty() {
    assert_eq!(stdout("$r = JQ('not json', '.a')\nPRINT $r"), vec![""]);
}

#[test]
fn encode_utf8() {
    assert_eq!(
        stdout("$r = ENCODE([72,105], \"utf8\")\nPRINT $r"),
        vec!["Hi"]
    );
}

#[test]
fn encode_unicode_utf16le() {
    assert_eq!(
        stdout("$r = ENCODE([72,0,105,0], \"unicode\")\nPRINT $r"),
        vec!["Hi"]
    );
}

#[test]
fn encode_one_arg_defaults_to_utf8() {
    assert_eq!(stdout("$r = ENCODE([72,105])\nPRINT $r"), vec!["Hi"]);
}

#[test]
fn encode_unknown_format_falls_back_to_utf8() {
    assert_eq!(
        stdout("$r = ENCODE([72,105], \"bogus\")\nPRINT $r"),
        vec!["Hi"]
    );
}

#[test]
fn mcu_rejects_jq() {
    let err = compile_mcu("$r = JQ('{}', '.a')").unwrap_err();
    assert!(err.0.contains("JQ"), "expected JQ blocker, got: {}", err.0);
}

#[test]
fn mcu_rejects_encode() {
    let err = compile_mcu("$r = ENCODE([72,105])").unwrap_err();
    assert!(
        err.0.contains("ENCODE"),
        "expected ENCODE blocker, got: {}",
        err.0
    );
}
