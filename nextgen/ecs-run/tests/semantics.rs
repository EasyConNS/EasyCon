//! Parity-critical semantics that the corpus subset does not fully exercise.
//! These lock behavior future milestones must not "helpfully fix" (see the
//! dotnet_parity discipline in easycon-ecs).

use easycon_ecs_run::run;

#[test]
fn print_is_raw_line_not_a_call() {
    // `PRINT fact(10)` prints the literal text; PRINT scans the line raw and
    // only interpolates $variables / _constants, it does not evaluate calls.
    let out = run("PRINT fact(10)");
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["fact(10)"]);
}

#[test]
fn print_interpolates_and_concatenates() {
    let out = run("$n = 3\nPRINT 共 & $n");
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["共3"]);
}

#[test]
fn stick_cardinal_directions() {
    // Port of NSKeys.GetXYFromDegree; corpus only exercises LEFT.
    for (dir, x, y) in [
        ("UP", 128, 0),
        ("DOWN", 128, 255),
        ("LEFT", 0, 128),
        ("RIGHT", 255, 128),
    ] {
        let out = run(&format!("LS {dir}"));
        assert_eq!(out.error, None, "{dir}");
        assert_eq!(out.events, vec![format!("STICK 0 {x} {y}")], "{dir}");
    }
}

#[test]
fn for_range_is_inclusive_step_one() {
    let out = run("FOR $i = 1 TO 3\nPRINT $i\nNEXT");
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["1", "2", "3"]);
}

#[test]
fn unsupported_construct_fails_loudly() {
    // Imports are a later milestone (M3); must error, not silently skip/mis-run.
    let out = run("IMPORT \"other.ecs\"");
    assert!(
        out.error.is_some(),
        "expected a loud limitation error for IMPORT"
    );
}

#[test]
fn amiibo_out_of_range_is_silent() {
    // Slots 0-19 emit; 25 is silently dropped by the host (S contract).
    let out = run("AMIIBO 0\nAMIIBO 19\nAMIIBO 25\nAMIIBO 7");
    assert_eq!(out.error, None);
    assert_eq!(
        out.events,
        vec!["AMIIBO 0", "AMIIBO 19", "AMIIBO 7"],
        "out-of-range slot must not emit"
    );
}

#[test]
fn print_of_builtin_call_is_literal() {
    // PRINT scans the line raw; LEN($a) is not evaluated.
    let out = run("$a = [1, 2, 3]\nPRINT LEN($a)");
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["LEN($a)"]);
}

#[test]
fn array_index_out_of_bounds_errors() {
    let out = run("$a = [1, 2, 3]\n$x = $a[5]");
    assert!(out.error.is_some(), "OOB index must fail loudly");
}

#[test]
fn slice_end_is_exclusive_and_oob_errors() {
    // PRINT only interpolates plain $vars, so read elements into temps first.
    let out = run("$a = [10, 20, 30]\n$b = $a[0:2]\n$x = $b[0]\n$y = $b[1]\nPRINT $x & \",\" & $y");
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["10,20"]);

    let bad = run("$a = [1, 2, 3]\n$b = $a[0:9]");
    assert!(bad.error.is_some(), "OOB slice end must fail loudly");
}

#[test]
fn string_in_and_array_membership() {
    let out = run("$s = \"hello\"\nIF \"ell\" in $s\nPRINT \"y\"\nENDIF");
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["y"]);

    let arr = run("$a = [1, 2, 3]\nIF 2 in $a\nPRINT \"m\"\nENDIF");
    assert_eq!(arr.error, None);
    assert_eq!(arr.stdout, vec!["m"]);
}

#[test]
fn recursive_function_and_global_read() {
    // fact reads no globals but recurses; fib-style depth is guarded separately.
    let out = run(
        "FUNC fact($n:INT):INT\nIF $n <= 1\nRETURN 1\nENDIF\nRETURN $n * fact($n - 1)\nENDFUNC\nPRINT fact(5)",
    );
    assert_eq!(out.error, None);
    // PRINT fact(5) is a raw line (literal), so compute into a var to see the value.
    assert_eq!(out.stdout, vec!["fact(5)"]);
    let val = run(
        "FUNC fact($n:INT):INT\nIF $n <= 1\nRETURN 1\nENDIF\nRETURN $n * fact($n - 1)\nENDFUNC\n$f = fact(5)\nPRINT $f",
    );
    assert_eq!(val.stdout, vec!["120"]);
}

#[test]
fn struct_display_and_nested_field_write() {
    let out = run(
        "STRUCT Item\n$v:INT\nEND\nSTRUCT Box\n$it:Item\n$n:INT\nEND\n$b = Box{}\n$b.it.v = 41\n$b.n = 9\n$v = $b.it.v\n$n = $b.n\nPRINT $v & \",\" & $n\nPRINT $b",
    );
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["41,9", "struct:Box"]);
}

#[test]
fn double_format_and_float_arithmetic() {
    let out = run(
        "$d = 2.5\n$t = $d * 2.0\nPRINT $t\n$s = 0.0\nFOR $i = 1 TO 2\n$s += 1.5\nNEXT\nPRINT $s",
    );
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["5", "3"]);
}

#[test]
fn assignment_to_existing_global_writes_global() {
    // .NET BindVariableDeclaration reuses a looked-up symbol (parent chain), so
    // assigning to an existing global inside a function writes the global.
    let out = run("$x = 1\nFUNC f()\n$x = 99\nRETURN $x\nENDFUNC\n$r = f()\nPRINT $r & \",\" & $x");
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["99,99"]);
}

#[test]
fn new_function_local_does_not_leak() {
    // A brand-new name inside a function is local; it is not visible outside.
    let out = run("FUNC f()\n$local = 5\nRETURN $local\nENDFUNC\n$r = f()\nPRINT $r");
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["5"]);
    let leak = run("FUNC f()\n$local = 5\nRETURN $local\nENDFUNC\n$r = f()\nPRINT $local");
    assert!(
        leak.error.is_some(),
        "function-local must not be visible outside"
    );
}

#[test]
fn recursive_same_named_locals_are_frame_private() {
    // Regression: the callee used to share the caller's live scope chain
    // (dynamic scoping), so `$avail = 3` in the callee overwrote the caller's
    // loop state and recursive bitwise nqueens lost branches (PC=2, C VM=4).
    // .NET binds function bodies lexically; the C VM has per-frame registers.
    let out = run("$c = 0\n\
         FUNC solve($row, $columns, $diag1, $diag2): INT\n\
         IF $row == 2\n\
         $c += 1\n\
         RETURN 0\n\
         ENDIF\n\
         $avail = 3\n\
         WHILE $avail > 0\n\
         $neg = 0 - $avail\n\
         $pos = $avail & $neg\n\
         $d = solve($row + 1, $columns | $pos, ($diag1 | $pos) << 1, ($diag2 | $pos) >> 1)\n\
         $avail = $avail & ($avail - 1)\n\
         END\n\
         RETURN 0\n\
         ENDFUNC\n\
         $d = solve(0, 0, 0, 0)\n\
         PRINT $c");
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["4"]);
}

#[test]
fn callee_cannot_read_caller_locals() {
    // .NET BindVarExpression reports VariableNotFound for names outside the
    // lexical chain: a caller-only local is undefined inside the callee.
    let out = run("FUNC g(): INT\n\
         RETURN $only_in_caller\n\
         ENDFUNC\n\
         FUNC f(): INT\n\
         $only_in_caller = 7\n\
         RETURN g()\n\
         ENDFUNC\n\
         $r = f()\n\
         PRINT $r");
    assert!(
        out.error.is_some(),
        "caller locals must not be visible to the callee"
    );
}

#[test]
fn append_returns_new_array_without_mutating() {
    let out = run(
        "$a = [1, 2]\n$b = APPEND($a, 3)\n$la = LEN($a)\n$lb = LEN($b)\nPRINT $la & \",\" & $lb",
    );
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["2,3"]);
}

#[test]
fn return_from_inside_loop_exits_function() {
    let out = run(
        "FUNC first():INT\nFOR $i = 1 TO 10\nIF $i == 3\nRETURN $i\nENDIF\nNEXT\nRETURN 0\nENDFUNC\nPRINT first()",
    );
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["first()"]);
    let val = run(
        "FUNC first():INT\nFOR $i = 1 TO 10\nIF $i == 3\nRETURN $i\nENDIF\nNEXT\nRETURN 0\nENDFUNC\n$r = first()\nPRINT $r",
    );
    assert_eq!(val.stdout, vec!["3"]);
}

#[test]
fn array_display_uses_comma_space() {
    let out = run("$a = [1.5, 2.5]\nPRINT $a");
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["[1.5, 2.5]"]);
}
