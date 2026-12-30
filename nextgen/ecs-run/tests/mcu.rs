//! VMN1 execution regressions + ECL2 comparison tests.
//!
//! The compiler library emits VMN1 bytes; execution tests invoke the standalone
//! VMN CVM (`src/EasyCon.Vm/native/vmn-vm`) as an external process. ECL2
//! `compile_mcu` / `encode` / `decode` are retained solely for comparison tests.
//! Full-corpus and multi-module VMN differentials live in `tests/c_vm.rs`.

mod common;

use std::path::PathBuf;

const ALL_CORPUS: &[&str] = &[
    "key_variable",
    "key_events",
    "events",
    "loop_sieve",
    "nested_for",
    "pinned_strings",
    "strings_arrays",
    "amiibo_select",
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
        assert!(dir.pop(), "corpus directory not found");
    }
}

fn work_dir(tag: &str) -> PathBuf {
    let work = std::env::temp_dir().join(format!("vmn-mcu-{tag}-{}", std::process::id()));
    std::fs::create_dir_all(&work).unwrap();
    work
}

#[test]
fn while_loop_back_jump_regression() {
    // Regression: the WHILE codegen once omitted the back-jump, running the body
    // only once. Sum 1..5 must be 15 on both paths.
    let work = work_dir("while");
    // WAIT carries the sum as an event (PRINT is elided from VMN1).
    let src = "$s = 0\n$i = 1\nWHILE $i <= 5\n$s += $i\n$i += 1\nEND\nWAIT $s";
    let pc = easycon_ecs_run::run(src);
    let vmn = common::run_vmn(src, &work, "while");
    let _ = std::fs::remove_dir_all(&work);
    assert_eq!(pc.error, None);
    assert_eq!(pc.events, vec!["WAIT 15"]);
    assert_eq!(pc.events, vmn.events);
}

#[test]
fn short_circuit_skips_side_effects() {
    // `false and side()` must not call side() on either path (no $x write).
    let work = work_dir("short");
    let src = "$x = 0\nFUNC side():BOOL\n$x = 99\nRETURN true\nENDFUNC\nIF false and side()\nPRINT \"y\"\nENDIF\nWAIT $x";
    let pc = easycon_ecs_run::run(src);
    let vmn = common::run_vmn(src, &work, "short");
    let _ = std::fs::remove_dir_all(&work);
    assert_eq!(pc.error, None);
    assert_eq!(pc.events, vec!["WAIT 0"]);
    assert_eq!(pc.events, vmn.events);
}

#[test]
fn for_loop_variable_writes_do_not_affect_iteration() {
    // A hidden counter drives iteration; the loop variable is a per-iteration
    // snapshot. Writing it in the body must NOT change the iteration sequence.
    let work = work_dir("for");
    let src = "FOR $i = 1 TO 5\nWAIT $i\n$i = 100\nNEXT";
    let pc = easycon_ecs_run::run(src);
    let vmn = common::run_vmn(src, &work, "for1");
    assert_eq!(pc.error, None);
    assert_eq!(
        pc.events,
        vec!["WAIT 1", "WAIT 2", "WAIT 3", "WAIT 4", "WAIT 5"]
    );
    assert_eq!(pc.events, vmn.events);

    let src2 = "FOR $i = 1 TO 5\nIF $i == 2\n$i = 4\nENDIF\nWAIT $i\nNEXT";
    let pc2 = easycon_ecs_run::run(src2);
    let vmn2 = common::run_vmn(src2, &work, "for2");
    let _ = std::fs::remove_dir_all(&work);
    assert_eq!(
        pc2.events,
        vec!["WAIT 1", "WAIT 4", "WAIT 3", "WAIT 4", "WAIT 5"]
    );
    assert_eq!(pc2.events, vmn2.events);
}

#[test]
fn gate_rejects_pc_only_scripts() {
    // Both the VMN1 gate and the ECL2 comparison gate reject PC-only scripts.
    for source in [
        "$c = OCR_CONF()",
        "$n = NET_LOAD(\"m.onnx\")",
        "$h = FOPEN(\"x\", \"r\")",
        "AUDIO_LOAD(\"s\")",
    ] {
        assert!(
            easycon_ecs_run::compile_vmn(source).is_err(),
            "expected VMN1 gate reject for {source}"
        );
        assert!(
            easycon_ecs_run::compile_mcu(source).is_err(),
            "expected ECL2 gate reject for {source}"
        );
    }
}

#[test]
fn ecl2_wire_roundtrip_and_size() {
    // ECL2 comparison: the encoder/decoder round-trip drops debug spans;
    // normalize them before comparing.
    fn zero_spans(mut img: easycon_ecs_run::Image) -> easycon_ecs_run::Image {
        for s in &mut img.structs {
            for f in &mut s.fields {
                f.span = Default::default();
            }
        }
        img
    }
    let dir = corpus_dir();
    let mut sizes = Vec::new();
    for name in ALL_CORPUS {
        let source = std::fs::read_to_string(dir.join(format!("{name}.ecs"))).expect("script");
        let image = easycon_ecs_run::compile_mcu(&source).expect("compile");
        let bytes = easycon_ecs_run::encode(&image);
        let back = easycon_ecs_run::decode(&bytes).expect("decode");
        assert_eq!(
            zero_spans(image.clone()),
            zero_spans(back.clone()),
            "{name}: wire round-trip mismatch"
        );
        sizes.push((name.to_string(), bytes.len()));
    }
    for (name, n) in &sizes {
        eprintln!("ecl2 {name}: {n} bytes");
    }
}

#[test]
fn ecl2_builtin_instruction_shapes() {
    // ECL2 comparison: LEN/APPEND/INT/STRING and WAIT/RAND are dedicated
    // instructions; AMIIBO and TIME are syscalls; PRINT/ALERT/BEEP are elided.
    use easycon_ecs_run::{Op, syscall};
    let src = "$a = [1, 2]\n$b = APPEND($a, 3)\n$n = LEN($b)\n$i = INT(\"42\")\n\
               $s = STRING(7)\n$r = RAND(10)\nWAIT 10\nAMIIBO 5\nPRINT $n\nALERT \"hi\"";
    let image = easycon_ecs_run::compile_mcu(src).expect("compile");
    let code = &image.funcs[0].code;
    assert!(code.iter().any(|op| matches!(op, Op::Append { .. })));
    assert!(code.iter().any(|op| matches!(op, Op::Len { .. })));
    assert!(code.iter().any(|op| matches!(op, Op::Int { .. })));
    assert!(code.iter().any(|op| matches!(op, Op::Str { .. })));
    assert!(code.iter().any(|op| matches!(op, Op::Wait { .. })));
    assert!(code.iter().any(|op| matches!(op, Op::Rand { .. })));
    let nums: Vec<u8> = code
        .iter()
        .filter_map(|op| match op {
            Op::Syscall { num, .. } => Some(*num),
            _ => None,
        })
        .collect();
    assert_eq!(nums, vec![syscall::AMIIBO]);
    let only =
        easycon_ecs_run::compile_mcu("PRINT \"x\"\nALERT \"y\"\nBEEP(440, 100)").expect("compile");
    assert!(only.funcs[0].code.iter().all(|op| matches!(op, Op::Halt)));
    for src in ["$t = TIME()", "$t = __TIME__"] {
        let img = easycon_ecs_run::compile_mcu(src).expect("compile TIME");
        assert!(
            img.funcs[0]
                .code
                .iter()
                .any(|op| matches!(op, Op::Syscall { num, .. } if *num == syscall::TIME)),
            "{src}: expected TIME syscall"
        );
    }
    assert!(easycon_ecs_run::compile_mcu("$t = TIME(1)").is_err());
}

#[test]
fn ecl2_budget_gate_and_vmn_nqueens() {
    const BUDGET: usize = 1024;
    let dir = corpus_dir();
    for name in ALL_CORPUS {
        let source = std::fs::read_to_string(dir.join(format!("{name}.ecs"))).expect("script");
        let bytes = easycon_ecs_run::compile_mcu_bytes_budget(&source, BUDGET)
            .unwrap_or_else(|e| panic!("{name}: over budget: {e:?}"));
        assert!(bytes.len() <= BUDGET);
    }
    let tiny = easycon_ecs_run::compile_mcu_bytes_budget("WAIT 1\nWAIT 2\nWAIT 3", 4);
    assert!(tiny.is_err(), "tight budget must be rejected");

    // nqueens algorithm core computed on the VMN CVM (PRINT is erased in VMN1,
    // so solution counts are verified on the PC path).
    let repo_root = common::repo_root();
    let nq = std::fs::read_to_string(repo_root.join("examples/nqueens_bitwise.ecs")).unwrap();
    let core: String = nq
        .lines()
        .filter(|l| !l.contains("TIME()") && !l.contains("$elapsed") && !l.contains("耗时"))
        .collect::<Vec<_>>()
        .join("\n")
        + "\nWAIT $result\n";
    let work = work_dir("nqueens");
    let pc = easycon_ecs_run::run(&core);
    assert_eq!(pc.error, None);
    let vmn = common::run_vmn(&core, &work, "nqueens");
    let _ = std::fs::remove_dir_all(&work);
    assert_eq!(pc.events, vmn.events);
    let counts: Vec<&str> = pc
        .stdout
        .iter()
        .filter_map(|l| l.strip_prefix("总解数: "))
        .collect();
    assert_eq!(counts, vec!["92", "2", "10", "4", "40", "92", "352", "724"]);
}
