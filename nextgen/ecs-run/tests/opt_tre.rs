//! Phase-3 tail-recursion-elimination (TRE) tests. TRE is a *lowering*, not an
//! AST transform: `optimize_unit` leaves the tree unchanged, so the PC path is
//! asserted via opt-on/off `RunOutput` equivalence and the MCU path via
//! structural assertions on the compiled image (self tail Call+Ret → Move+Jump 0).
//!
//! Scope mirrors .NET `SsaTailRecursionElimination`: only **direct self** tail
//! calls are eliminated (no mutual recursion, no non-tail position). The C VM
//! needs no change — `Jump` already exists.
//!
//! Semantic note (documented in docs/Script.md): a tail call no longer counts
//! against `MAX_CALL_DEPTH` (1024). Well-formed scripts (depth < 1024) are
//! bit-identical on/off; a runaway tail recursion that *used* to error at the cap
//! now runs (PC trampoline / MCU single-frame loop) instead of failing.

mod common;

use easycon_ecs_run::{
    Op, OptimizeOptions, RunOutput, compile_mcu_with_options, run_named_with_options,
};

/// TRE in isolation (no folding / DCE / pruning) so structural assertions about
/// the tail-call lowering are not confounded by other passes.
fn tre_on() -> OptimizeOptions {
    OptimizeOptions {
        constant_folding: false,
        dead_code: false,
        unreachable_functions: false,
        tail_recursion: true,
    }
}

fn tre_off() -> OptimizeOptions {
    OptimizeOptions {
        constant_folding: false,
        dead_code: false,
        unreachable_functions: false,
        tail_recursion: false,
    }
}

/// The TRE-off baseline recurses natively (no trampoline), and debug-build
/// interpreter frames are large, so deep native recursion can exceed the default
/// 2 MiB test-thread stack. Run PC comparisons on a generous stack — this is a
/// harness concern, not a product one (TRE-on uses constant stack regardless).
fn big_stack<T: Send + 'static>(f: impl FnOnce() -> T + Send + 'static) -> T {
    std::thread::Builder::new()
        .stack_size(64 * 1024 * 1024)
        .spawn(f)
        .expect("spawn big-stack thread")
        .join()
        .expect("big-stack thread panicked")
}

fn assert_equivalent(source: &str) {
    let source = source.to_owned();
    big_stack(move || {
        let a = run_named_with_options(&source, "<tre>", &tre_on());
        let b = run_named_with_options(&source, "<tre>", &tre_off());
        assert_eq!(a.stdout, b.stdout, "stdout differs for:\n{source}");
        assert_eq!(a.alerts, b.alerts, "alerts differ for:\n{source}");
        assert_eq!(a.events, b.events, "events differ for:\n{source}");
        assert_eq!(a.error, b.error, "error differs for:\n{source}");
    });
}

fn output(source: &str) -> RunOutput {
    let source = source.to_owned();
    big_stack(move || run_named_with_options(&source, "<tre>", &tre_on()))
}

/// Index of the first user function (entry is index 0).
const SUM: usize = 1;

const SUM_SRC: &str = "FUNC sum($n:INT,$acc:INT):INT\n\
IF $n <= 0\nRETURN $acc\nENDIF\n\
RETURN sum($n - 1, $acc + $n)\nENDFUNC\n\
$r = sum(5, 0)\nWAIT $r\n";

#[test]
fn self_tail_call_lowers_to_jump_not_call() {
    let img = compile_mcu_with_options(SUM_SRC, &tre_on()).expect("mcu tre on");
    let code = &img.funcs[SUM].code;
    assert!(
        code.iter().any(|op| matches!(op, Op::Jump { t: 0 })),
        "TRE must jump back to the function entry, got {code:?}"
    );
    assert!(
        !code
            .iter()
            .any(|op| matches!(op, Op::Call { func, .. } if *func as usize == SUM)),
        "TRE must remove the self Call, got {code:?}"
    );
}

#[test]
fn without_tre_the_self_call_remains() {
    let img = compile_mcu_with_options(SUM_SRC, &tre_off()).expect("mcu tre off");
    let code = &img.funcs[SUM].code;
    assert!(
        code.iter()
            .any(|op| matches!(op, Op::Call { func, .. } if *func as usize == SUM)),
        "without TRE the self Call must remain, got {code:?}"
    );
    assert!(
        !code.iter().any(|op| matches!(op, Op::Jump { t: 0 })),
        "without TRE there must be no entry jump, got {code:?}"
    );
}

#[test]
fn non_tail_self_call_is_not_eliminated() {
    // `RETURN $n * fact($n-1)`: the Call is wrapped in a Binary, so it is not in
    // tail position — TRE must leave it a real Call even when enabled.
    let src = "FUNC fact($n:INT):INT\nIF $n <= 1\nRETURN 1\nENDIF\n\
RETURN $n * fact($n - 1)\nENDFUNC\n$r = fact(5)\nWAIT $r\n";
    let img = compile_mcu_with_options(src, &tre_on()).expect("mcu");
    let code = &img.funcs[SUM].code;
    assert!(
        code.iter()
            .any(|op| matches!(op, Op::Call { func, .. } if *func as usize == SUM)),
        "non-tail self call must stay a Call, got {code:?}"
    );
    assert_equivalent(src);
    assert_eq!(output(src).events, vec!["WAIT 120"]);
}

#[test]
fn mutual_recursion_is_not_eliminated() {
    // even/odd call *each other* in tail position: neither is a self call, so
    // both keep their Call (TRE only handles direct self recursion).
    let src = "FUNC even($n:INT):INT\nIF $n == 0\nRETURN 1\nENDIF\n\
RETURN odd($n - 1)\nENDFUNC\n\
FUNC odd($n:INT):INT\nIF $n == 0\nRETURN 0\nENDIF\n\
RETURN even($n - 1)\nENDFUNC\n$r = even(4)\nWAIT $r\n";
    let img = compile_mcu_with_options(src, &tre_on()).expect("mcu");
    // funcs[1]=even calls odd(2); funcs[2]=odd calls even(1).
    assert!(
        img.funcs[1]
            .code
            .iter()
            .any(|op| matches!(op, Op::Call { func: 2, .. })),
        "even must still Call odd, got {:?}",
        img.funcs[1].code
    );
    assert!(
        img.funcs[2]
            .code
            .iter()
            .any(|op| matches!(op, Op::Call { func: 1, .. })),
        "odd must still Call even, got {:?}",
        img.funcs[2].code
    );
    assert_equivalent(src);
    assert_eq!(output(src).events, vec!["WAIT 1"]);
}

#[test]
fn equivalence_across_well_formed_tail_recursion() {
    // Depth stays far below 1024, so TRE on/off must be bit-identical. Includes
    // an accumulator that reads a local assigned before use (frame-reuse safe).
    let scripts = [
        SUM_SRC,
        "FUNC sum($n:INT,$acc:INT):INT\nIF $n <= 0\nRETURN $acc\nENDIF\n\
RETURN sum($n - 1, $acc + $n)\nENDFUNC\n$r = sum(100, 0)\nWAIT $r\n",
        "FUNC cnt($n:INT):INT\nIF $n <= 0\nRETURN 0\nENDIF\n\
RETURN cnt($n - 1)\nENDFUNC\n$r = cnt(50)\nWAIT $r\n",
        // local $step assigned before the tail call; carries over between frames.
        "FUNC acc($n:INT,$s:INT):INT\n$step = 2\nIF $n <= 0\nRETURN $s\nENDIF\n\
RETURN acc($n - 1, $s + $step)\nENDFUNC\n$r = acc(10, 0)\nWAIT $r\n",
    ];
    for s in scripts {
        assert_equivalent(s);
    }
    assert_eq!(output(SUM_SRC).events, vec!["WAIT 15"]);
}

#[test]
fn deep_tail_recursion_no_longer_hits_the_depth_cap() {
    // 5000 > MAX_CALL_DEPTH (1024). With TRE the PC trampoline reuses one frame,
    // so it succeeds; without TRE it errors at the cap. This is the documented
    // semantic change — equivalence is only claimed for depth < 1024.
    let src = "FUNC cnt($n:INT):INT\nIF $n <= 0\nRETURN 0\nENDIF\n\
RETURN cnt($n - 1)\nENDFUNC\n$r = cnt(5000)\nWAIT $r\n";
    let on = big_stack(|| run_named_with_options(src, "<deep>", &tre_on()));
    assert_eq!(
        on.error, None,
        "TRE must let deep tail recursion run: {:?}",
        on.error
    );
    assert_eq!(on.events, vec!["WAIT 0"]);

    let off = big_stack(|| run_named_with_options(src, "<deep>", &tre_off()));
    assert!(off.error.is_some(), "without TRE the depth cap must fire");
    assert!(
        off.error.as_deref().unwrap().contains("1024"),
        "expected the depth-cap error, got {:?}",
        off.error
    );
}

#[test]
fn self_tail_call_arity_mismatch_errors() {
    // The trampoline re-checks arity on each rebound iteration: a 1-arg self
    // tail call into a 2-param function must error, not silently mis-bind.
    let src = "FUNC sum($n:INT,$acc:INT):INT\nIF $n <= 0\nRETURN $acc\nENDIF\n\
RETURN sum($n - 1)\nENDFUNC\n$r = sum(5, 0)\nWAIT $r\n";
    let on = run_named_with_options(src, "<arity>", &tre_on());
    assert!(on.error.is_some(), "wrong-arity self tail call must error");
    assert!(
        on.error.as_deref().unwrap().contains("argument"),
        "expected an arity error, got {:?}",
        on.error
    );
    assert_equivalent(src);
}

#[test]
fn vmn_cvm_matches_pc_on_tail_recursion() {
    // The VMN1 emitter must produce the same events as the PC trampoline,
    // including a recursion deeper than the old PC cap.
    let work = std::env::temp_dir().join(format!("vmn-cvm-tre-{}", std::process::id()));
    std::fs::create_dir_all(&work).unwrap();
    let scripts = [
        (SUM_SRC, "WAIT 15"),
        (
            "FUNC sum($n:INT,$acc:INT):INT\nIF $n <= 0\nRETURN $acc\nENDIF\n\
RETURN sum($n - 1, $acc + $n)\nENDFUNC\n$r = sum(100, 0)\nWAIT $r\n",
            "WAIT 5050",
        ),
        (
            "FUNC cnt($n:INT):INT\nIF $n <= 0\nRETURN 0\nENDIF\n\
RETURN cnt($n - 1)\nENDFUNC\n$r = cnt(500)\nWAIT $r\n",
            "WAIT 0",
        ),
    ];
    for (src, expected) in scripts {
        let pc = easycon_ecs_run::run(src);
        assert_eq!(pc.error, None, "PC error: {:?}", pc.error);
        assert_eq!(pc.events, vec![expected]);
        let vmn = common::run_vmn(src, &work, "tre");
        assert!(vmn.stdout.is_empty(), "VMN1 must elide PRINT");
        assert_eq!(
            pc.events, vmn.events,
            "events divergence (VMN vs PC) for:\n{src}"
        );
    }
    // Note: VMN1 has no TCO trampoline; recursion depth is bounded by the
    // u16 `stack_bytes` budget (unlike PC's constant-stack trampoline).
    let _ = std::fs::remove_dir_all(&work);
}
