//! M4 native differential: the C99 lean VM — the only MCU bytecode executor —
//! must produce the same **events** as the PC TreeWalk for every pure corpus
//! script. MCU bytecode elides PRINT/ALERT (the MCU has no console), so stdout
//! and alerts are not part of the MCU observable; computation correctness is
//! covered by the PC golden tests (corpus.rs). The C VM is compiled on the fly
//! with the same strict flags as ci/build-vm.sh.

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
    let mut dir = common::manifest_dir();
    loop {
        let candidate = dir.join("test/EasyCon.Tests/Bytecode/corpus");
        if candidate.is_dir() {
            return candidate;
        }
        assert!(dir.pop(), "corpus directory not found");
    }
}

#[test]
fn c_vm_matches_pc_on_all_corpus() {
    let work = std::env::temp_dir().join(format!("ecs-cvm-{}", std::process::id()));
    std::fs::create_dir_all(&work).unwrap();
    let bin = common::build_c_vm(&work);
    let dir = corpus_dir();

    for name in ALL_CORPUS {
        let source = std::fs::read_to_string(dir.join(format!("{name}.ecs"))).expect("script");
        let pc = easycon_ecs_run::run_named(&source, name);
        assert_eq!(pc.error, None, "{name}: PC error {:?}", pc.error);

        let c = common::run_c(&bin, &work, name, &source);
        // PRINT/ALERT are elided from MCU bytecode: the C VM emits no console
        // output. The differential compares the observable event stream.
        assert!(c.stdout.is_empty(), "{name}: MCU must elide PRINT");
        assert!(c.alerts.is_empty(), "{name}: MCU must elide ALERT");
        assert_eq!(pc.events, c.events, "{name}: events divergence (C vs PC)");
    }
    let _ = std::fs::remove_dir_all(&work);
}

#[test]
fn c_vm_matches_pc_on_multi_module() {
    let work = std::env::temp_dir().join(format!("ecs-cvm-proj-{}", std::process::id()));
    std::fs::create_dir_all(work.join("lib")).unwrap();
    let bin = common::build_c_vm(&work);
    std::fs::write(
        work.join("lib/utils.ecs"),
        "_scale = 3\nFUNC scale($x:INT):INT\nRETURN $x * _scale\nENDFUNC\n",
    )
    .unwrap();
    std::fs::write(
        work.join("lib/level.ecs"),
        "FUNC level($x:INT):INT\nRETURN scale($x) + 1\nENDFUNC\n",
    )
    .unwrap();
    // WAIT carries the result as an event (PRINT is elided from MCU bytecode).
    std::fs::write(work.join("main.ecs"), "$r = level(4)\nWAIT $r\n").unwrap();

    let pc = easycon_ecs_run::run_project(&work.join("main.ecs"));
    assert_eq!(pc.error, None);
    let bytes = easycon_ecs_run::compile_project_mcu_bytes(&work.join("main.ecs")).unwrap();
    let c = common::run_c_bytes(&bin, &work, "proj", &bytes);
    let _ = std::fs::remove_dir_all(&work);
    assert_eq!(pc.events, c.events);
    assert_eq!(pc.events, vec!["WAIT 13"]);
}

#[test]
fn c_vm_rejects_truncated_image() {
    // Flash-block robustness: a truncated/corrupt image must fail loudly
    // (non-zero exit), never read past the buffer or hang.
    let work = std::env::temp_dir().join(format!("ecs-cvm-trunc-{}", std::process::id()));
    std::fs::create_dir_all(&work).unwrap();
    let bin = common::build_c_vm(&work);
    let bytes = easycon_ecs_run::compile_mcu_bytes("FOR $i = 1 TO 3\nPRINT $i\nNEXT").unwrap();
    for cut in [4usize, bytes.len() / 2, bytes.len() - 1] {
        let img = work.join(format!("trunc{cut}.ecl"));
        std::fs::write(&img, &bytes[..cut]).unwrap();
        let out = std::process::Command::new(&bin)
            .arg(&img)
            .output()
            .expect("run C VM");
        assert!(
            !out.status.success(),
            "cut {cut}: truncated image must be rejected"
        );
    }
    let _ = std::fs::remove_dir_all(&work);
}

#[test]
fn c_vm_matches_pc_on_rand_wait() {
    // RAND is not sequence-aligned (PC host randomness vs libc rand() on the C
    // VM), so the differential checks structure: event count, the fixed WAIT
    // events, and each draw's range. WAIT carries each draw as an event (PRINT
    // is elided from MCU bytecode).
    let work = std::env::temp_dir().join(format!("ecs-cvm-rand-{}", std::process::id()));
    std::fs::create_dir_all(&work).unwrap();
    let bin = common::build_c_vm(&work);
    let src = "WAIT 100\nFOR $i = 1 TO 12\n$r = RAND(100)\nWAIT $r\nNEXT\nWAIT(25)\n$s = RAND(7)\nWAIT $s\n$z = RAND(0)\nWAIT $z";
    let pc = easycon_ecs_run::run(src);
    assert_eq!(pc.error, None);
    let c = common::run_c(&bin, &work, "rand", src);
    let _ = std::fs::remove_dir_all(&work);
    // 1 + 12 + 1 + 1 + 1 = 16 events; the last is RAND(0) -> WAIT 0 on both.
    for ev in [&pc.events, &c.events] {
        assert_eq!(ev.len(), 16);
        assert_eq!(ev[0], "WAIT 100");
        assert_eq!(ev[13], "WAIT 25");
        assert_eq!(ev[15], "WAIT 0");
        for e in &ev[1..13] {
            let n: i32 = e.strip_prefix("WAIT ").unwrap().parse().unwrap();
            assert!((0..100).contains(&n), "RAND(100) draw out of range: {n}");
        }
        let n: i32 = ev[14].strip_prefix("WAIT ").unwrap().parse().unwrap();
        assert!((0..7).contains(&n), "RAND(7) draw out of range: {n}");
    }
}
