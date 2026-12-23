//! `WAIT` and `RAND` must always be **generated** (never elided) and execute with
//! .NET semantics: `WAIT(ms)` emits a wait event (default 50); `RAND(max)` yields
//! an integer in `[0, max)` (default max 100), `max==0` -> 0, `max<0` errors.
//! `RAND` is not sequence-aligned across paths (the PC host uses real
//! randomness, the C VM uses libc `rand()`); the differential checks structure
//! and range, not exact draws.

mod common;

use easycon_ecs_run::{Image, Op, compile_mcu, run};

fn has_op(image: &Image, pred: impl Fn(&Op) -> bool) -> bool {
    image.funcs.iter().any(|f| f.code.iter().any(&pred))
}

#[test]
fn wait_and_rand_instructions_are_emitted() {
    // "不能跳过": the opcode must be present in the generated instruction stream.
    for (src, want_wait, want_rand) in [
        ("WAIT 100", true, false),
        ("WAIT(100)", true, false),
        ("WAIT()", true, false),
        ("$r = RAND()", false, true),
        ("$r = RAND(10)", false, true),
        ("WAIT 50\n$r = RAND(7)\nPRINT $r", true, true),
    ] {
        let img = compile_mcu(src).unwrap_or_else(|e| panic!("{src}: {e:?}"));
        assert_eq!(
            has_op(&img, |o| matches!(o, Op::Wait { .. })),
            want_wait,
            "{src}: Wait emission"
        );
        assert_eq!(
            has_op(&img, |o| matches!(o, Op::Rand { .. })),
            want_rand,
            "{src}: Rand emission"
        );
    }
}

#[test]
fn rand_range_and_defaults() {
    // RAND(10) over many draws stays in [0,10) and the RNG advances.
    // (PRINT scans raw lines, so assign to a variable before printing.)
    let out = run("FOR $i = 1 TO 50\n$r = RAND(10)\nPRINT $r\nNEXT");
    assert_eq!(out.error, None);
    assert_eq!(out.stdout.len(), 50);
    let mut distinct = std::collections::HashSet::new();
    for line in &out.stdout {
        let n: i32 = line.parse().unwrap();
        assert!((0..10).contains(&n), "RAND(10) out of range: {n}");
        distinct.insert(n);
    }
    assert!(distinct.len() > 1, "RAND must advance, got a constant");

    // RAND(0) == 0.
    assert_eq!(run("$r = RAND(0)\nPRINT $r").stdout, vec!["0"]);
    // RAND() default max = 100 -> [0,100).
    let d = run("FOR $i = 1 TO 30\n$r = RAND()\nPRINT $r\nNEXT");
    assert_eq!(d.error, None);
    for line in &d.stdout {
        let n: i32 = line.parse().unwrap();
        assert!((0..100).contains(&n), "RAND() out of range: {n}");
    }
    // RAND(-1) is a runtime error.
    assert!(run("$r = RAND(-1)").error.is_some());
}

#[test]
fn wait_emits_event_and_default() {
    let out = run("WAIT 100\nWAIT(200)\nWAIT()");
    assert_eq!(out.error, None);
    assert_eq!(out.events, vec!["WAIT 100", "WAIT 200", "WAIT 50"]);
}

#[test]
fn rand_wait_pc_mcu_differential() {
    let work = std::env::temp_dir().join(format!("ecs-randwait-{}", std::process::id()));
    std::fs::create_dir_all(&work).unwrap();
    let bin = common::build_c_vm(&work);
    // WAIT carries each draw as an event (PRINT is elided from MCU bytecode).
    let src =
        "WAIT 100\nFOR $i = 1 TO 8\n$r = RAND(100)\nWAIT $r\nNEXT\nWAIT(25)\n$s = RAND(7)\nWAIT $s";
    let pc = run(src);
    let c = common::run_c(&bin, &work, "randwait", src);
    assert_eq!(pc.error, None);
    // RAND is no longer sequence-aligned: compare structure (event count, the
    // fixed WAIT events, each draw's range) rather than exact draw values.
    // 1 (WAIT 100) + 8 draws + 1 (WAIT 25) + 1 (RAND 7 draw) = 11 events.
    for ev in [&pc.events, &c.events] {
        assert_eq!(ev.len(), 11);
        assert_eq!(ev[0], "WAIT 100");
        assert_eq!(ev[9], "WAIT 25");
        for e in &ev[1..9] {
            let n = wait_ms(e);
            assert!((0..100).contains(&n), "RAND(100) draw out of range: {n}");
        }
        let n = wait_ms(&ev[10]);
        assert!((0..7).contains(&n), "RAND(7) draw out of range: {n}");
    }
    // The MCU path must surface the same negative-argument rejection.
    common::run_c_expect_failure(&bin, &work, "randneg", "$r = RAND(-1)");
    assert!(run("$r = RAND(-1)").error.is_some());
    let _ = std::fs::remove_dir_all(&work);
}

fn wait_ms(ev: &str) -> i32 {
    ev.strip_prefix("WAIT ").unwrap().parse().unwrap()
}
