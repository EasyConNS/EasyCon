//! Phase-2 dead-code / unreachable-function tests: structural assertions on the
//! optimized AST plus the opt-on/off `RunOutput` equivalence harness. DCE may
//! only remove provably-never-executed code; every script must produce identical
//! stdout/alerts/events/error with the pipeline on vs off.

use easycon_ecs::{StmtKind, parse};
use easycon_ecs_run::{
    OptimizeOptions, compile_mcu_with_options, encode, optimize_unit, run_named_with_options,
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

/// Dead-code elimination in isolation (no folding, no function pruning), so
/// structural assertions about hoisting/truncation are not confounded.
fn dce_only() -> OptimizeOptions {
    OptimizeOptions {
        constant_folding: false,
        dead_code: true,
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

fn func_names(unit: &easycon_ecs::Unit) -> Vec<String> {
    unit.statements
        .iter()
        .filter_map(|s| match &s.kind {
            StmtKind::Func { name, .. } => Some(name.clone()),
            _ => None,
        })
        .collect()
}

#[test]
fn constant_true_if_splices_body_and_drops_else() {
    let src = "IF true\nPRINT \"yes\"\nELSE\nPRINT \"no\"\nENDIF\n";
    let u = optimize_unit(&parse(src).unit, &on());
    assert_eq!(
        u.statements.len(),
        1,
        "IF true should splice to one statement"
    );
    assert!(matches!(u.statements[0].kind, StmtKind::Call { .. }));
    assert_equivalent(src);
}

#[test]
fn constant_false_if_splices_else() {
    let src = "IF false\nPRINT \"no\"\nELSE\nPRINT \"yes\"\nENDIF\n";
    let u = optimize_unit(&parse(src).unit, &on());
    assert_eq!(u.statements.len(), 1);
    assert!(matches!(u.statements[0].kind, StmtKind::Call { .. }));
    assert_equivalent(src);
}

#[test]
fn elif_chain_with_constant_conditions() {
    // first branch false (dropped), second true (spliced), else dead.
    let src = "IF false\nPRINT \"a\"\nELIF true\nPRINT \"b\"\nELSE\nPRINT \"c\"\nENDIF\n";
    let u = optimize_unit(&parse(src).unit, &on());
    assert_eq!(u.statements.len(), 1);
    assert_equivalent(src);
}

#[test]
fn while_false_is_dropped() {
    let src = "WHILE false\nPRINT \"x\"\nEND\nPRINT \"done\"\n";
    let u = optimize_unit(&parse(src).unit, &on());
    assert_eq!(u.statements.len(), 1);
    assert!(matches!(u.statements[0].kind, StmtKind::Call { .. }));
    assert_equivalent(src);
}

#[test]
fn for_zero_count_is_dropped() {
    let src = "FOR 0\nPRINT \"x\"\nNEXT\nPRINT \"done\"\n";
    let u = optimize_unit(&parse(src).unit, &on());
    assert_eq!(u.statements.len(), 1);
    assert_equivalent(src);
}

#[test]
fn for_range_zero_iterations_is_kept() {
    // A zero-iteration FOR Range still initializes its loop variable to `lo`;
    // dropping it would make the later read undefined. It must be preserved.
    let src = "FOR $i = 5 TO 3\nPRINT $i\nNEXT\nPRINT $i\n";
    let u = optimize_unit(&parse(src).unit, &on());
    assert!(
        u.statements
            .iter()
            .any(|s| matches!(s.kind, StmtKind::For { .. })),
        "zero-iteration FOR Range must survive (variable init)"
    );
    assert_equivalent(src);
    let out = run_named_with_options(src, "<t>", &on());
    assert_eq!(out.stdout, vec!["5".to_string()]);
}

#[test]
fn post_return_truncation_keeps_hoisted_functions() {
    let src = "FUNC g() : INT\nRETURN 1\nENDFUNC\nRETURN\nPRINT \"dead\"\nFUNC h() : INT\nRETURN 2\nENDFUNC\n";
    let u = optimize_unit(&parse(src).unit, &dce_only());
    // PRINT "dead" is unreachable and removed; both hoisted functions survive.
    assert!(
        !u.statements
            .iter()
            .any(|s| matches!(s.kind, StmtKind::Call { .. })),
        "unreachable PRINT must be truncated"
    );
    let mut names = func_names(&u);
    names.sort();
    assert_eq!(names, vec!["g".to_string(), "h".to_string()]);
    assert_equivalent(src);
}

#[test]
fn unreachable_function_is_eliminated() {
    let src = "FUNC used() : INT\nRETURN 1\nENDFUNC\nFUNC unused() : INT\nRETURN 2\nENDFUNC\n$x = used()\nPRINT $x\n";
    let u = optimize_unit(&parse(src).unit, &on());
    assert_eq!(func_names(&u), vec!["used".to_string()]);
    assert_equivalent(src);
}

#[test]
fn transitively_reachable_functions_are_kept() {
    let src = "FUNC f() : INT\nRETURN 5\nENDFUNC\nFUNC g() : INT\nRETURN f() + 1\nENDFUNC\nFUNC dead() : INT\nRETURN 9\nENDFUNC\n$x = g()\nPRINT $x\n";
    let u = optimize_unit(&parse(src).unit, &on());
    let mut names = func_names(&u);
    names.sort();
    assert_eq!(names, vec!["f".to_string(), "g".to_string()]);
    assert_equivalent(src);
}

#[test]
fn side_effecting_condition_is_not_eliminated() {
    // The IF condition is a call (never a literal), so DCE must keep the IF and
    // the callee; the side effect ("side") must still be printed.
    let src =
        "FUNC f() : BOOL\nPRINT \"side\"\nRETURN true\nENDFUNC\nIF f()\nPRINT \"taken\"\nENDIF\n";
    let u = optimize_unit(&parse(src).unit, &on());
    assert!(
        u.statements
            .iter()
            .any(|s| matches!(s.kind, StmtKind::If { .. }))
    );
    assert_eq!(func_names(&u), vec!["f".to_string()]);
    assert_equivalent(src);
    let out = run_named_with_options(src, "<t>", &on());
    assert_eq!(out.stdout, vec!["side".to_string(), "taken".to_string()]);
}

#[test]
fn equivalence_across_dce_heavy_scripts() {
    let scripts = [
        "IF 2 > 1\nPRINT \"a\"\nELSE\nPRINT \"b\"\nENDIF\n",
        "IF false\nPRINT \"a\"\nELIF true\nPRINT \"b\"\nELSE\nPRINT \"c\"\nENDIF\n",
        "WHILE false\nPRINT \"loop\"\nEND\nPRINT \"after\"\n",
        "FOR 0\nPRINT \"x\"\nNEXT\nPRINT \"y\"\n",
        "FOR 3\nPRINT \"x\"\nNEXT\n",
        "$x = 0\nWHILE $x < 3\n$x += 1\nEND\nPRINT $x\n",
        "FUNC f() : INT\nRETURN 5\nENDFUNC\nFUNC g() : INT\nRETURN f() + 1\nENDFUNC\n$x = g()\nPRINT $x\n",
        "FUNC dead() : INT\nRETURN 9\nENDFUNC\nPRINT \"hi\"\n",
        "RETURN\nPRINT \"unreachable\"\n",
        "IF true\nIF false\nPRINT \"a\"\nELSE\nPRINT \"b\"\nENDIF\nENDIF\n",
        "FOR $i = 5 TO 3\nPRINT $i\nNEXT\nPRINT \"after\"\n",
        "_F = false\nIF _F\nPRINT \"a\"\nELSE\nPRINT \"b\"\nENDIF\n",
        "$n = 0\nFOR $n\nPRINT \"never\"\nNEXT\nPRINT \"done\"\n",
    ];
    for s in scripts {
        assert_equivalent(s);
    }
}

#[test]
fn unreachable_function_shrinks_the_mcu_image() {
    let src = "FUNC used() : INT\nRETURN 1\nENDFUNC\nFUNC unused() : INT\nRETURN 2\nENDFUNC\n$x = used()\n";
    let opt = compile_mcu_with_options(src, &on()).expect("mcu on");
    let plain = compile_mcu_with_options(src, &off()).expect("mcu off");
    let opt_bytes = encode(&opt);
    let plain_bytes = encode(&plain);
    assert!(
        opt_bytes.len() < plain_bytes.len(),
        "removing an unreachable function should shrink the image: {} vs {}",
        opt_bytes.len(),
        plain_bytes.len()
    );
}
