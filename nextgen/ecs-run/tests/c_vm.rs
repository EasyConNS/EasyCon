//! VMN1 execution differential: the standalone VMN CVM
//! (`src/EasyCon.Vm/native/vmn-vm`, built by `ci/build-vm.sh`) must produce the
//! same domain events as the PC TreeWalk for every corpus script accepted by the
//! VMN1 capability gate. VMN1 erases PRINT/ALERT/BEEP (no console opcode), so
//! stdout/alerts are not part of the VMN observable; computation correctness is
//! covered by the PC golden tests (`corpus.rs`). ECL2 comparison tests live in
//! `tests/mcu.rs`.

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
fn vmn_cvm_matches_pc_on_all_corpus() {
    let work = std::env::temp_dir().join(format!("vmn-cvm-{}", std::process::id()));
    std::fs::create_dir_all(&work).unwrap();
    let dir = corpus_dir();
    let mut checked = 0;

    for name in ALL_CORPUS {
        let source = std::fs::read_to_string(dir.join(format!("{name}.ecs"))).expect("script");
        let pc = easycon_ecs_run::run_named(&source, name);
        assert_eq!(pc.error, None, "{name}: PC error {:?}", pc.error);

        let vmn = match easycon_ecs_run::compile_vmn(&source) {
            Ok(bytes) => common::run_vmn_bytes(&bytes, &work, name),
            Err(err) => {
                let text = err
                    .iter()
                    .map(|d| d.message.as_str())
                    .collect::<Vec<_>>()
                    .join("; ");
                assert!(
                    text.contains("VMN1") || text.contains("unsupported"),
                    "{name}: unexpected VMN gate error: {text}"
                );
                continue;
            }
        };
        assert!(vmn.stdout.is_empty(), "{name}: VMN must elide PRINT");
        assert!(vmn.alerts.is_empty(), "{name}: VMN must elide ALERT");
        assert_eq!(
            pc.events, vmn.events,
            "{name}: events divergence (VMN vs PC)"
        );
        checked += 1;
    }
    let _ = std::fs::remove_dir_all(&work);
    assert!(checked > 0, "no corpus scripts passed the VMN1 gate");
}

#[test]
fn vmn_cvm_matches_pc_on_multi_module() {
    let work = std::env::temp_dir().join(format!("vmn-cvm-proj-{}", std::process::id()));
    std::fs::create_dir_all(work.join("lib")).unwrap();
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
    // WAIT carries the result as an event (PRINT is elided from VMN1).
    std::fs::write(work.join("main.ecs"), "$r = level(4)\nWAIT $r\n").unwrap();

    let pc = easycon_ecs_run::run_project(&work.join("main.ecs"));
    assert_eq!(pc.error, None);
    let units = easycon_ecs_run::load_project(&work.join("main.ecs")).unwrap();
    let refs: Vec<_> = units.iter().map(|m| &m.unit).collect();
    let img = easycon_ecs_run::compile_vmn_units(&refs).expect("compile_vmn_units");
    let vmn = common::run_vmn_bytes(&img.to_bytes(), &work, "proj");
    let _ = std::fs::remove_dir_all(&work);
    assert_eq!(pc.events, vmn.events);
    assert_eq!(pc.events, vec!["WAIT 13"]);
}

#[test]
fn vmn_cvm_rejects_truncated_image() {
    // Flash-block robustness: a truncated/corrupt image must fail loudly
    // (non-zero exit), never read past the buffer or hang.
    let work = std::env::temp_dir().join(format!("vmn-cvm-trunc-{}", std::process::id()));
    std::fs::create_dir_all(&work).unwrap();
    let bytes = easycon_ecs_run::compile_vmn("FOR $i = 1 TO 3\nWAIT $i\nNEXT").unwrap();
    for cut in [4usize, bytes.len() / 2, bytes.len() - 1] {
        let img = work.join(format!("trunc{cut}.vmn"));
        std::fs::write(&img, &bytes[..cut]).unwrap();
        let out = std::process::Command::new(common::vmn_vm_bin())
            .args(["run"])
            .arg(&img)
            .output()
            .expect("run vmn-vm");
        assert!(
            !out.status.success(),
            "cut {cut}: truncated image must be rejected"
        );
    }
    let _ = std::fs::remove_dir_all(&work);
}

#[test]
fn vmn_cvm_matches_pc_on_rand_wait() {
    // RAND is not sequence-aligned (PC host randomness vs CVM LCG), so the
    // differential checks structure: event count, the fixed WAIT events, and
    // each draw's range. WAIT carries each draw as an event.
    let work = std::env::temp_dir().join(format!("vmn-cvm-rand-{}", std::process::id()));
    std::fs::create_dir_all(&work).unwrap();
    let src = "WAIT 100\nFOR $i = 1 TO 12\n$r = RAND(100)\nWAIT $r\nNEXT\nWAIT(25)\n$s = RAND(7)\nWAIT $s\n$z = RAND(0)\nWAIT $z";
    let pc = easycon_ecs_run::run(src);
    assert_eq!(pc.error, None);
    let vmn = common::run_vmn(src, &work, "rand");
    let _ = std::fs::remove_dir_all(&work);
    // 1 + 12 + 1 + 1 + 1 = 16 events; the last is RAND(0) -> WAIT 0 on both.
    for ev in [&pc.events, &vmn.events] {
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
