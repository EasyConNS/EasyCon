//! Corpus parity for the PC TreeWalk path.
//!
//! Reuses the language-level golden files from
//! `test/EasyCon.Tests/Bytecode/corpus` (`.ecs` / `.expected` / `.events`).
//! M0 targets the simplest scripts; M1 adds arrays/strings/slices/LEN/AMIIBO.

use std::path::PathBuf;

/// Scripts the M0 interpreter must run cleanly.
const M0_SCRIPTS: &[&str] = &["key_variable", "key_events", "events"];

/// Scripts added in M1 (arrays, string ops, slices, LEN, AMIIBO).
const M1_SCRIPTS: &[&str] = &[
    "loop_sieve",
    "nested_for",
    "pinned_strings",
    "strings_arrays",
    "amiibo_select",
];

/// Scripts added in M2 (functions, structs, wide values).
const M2_SCRIPTS: &[&str] = &[
    "arith",
    "structs",
    "nested_structs",
    "mixed_semantics",
    "wide_values",
];

fn corpus_dir() -> PathBuf {
    let mut dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"));
    loop {
        let candidate = dir.join("test/EasyCon.Tests/Bytecode/corpus");
        if candidate.is_dir() {
            return candidate;
        }
        assert!(
            dir.pop(),
            "corpus directory not found above CARGO_MANIFEST_DIR"
        );
    }
}

fn read_lines(path: PathBuf) -> Vec<String> {
    match std::fs::read_to_string(&path) {
        Ok(text) => text.lines().map(str::to_owned).collect(),
        Err(_) => Vec::new(),
    }
}

fn check(name: &str) {
    let dir = corpus_dir();
    let source = std::fs::read_to_string(dir.join(format!("{name}.ecs"))).expect("script");
    let out = easycon_ecs_run::run_named(&source, name);
    assert!(
        out.error.is_none(),
        "{name}: runtime error: {:?}",
        out.error
    );
    let expected = read_lines(dir.join(format!("{name}.expected")));
    let events = read_lines(dir.join(format!("{name}.events")));
    assert_eq!(out.stdout, expected, "{name}: stdout mismatch");
    assert_eq!(out.events, events, "{name}: events mismatch");
}

#[test]
fn m0_corpus() {
    for name in M0_SCRIPTS {
        check(name);
    }
}

#[test]
fn m1_corpus() {
    for name in M1_SCRIPTS {
        check(name);
    }
}

#[test]
fn m2_corpus() {
    for name in M2_SCRIPTS {
        check(name);
    }
}
