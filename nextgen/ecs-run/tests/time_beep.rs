//! `TIME`/`__TIME__` and `BEEP` host wiring + MCU lowering.
//!
//! `TIME()` and `__TIME__` both report milliseconds elapsed since the host
//! started (real wall-clock, monotonic non-decreasing); on MCU they lower to the
//! TIME syscall (num 1). `BEEP(freq, duration)` executes on the PC path (records a
//! `BEEP` event; Windows Win32 `Beep`, silent elsewhere) and is **elided** from MCU
//! bytecode like PRINT (silent, no buzzer).

mod common;

use easycon_ecs_run::{Host, Op, compile_mcu, run, syscall};

#[test]
fn host_time_advances_with_wall_clock() {
    let host = Host::new();
    assert!(host.time() >= 0);
    std::thread::sleep(std::time::Duration::from_millis(10));
    // Generous lower bound tolerates timer granularity; the clock must advance.
    assert!(
        host.time() >= 5,
        "elapsed ms did not advance: {}",
        host.time()
    );
}

#[test]
fn host_random_range_and_advance() {
    let mut host = Host::new();
    let mut distinct = std::collections::HashSet::new();
    for _ in 0..1000 {
        let v = host.random(10);
        assert!((0..10).contains(&v), "random(10) out of range: {v}");
        distinct.insert(v);
    }
    assert!(distinct.len() > 1, "random must advance, got a constant");
    // max == 1 always yields 0.
    for _ in 0..100 {
        assert_eq!(host.random(1), 0);
    }
}

#[test]
fn time_builtin_and_runtime_value() {
    // __TIME__ (runtime value) and TIME() (builtin) both resolve to elapsed ms.
    let out = run("$a = __TIME__\n$b = TIME()\nPRINT $a\nPRINT $b");
    assert_eq!(out.error, None, "{:?}", out.error);
    assert_eq!(out.stdout.len(), 2);
    let a: i32 = out.stdout[0].parse().unwrap();
    let b: i32 = out.stdout[1].parse().unwrap();
    assert!(
        a >= 0 && b >= 0,
        "elapsed ms must be non-negative: {a}, {b}"
    );
    assert!(b >= a, "clock must be non-decreasing: {a} then {b}");
    // TIME() takes no arguments.
    assert!(run("$t = TIME(1)").error.is_some());
}

#[test]
fn beep_executes_and_records_event() {
    // On non-Windows this is silent (no sound) but still records the event and
    // succeeds; on Windows it additionally calls the Win32 Beep API.
    let out = run("BEEP(440, 100)");
    assert_eq!(out.error, None, "{:?}", out.error);
    assert!(
        out.events.iter().any(|e| e == "BEEP 440 100"),
        "BEEP event missing: {:?}",
        out.events
    );
}

#[test]
fn beep_arity_and_type_errors() {
    assert!(run("BEEP(440)").error.is_some(), "one arg must error");
    assert!(
        run("BEEP(440, 100, 200)").error.is_some(),
        "three args must error"
    );
    assert!(
        run("BEEP(\"x\", 100)").error.is_some(),
        "non-int freq must error"
    );
    assert!(
        run("BEEP(440, \"y\")").error.is_some(),
        "non-int duration must error"
    );
}

#[test]
fn time_and_beep_compile_to_mcu() {
    // BEEP is elided (silent like PRINT): a beep-only script lowers to just Halt.
    let beep = compile_mcu("BEEP(440, 100)").expect("BEEP compiles");
    assert!(beep.funcs[0].code.iter().all(|op| matches!(op, Op::Halt)));
    // TIME() and __TIME__ lower to the TIME syscall (num 1), writing elapsed ms.
    for src in ["$t = TIME()", "$t = __TIME__"] {
        let img = compile_mcu(src).expect("TIME compiles");
        assert!(
            img.funcs[0]
                .code
                .iter()
                .any(|op| matches!(op, Op::Syscall { num, .. } if *num == syscall::TIME)),
            "{src}: expected TIME syscall"
        );
    }
    // TIME still takes no arguments.
    assert!(compile_mcu("$t = TIME(1)").is_err());
}

#[test]
fn c_vm_time_syscall_and_beep_elision() {
    // TIME is not value-aligned (PC wall-clock vs C VM CLOCK_MONOTONIC), so the
    // differential checks structure: each TIME draw becomes a non-negative WAIT
    // event. BEEP is elided on MCU (no event) but recorded on PC.
    let work = std::env::temp_dir().join(format!("ecs-cvm-time-{}", std::process::id()));
    std::fs::create_dir_all(&work).unwrap();
    let bin = common::build_c_vm(&work);

    // TIME()/__TIME__ -> elapsed ms carried as WAIT events.
    let src = "$a = TIME()\nWAIT $a\n$b = __TIME__\nWAIT $b";
    let pc = run(src);
    assert_eq!(pc.error, None);
    let c = common::run_c(&bin, &work, "time", src);
    for ev in [&pc.events, &c.events] {
        assert_eq!(ev.len(), 2, "expected 2 WAIT events: {ev:?}");
        for e in ev {
            let n: i32 = e.strip_prefix("WAIT ").unwrap().parse().unwrap();
            assert!(n >= 0, "elapsed ms must be non-negative: {n}");
        }
    }

    // BEEP is silent on MCU: the C VM emits no BEEP event, PC does.
    let bsrc = "BEEP(440, 100)\nWAIT 5";
    let bpc = run(bsrc);
    assert_eq!(bpc.error, None);
    assert!(bpc.events.iter().any(|e| e == "BEEP 440 100"));
    let bc = common::run_c(&bin, &work, "beep", bsrc);
    assert_eq!(bc.events, vec!["WAIT 5"], "MCU must elide BEEP");

    let _ = std::fs::remove_dir_all(&work);
}
