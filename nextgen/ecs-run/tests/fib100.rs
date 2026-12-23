//! End-to-end compile test for the tail-recursive Fibonacci(100) script
//! (`examples/fib100.ecs`).
//!
//! F(100) = 354224848179261915075 ≈ 3.54e20, far beyond ECS `INT` (i32, which
//! wraps past F(46)), so the accumulators are `DOUBLE`. The self tail call
//! `RETURN fib($n-1, $b, $a+$b)` is eliminated by TRE into `Move…; Jump 0`, so
//! the 100-deep recursion runs in a single frame on both the PC trampoline and
//! the C VM. `PRINT` is PC-only (elided in MCU bytecode), so the C VM run is
//! asserted to execute cleanly rather than to echo the value.

mod common;

use easycon_ecs_run::{Op, compile_mcu, decode, encode, run};

const FIB: usize = 1; // entry is funcs[0]; fib is the first user function

fn source() -> String {
    std::fs::read_to_string(common::manifest_dir().join("examples/fib100.ecs"))
        .expect("read examples/fib100.ecs")
}

/// Independent iterative oracle for F(100) in f64 (same addition order as the
/// script's accumulator, so bit-identical).
fn f100_oracle() -> f64 {
    let (mut a, mut b) = (0.0f64, 1.0f64);
    for _ in 0..100 {
        let t = a + b;
        a = b;
        b = t;
    }
    a
}

#[test]
fn pc_prints_f100() {
    let out = run(&source());
    assert_eq!(out.error, None, "PC run failed: {:?}", out.error);
    assert_eq!(
        out.stdout.len(),
        1,
        "expected one PRINT line: {:?}",
        out.stdout
    );
    let printed = out.stdout[0].parse::<f64>().expect("PRINT is a number");
    assert_eq!(printed, f100_oracle(), "printed value must equal F(100)");
    eprintln!("fib(100) PRINT → {}", out.stdout[0]);
}

#[test]
fn compiles_to_mcu_with_tail_call_eliminated() {
    let img = compile_mcu(&source()).expect("fib100 must pass the MCU gate");
    let code = &img.funcs[FIB].code;
    assert!(
        code.iter().any(|op| matches!(op, Op::Jump { t: 0 })),
        "TRE must lower the self tail call to Jump 0, got {code:?}"
    );
    assert!(
        !code
            .iter()
            .any(|op| matches!(op, Op::Call { func, .. } if *func as usize == FIB)),
        "TRE must remove the self Call, got {code:?}"
    );
    // The wire image round-trips (valid ECL2 bytecode).
    let bytes = encode(&img);
    assert_eq!(decode(&bytes).expect("decode"), img);
    eprintln!(
        "MCU image: {} funcs, {} wire bytes",
        img.funcs.len(),
        bytes.len()
    );
}

#[test]
fn runs_cleanly_on_the_c_vm() {
    let work = std::env::temp_dir().join("easycon_fib100");
    std::fs::create_dir_all(&work).unwrap();
    let bin = common::build_c_vm(&work);
    let bytes = easycon_ecs_run::compile_mcu_bytes(&source()).expect("compile bytes");
    let parsed = common::run_c_bytes(&bin, &work, "fib100", &bytes);
    // PRINT is elided on MCU: no stdout, no events, clean exit (asserted by helper).
    assert!(
        parsed.stdout.is_empty(),
        "MCU elides PRINT: {:?}",
        parsed.stdout
    );
    assert!(
        parsed.events.is_empty(),
        "no pad/wait events: {:?}",
        parsed.events
    );
}
