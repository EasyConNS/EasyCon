//! M4/M5 MCU-path regressions against the C99 lean VM — the only bytecode
//! executor (the Rust reference VM was removed). The C VM must match the PC
//! TreeWalk on codegen control-flow regressions, the capability gate must
//! reject PC-only scripts at compile time, and the wire format must round-trip.
//! Full-corpus and multi-module C-vs-PC differentials live in `tests/c_vm.rs`.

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
    let work = std::env::temp_dir().join(format!("ecs-mcu-{tag}-{}", std::process::id()));
    std::fs::create_dir_all(&work).unwrap();
    work
}

#[test]
fn while_loop_back_jump_regression() {
    // Regression: the WHILE codegen once omitted the back-jump, running the body
    // only once. Sum 1..5 must be 15 on both paths.
    let work = work_dir("while");
    let bin = common::build_c_vm(&work);
    // WAIT carries the sum as an event (PRINT is elided from MCU bytecode).
    let src = "$s = 0\n$i = 1\nWHILE $i <= 5\n$s += $i\n$i += 1\nEND\nWAIT $s";
    let pc = easycon_ecs_run::run(src);
    let c = common::run_c(&bin, &work, "while", src);
    let _ = std::fs::remove_dir_all(&work);
    assert_eq!(pc.error, None);
    assert_eq!(pc.events, vec!["WAIT 15"]);
    assert_eq!(pc.events, c.events);
}

#[test]
fn short_circuit_skips_side_effects() {
    // `false and side()` must not call side() on either path (no $x write).
    let work = work_dir("short");
    let bin = common::build_c_vm(&work);
    let src = "$x = 0\nFUNC side():BOOL\n$x = 99\nRETURN true\nENDFUNC\nIF false and side()\nPRINT \"y\"\nENDIF\nWAIT $x";
    let pc = easycon_ecs_run::run(src);
    let c = common::run_c(&bin, &work, "short", src);
    let _ = std::fs::remove_dir_all(&work);
    assert_eq!(pc.error, None);
    assert_eq!(pc.events, vec!["WAIT 0"]);
    assert_eq!(pc.events, c.events);
}

#[test]
fn for_loop_variable_writes_do_not_affect_iteration() {
    // A hidden counter drives iteration; the loop variable is a per-iteration
    // snapshot. Writing it in the body must NOT change the iteration sequence
    // (.NET binds the FOR variable read-only, so valid programs iterate
    // independently of the variable's body value). PC TreeWalk and C VM agree.
    let work = work_dir("for");
    let bin = common::build_c_vm(&work);
    let src = "FOR $i = 1 TO 5\nWAIT $i\n$i = 100\nNEXT";
    let pc = easycon_ecs_run::run(src);
    let c = common::run_c(&bin, &work, "for1", src);
    assert_eq!(pc.error, None);
    // All five iterations run despite the body setting $i = 100 each time.
    assert_eq!(
        pc.events,
        vec!["WAIT 1", "WAIT 2", "WAIT 3", "WAIT 4", "WAIT 5"]
    );
    assert_eq!(pc.events, c.events);

    // The body still sees the snapshot value, and a conditional body write is
    // visible within that iteration but does not skip later iterations.
    let src2 = "FOR $i = 1 TO 5\nIF $i == 2\n$i = 4\nENDIF\nWAIT $i\nNEXT";
    let pc2 = easycon_ecs_run::run(src2);
    let c2 = common::run_c(&bin, &work, "for2", src2);
    let _ = std::fs::remove_dir_all(&work);
    assert_eq!(
        pc2.events,
        vec!["WAIT 1", "WAIT 4", "WAIT 3", "WAIT 4", "WAIT 5"]
    );
    assert_eq!(pc2.events, c2.events);
}

#[test]
fn gate_rejects_pc_only_scripts() {
    for source in [
        "$c = OCR_CONF()",
        "$n = NET_LOAD(\"m.onnx\")",
        "$h = FOPEN(\"x\", \"r\")",
        "AUDIO_LOAD(\"s\")",
    ] {
        let err = easycon_ecs_run::compile_mcu(source);
        assert!(err.is_err(), "expected gate reject for {source}");
    }
}

#[test]
fn wire_roundtrip_and_size() {
    // The lean wire format drops debug spans; normalize them before comparing.
    fn zero_spans(mut img: easycon_ecs_run::Image) -> easycon_ecs_run::Image {
        for s in &mut img.structs {
            for f in &mut s.fields {
                f.span = Default::default();
            }
        }
        img
    }
    let work = work_dir("wire");
    let bin = common::build_c_vm(&work);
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
        // The decoded image, re-encoded, must still execute identically on the
        // C VM to the PC path.
        let pc = easycon_ecs_run::run_named(&source, name);
        let wire = common::run_c_bytes(&bin, &work, name, &easycon_ecs_run::encode(&back));
        // PRINT/ALERT are elided from MCU bytecode: compare the event stream.
        assert_eq!(pc.events, wire.events, "{name}: wire events divergence");
        sizes.push((name.to_string(), bytes.len()));
    }
    let _ = std::fs::remove_dir_all(&work);
    // Report the ROM footprint per script (informational; budget gate is M5).
    for (name, n) in &sizes {
        eprintln!("{name}: {n} bytes");
    }
}

#[test]
fn mcu_builtin_instruction_shapes() {
    // LEN/APPEND/INT/STRING and WAIT/RAND are dedicated instructions; AMIIBO and
    // TIME are syscalls; PRINT/ALERT/BEEP are elided (no instruction).
    use easycon_ecs_run::{Op, syscall};
    let src = "$a = [1, 2]\n$b = APPEND($a, 3)\n$n = LEN($b)\n$i = INT(\"42\")\n\
               $s = STRING(7)\n$r = RAND(10)\nWAIT 10\nAMIIBO 5\nPRINT $n\nALERT \"hi\"";
    let image = easycon_ecs_run::compile_mcu(src).expect("compile");
    let code = &image.funcs[0].code;
    // Dedicated value coercions.
    assert!(code.iter().any(|op| matches!(op, Op::Append { .. })));
    assert!(code.iter().any(|op| matches!(op, Op::Len { .. })));
    assert!(code.iter().any(|op| matches!(op, Op::Int { .. })));
    assert!(code.iter().any(|op| matches!(op, Op::Str { .. })));
    // WAIT and RAND remain dedicated.
    assert!(code.iter().any(|op| matches!(op, Op::Wait { .. })));
    assert!(code.iter().any(|op| matches!(op, Op::Rand { .. })));
    // AMIIBO is the only syscall in this script (PRINT/ALERT/BEEP are elided).
    let nums: Vec<u8> = code
        .iter()
        .filter_map(|op| match op {
            Op::Syscall { num, .. } => Some(*num),
            _ => None,
        })
        .collect();
    assert_eq!(nums, vec![syscall::AMIIBO]);
    // A print/alert/beep-only script lowers to no instructions (just the implicit
    // halt): BEEP is elided like PRINT (silent, no MCU buzzer).
    let only =
        easycon_ecs_run::compile_mcu("PRINT \"x\"\nALERT \"y\"\nBEEP(440, 100)").expect("compile");
    assert!(only.funcs[0].code.iter().all(|op| matches!(op, Op::Halt)));
    // TIME() and __TIME__ lower to the TIME syscall (num 1), writing elapsed ms.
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
    // TIME takes no arguments.
    assert!(easycon_ecs_run::compile_mcu("$t = TIME(1)").is_err());
}

#[test]
fn budget_gate_and_nqueens_size() {
    const BUDGET: usize = 1024;
    let dir = corpus_dir();
    // Every pure corpus script fits the MCU program budget without optimization.
    for name in ALL_CORPUS {
        let source = std::fs::read_to_string(dir.join(format!("{name}.ecs"))).expect("script");
        let bytes = easycon_ecs_run::compile_mcu_bytes_budget(&source, BUDGET)
            .unwrap_or_else(|e| panic!("{name}: over budget: {e:?}"));
        assert!(bytes.len() <= BUDGET);
    }
    // The budget gate rejects an artificially tight budget.
    let tiny = easycon_ecs_run::compile_mcu_bytes_budget("WAIT 1\nWAIT 2\nWAIT 3", 4);
    assert!(tiny.is_err(), "tight budget must be rejected");

    // nqueens algorithm core (TIME() benchmarking scaffolding stripped to isolate
    // the algorithm) fits the budget and computes the correct solution counts on
    // the C VM.
    let repo_root = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .parent()
        .unwrap()
        .parent()
        .unwrap()
        .to_path_buf();
    let nq = std::fs::read_to_string(repo_root.join("examples/nqueens_bitwise.ecs")).unwrap();
    let core: String = nq
        .lines()
        .filter(|l| !l.contains("TIME()") && !l.contains("$elapsed") && !l.contains("耗时"))
        .collect::<Vec<_>>()
        .join("\n");
    let bytes = easycon_ecs_run::compile_mcu_bytes_budget(&core, BUDGET)
        .unwrap_or_else(|e| panic!("nqueens core over budget: {e:?}"));
    assert!(bytes.len() <= BUDGET, "nqueens core {} bytes", bytes.len());
    let work = work_dir("nqueens");
    let bin = common::build_c_vm(&work);
    // PRINT is elided from MCU bytecode, so the solution counts are verified on
    // the PC path; the C VM must still execute the core cleanly (events match).
    let pc = easycon_ecs_run::run(&core);
    assert_eq!(pc.error, None);
    let c = common::run_c(&bin, &work, "nqueens", &core);
    let _ = std::fs::remove_dir_all(&work);
    assert_eq!(pc.events, c.events);
    // 8-queens has 92 solutions; the n=4..10 sweep yields 2,10,4,40,92,352,724.
    let counts: Vec<&str> = pc
        .stdout
        .iter()
        .filter_map(|l| l.strip_prefix("总解数: "))
        .collect();
    assert_eq!(counts, vec!["92", "2", "10", "4", "40", "92", "352", "724"]);
}
