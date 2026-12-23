//! Phase-1 constant-folding tests: targeted fold assertions plus the opt-on/off
//! `RunOutput` equivalence harness (the AST analog of .NET's `ValidateSsa`).
//! Every script must produce identical stdout/alerts/events/error whether or not
//! folding runs — folding is only allowed to remove work, never change meaning.

use easycon_ecs::{ExprKind, Literal, StmtKind, parse};
use easycon_ecs_run::{
    OptimizeOptions, RunOutput, compile_mcu_with_options, optimize_unit, run_named_with_options,
};

fn on() -> OptimizeOptions {
    OptimizeOptions {
        constant_folding: true,
        dead_code: true,
        unreachable_functions: true,
        tail_recursion: false,
    }
}

fn off() -> OptimizeOptions {
    OptimizeOptions {
        constant_folding: false,
        dead_code: false,
        unreachable_functions: false,
        tail_recursion: false,
    }
}

fn assert_equivalent(source: &str) {
    let a = run_named_with_options(source, "<equiv>", &on());
    let b = run_named_with_options(source, "<equiv>", &off());
    assert_eq!(a.stdout, b.stdout, "stdout differs for:\n{source}");
    assert_eq!(a.alerts, b.alerts, "alerts differ for:\n{source}");
    assert_eq!(a.events, b.events, "events differ for:\n{source}");
    assert_eq!(a.error, b.error, "error differs for:\n{source}");
}

fn output(source: &str) -> RunOutput {
    run_named_with_options(source, "<t>", &on())
}

#[test]
fn folds_literal_arithmetic_to_a_single_literal() {
    let parsed = parse("_A = 2\n$x = _A + 3 * 4\n");
    let folded = optimize_unit(&parsed.unit, &on());
    // second statement is the assignment; its value must collapse to 14.
    let assign = &folded.statements[1];
    match &assign.kind {
        StmtKind::Assign { value, .. } => {
            assert!(
                matches!(value.kind, ExprKind::Literal(Literal::Int(14))),
                "expected Literal(14), got {:?}",
                value.kind
            );
        }
        other => panic!("expected Assign, got {other:?}"),
    }
}

#[test]
fn division_by_zero_is_not_folded_away() {
    let parsed = parse("$x = 1 / 0\n");
    let folded = optimize_unit(&parsed.unit, &on());
    match &folded.statements[0].kind {
        StmtKind::Assign { value, .. } => {
            assert!(
                matches!(value.kind, ExprKind::Binary { .. }),
                "1/0 must stay a runtime error, got {:?}",
                value.kind
            );
        }
        other => panic!("expected Assign, got {other:?}"),
    }
    // and the runtime error still fires identically with folding on/off.
    assert_equivalent("$x = 1 / 0\nPRINT $x\n");
    assert!(output("$x = 1 / 0\n").error.is_some());
}

#[test]
fn short_circuit_error_is_preserved() {
    // `false and (1/0)` must not error: the right operand is never evaluated.
    assert_equivalent("$x = false and (1 / 0)\nPRINT $x\n");
    let out = output("$x = false and (1 / 0)\nPRINT $x\n");
    assert!(out.error.is_none());
    assert_eq!(out.stdout, vec!["false".to_string()]);
}

#[test]
fn constant_used_before_declaration_still_errors() {
    // Folding must not inline a constant into a use that precedes its declaration.
    assert_equivalent("$x = _LATE\n_LATE = 5\nPRINT $x\n");
    assert!(output("$x = _LATE\n_LATE = 5\nPRINT $x\n").error.is_some());
}

#[test]
fn function_body_constant_is_not_inlined_across_call_order() {
    // f() reads _B before _B is declared at top level: must error on both paths.
    let src = "FUNC f() : INT\nRETURN _B\nENDFUNC\n$x = f()\n_B = 5\nPRINT $x\n";
    assert_equivalent(src);
    assert!(output(src).error.is_some());
}

#[test]
fn equivalence_across_representative_scripts() {
    let scripts = [
        "$x = (2 + 3) * 4\nPRINT $x\n",
        "_A = 10\n_B = _A + 5\nPRINT _B\n",
        "IF 3 > 2\nPRINT \"yes\"\nELSE\nPRINT \"no\"\nENDIF\n",
        "PRINT 1.5 + 2.5\n",
        "PRINT \"a\" & \"b\"\n",
        "$a = [1, 2, 3]\nPRINT $a\n",
        "$s = 0\nFOR $i = 1 TO 5\n$s += $i * 2\nNEXT\nPRINT $s\n",
        "_N = 3\n$x = _N * _N + 1\nPRINT $x\n",
        "PRINT not true\n",
        "PRINT 7 % 3\n",
        "PRINT 1 in [1, 2, 3]\n",
        "$x = 2\nWHILE $x < 10\n$x += 3\nEND\nPRINT $x\n",
    ];
    for s in scripts {
        assert_equivalent(s);
    }
}

#[test]
fn folding_shrinks_the_mcu_image() {
    let src = "$x = (2 + 3) * 4\nPRINT $x\n";
    // PRINT is PC-only; use a pure-MCU script for the image comparison.
    let mcu_src = "_A = 2\n$x = (_A + 3) * 4\n";
    let folded = compile_mcu_with_options(mcu_src, &on()).expect("mcu on");
    let plain = compile_mcu_with_options(mcu_src, &off()).expect("mcu off");
    let folded_bytes = easycon_ecs_run::encode(&folded);
    let plain_bytes = easycon_ecs_run::encode(&plain);
    assert!(
        folded_bytes.len() <= plain_bytes.len(),
        "folding should not grow the image: {} vs {}",
        folded_bytes.len(),
        plain_bytes.len()
    );
    let _ = src;
}
