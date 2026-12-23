//! Statement, block and expression parsing.

mod common;

use common::{error_codes, parse_err, parse_ok};
use easycon_ecs::{
    ArrayShape, AssignOp, BinaryOp, Callee, ExprKind, FieldType, ForSpec, KeyDirection, Literal,
    Stmt, StmtKind, SyntaxOptions, TokenKind, codes, parse,
};

/// Parses a single statement and returns it.
fn one(code: &str) -> Stmt {
    let result = parse_ok(code);
    assert_eq!(
        result.unit.statements.len(),
        1,
        "expected one statement for {code:?}, got {:?}",
        result.unit.statements
    );
    result.unit.statements.into_iter().next().unwrap()
}

#[test]
fn empty_input_has_no_statements() {
    assert!(parse("").unit.statements.is_empty());
}

#[test]
fn blank_lines_become_empty_statements() {
    let result = parse_ok("$a = 1\n\n\n$b = 2");
    assert_eq!(result.unit.statements.len(), 4);
    assert!(matches!(result.unit.statements[1].kind, StmtKind::Empty));
    assert!(matches!(result.unit.statements[2].kind, StmtKind::Empty));
}

#[test]
fn trailing_newline_does_not_add_a_statement() {
    assert_eq!(parse_ok("$a = 1\n").unit.statements.len(), 1);
}

#[test]
fn comment_only_lines_keep_their_text() {
    let statement = one("   # 说明");
    assert!(matches!(statement.kind, StmtKind::Empty));
    assert_eq!(statement.comment.as_deref(), Some("# 说明"));
}

#[test]
fn trailing_comments_attach_to_statements() {
    let statement = one("$a = 1 # set a");
    assert_eq!(statement.comment.as_deref(), Some("# set a"));
    assert!(matches!(statement.kind, StmtKind::Assign { .. }));
}

#[test]
fn block_headers_keep_their_comment() {
    let result = parse_ok("IF 1 # loop\nENDIF");
    let StmtKind::If { branches, .. } = &result.unit.statements[0].kind else {
        panic!("expected an IF");
    };
    assert!(matches!(
        branches[0].condition.kind,
        ExprKind::Literal(Literal::Int(1))
    ));
    assert_eq!(result.unit.statements[0].comment.as_deref(), Some("# loop"));
}

#[test]
fn assignments_cover_every_operator() {
    let cases = [
        ("$a += 1", AssignOp::Add),
        ("$a -= 1", AssignOp::Sub),
        ("$a *= 1", AssignOp::Mul),
        ("$a /= 1", AssignOp::Div),
        ("$a \\= 1", AssignOp::IntDiv),
        ("$a %= 1", AssignOp::Rem),
        ("$a &= 1", AssignOp::BitAnd),
        ("$a |= 1", AssignOp::BitOr),
        ("$a ^= 1", AssignOp::Xor),
        ("$a <<= 1", AssignOp::Shl),
        ("$a >>= 1", AssignOp::Shr),
    ];
    for (code, expected) in cases {
        let StmtKind::Assign { op, .. } = one(code).kind else {
            panic!("expected an assignment for {code}");
        };
        assert_eq!(op, expected, "{code}");
    }
}

#[test]
fn discard_assignment_targets_the_underscore() {
    let StmtKind::Assign { target, value, .. } = one("_ = f()").kind else {
        panic!("expected an assignment");
    };
    assert!(matches!(target.kind, ExprKind::Discard));
    assert!(matches!(value.kind, ExprKind::Call { .. }));
}

#[test]
fn constant_declarations_have_no_sigil() {
    let StmtKind::ConstDecl { name, value } = one("_MAX = 100").kind else {
        panic!("expected a constant declaration");
    };
    assert_eq!(name, "MAX");
    assert!(matches!(value.kind, ExprKind::Literal(Literal::Int(100))));
}

#[test]
fn imports_may_carry_an_alias() {
    let StmtKind::Import { path, alias } = one("IMPORT \"lib/math.ecs\" AS MATH").kind else {
        panic!("expected an import");
    };
    assert_eq!(path, "lib/math.ecs");
    assert_eq!(alias.as_deref(), Some("MATH"));
}

#[test]
fn imports_must_precede_other_statements() {
    assert_eq!(
        error_codes("PRINT $a\nIMPORT \"a.ecs\""),
        [codes::BAD_STRUCTURE]
    );
    assert!(
        parse("IMPORT \"a.ecs\"\nIMPORT \"b.ecs\"")
            .diagnostics
            .is_empty()
    );
    // Blank lines and comments do not count as prior statements.
    assert!(parse("# header\n\nIMPORT \"a.ecs\"").diagnostics.is_empty());
}

#[test]
fn structs_keep_only_field_declarations() {
    let StmtKind::StructDecl { name, fields } =
        one("STRUCT Player\n$hp:INT\n$name:STRING[3]\n$items:INT[4]\nPRINT 1\nEND").kind
    else {
        panic!("expected a struct");
    };
    assert_eq!(name, "Player");
    assert_eq!(fields.len(), 3);
    assert_eq!(fields[0].name, "hp");
    assert_eq!(
        fields[0].field_type,
        FieldType {
            name: "INT".into(),
            shape: ArrayShape::None
        }
    );
    assert_eq!(
        fields[1].field_type,
        FieldType {
            name: "STRING".into(),
            shape: ArrayShape::Fixed("3".into())
        }
    );
    assert_eq!(
        fields[2].field_type,
        FieldType {
            name: "INT".into(),
            shape: ArrayShape::Fixed("4".into())
        }
    );
}

#[test]
fn dynamic_array_fields_are_rejected() {
    assert_eq!(
        error_codes("STRUCT S\n$f:INT[]\nEND"),
        [codes::UNEXPECTED_TOKEN]
    );
}

#[test]
fn if_chains_become_branches() {
    let statement = one("IF $a == 1\nPRINT 1\nELIF $a == 2\nPRINT 2\nELSE\nPRINT 3\nENDIF");
    let StmtKind::If {
        branches,
        else_body,
    } = statement.kind
    else {
        panic!("expected an IF");
    };
    assert_eq!(branches.len(), 2);
    assert_eq!(branches[0].body.len(), 1);
    assert_eq!(branches[1].body.len(), 1);
    assert_eq!(else_body.expect("else body").len(), 1);
}

#[test]
fn if_without_else_has_no_else_body() {
    let StmtKind::If {
        branches,
        else_body,
    } = one("IF 1\nENDIF").kind
    else {
        panic!("expected an IF");
    };
    assert_eq!(branches.len(), 1);
    assert!(branches[0].body.is_empty());
    assert!(else_body.is_none());
}

#[test]
fn else_and_elif_must_match_a_single_if() {
    assert_eq!(error_codes("ELSE"), [codes::BAD_STRUCTURE]);
    assert_eq!(error_codes("ELIF 1"), [codes::BAD_STRUCTURE]);
    assert_eq!(
        error_codes("IF 1\nELSE\nELSE\nENDIF"),
        [codes::BAD_STRUCTURE]
    );
    assert_eq!(
        error_codes("IF 1\nELSE\nELIF 2\nENDIF"),
        [codes::BAD_STRUCTURE]
    );
    assert_eq!(error_codes("WHILE 1\nELSE\nEND"), [codes::BAD_STRUCTURE]);
}

#[test]
fn while_and_until_own_their_bodies() {
    let StmtKind::While { condition, body } = one("WHILE $i < 3\nBREAK\nEND").kind else {
        panic!("expected a WHILE");
    };
    assert!(matches!(condition.kind, ExprKind::Binary { .. }));
    assert_eq!(body.len(), 1);

    let StmtKind::Until { condition, body } = one("UNTIL $i >= 3\nEND").kind else {
        panic!("expected an UNTIL");
    };
    assert!(matches!(condition.kind, ExprKind::Binary { .. }));
    assert!(body.is_empty());
}

#[test]
fn for_loops_have_three_forms() {
    let StmtKind::For { spec, .. } = one("FOR\nNEXT").kind else {
        panic!("expected a FOR");
    };
    assert_eq!(spec, ForSpec::Infinite);

    let StmtKind::For { spec, .. } = one("FOR 10\nNEXT").kind else {
        panic!("expected a FOR");
    };
    assert!(matches!(
        spec,
        ForSpec::Count(easycon_ecs::Expr {
            kind: ExprKind::Literal(Literal::Int(10)),
            ..
        })
    ));

    let StmtKind::For { spec, .. } = one("FOR $i = 0 TO 4\nNEXT").kind else {
        panic!("expected a FOR");
    };
    let ForSpec::Range { variable, from, to } = spec else {
        panic!("expected a range");
    };
    assert_eq!(variable, "i");
    assert!(matches!(from.kind, ExprKind::Literal(Literal::Int(0))));
    assert!(matches!(to.kind, ExprKind::Literal(Literal::Int(4))));
}

#[test]
fn for_range_requires_a_variable_counter() {
    let codes = error_codes("FOR 1 = 0 TO 4\nNEXT");
    assert!(codes.contains(&codes::UNEXPECTED_TOKEN) || !codes.is_empty());
    assert!(!parse_err("FOR 1 = 0 TO 4\nNEXT").diagnostics.is_empty());
}

#[test]
fn for_step_is_lexed_but_ignored_like_the_dotnet_front_end() {
    // `STEP` is a reserved word the parser never consumes; the loop still
    // steps by one and no diagnostic is produced.
    let result = parse_ok("FOR $i = 0 TO 4 STEP 2\nNEXT");
    let StmtKind::For { spec, .. } = &result.unit.statements[0].kind else {
        panic!("expected a FOR");
    };
    assert!(matches!(spec, ForSpec::Range { .. }));
}

#[test]
fn function_declarations_capture_params_and_return_type() {
    let StmtKind::Func {
        name,
        params,
        returns,
        body,
    } = one("FUNC add($a:INT, $b:INT):INT\nRETURN $a + $b\nENDFUNC").kind
    else {
        panic!("expected a FUNC");
    };
    assert_eq!(name, "add");
    assert_eq!(params.len(), 2);
    assert_eq!(params[0].name, "a");
    assert_eq!(params[1].type_clause.as_ref().unwrap().name, "INT");
    assert_eq!(returns.unwrap().name, "INT");
    assert_eq!(body.len(), 1);
}

#[test]
fn function_parameters_must_be_variables() {
    assert_eq!(error_codes("FUNC f(1)\nENDFUNC"), [codes::UNEXPECTED_TOKEN]);
}

#[test]
fn funcs_and_structs_must_be_top_level() {
    for code in ["IF 1\nFUNC f\nENDFUNC\nENDIF", "IF 1\nSTRUCT S\nEND\nENDIF"] {
        let codes = error_codes(code);
        assert!(codes.contains(&codes::BAD_STRUCTURE), "{code:?}: {codes:?}");
    }
}

#[test]
fn extern_declarations_capture_export_and_library() {
    let StmtKind::ExternFunc {
        name,
        params,
        returns,
        export_name,
        library,
    } = one("EXTERN FUNC beep($freq:INT):INT AS \"beep_impl\" FROM \"audio.dll\"").kind
    else {
        panic!("expected an EXTERN FUNC");
    };
    assert_eq!(name, "beep");
    assert_eq!(params.len(), 1);
    assert_eq!(returns.unwrap().name, "INT");
    assert_eq!(export_name.as_deref(), Some("beep_impl"));
    assert_eq!(library, "audio.dll");
}

#[test]
fn extern_declarations_must_be_top_level() {
    assert_eq!(
        error_codes("FUNC f()\nEXTERN FUNC g() FROM \"x\"\nENDFUNC"),
        [codes::BAD_STRUCTURE]
    );
}

#[test]
fn returns_breaks_and_continues() {
    assert!(matches!(one("RETURN").kind, StmtKind::Return(None)));
    assert!(matches!(one("RETURN 1").kind, StmtKind::Return(Some(_))));
    assert!(matches!(one("BREAK").kind, StmtKind::Break { level: 1 }));
    assert!(matches!(one("BREAK 2").kind, StmtKind::Break { level: 2 }));
    assert!(matches!(one("CONTINUE").kind, StmtKind::Continue));
}

#[test]
fn waits_accept_statement_and_call_forms() {
    let StmtKind::Wait(value) = one("WAIT 100").kind else {
        panic!("expected a WAIT");
    };
    assert!(matches!(value.kind, ExprKind::Literal(Literal::Int(100))));

    let StmtKind::Wait(value) = one("WAIT(100)").kind else {
        panic!("expected a WAIT");
    };
    assert!(matches!(value.kind, ExprKind::Literal(Literal::Int(100))));

    let StmtKind::Wait(value) = one("WAIT $ms").kind else {
        panic!("expected a WAIT");
    };
    assert!(matches!(value.kind, ExprKind::Variable { .. }));

    // `WAIT` is matched case-insensitively, like every named statement.
    let StmtKind::Wait(value) = one("Wait 50").kind else {
        panic!("expected a WAIT");
    };
    assert!(matches!(value.kind, ExprKind::Literal(Literal::Int(50))));
}

#[test]
fn bare_integer_lines_wait() {
    let StmtKind::Wait(value) = one("500").kind else {
        panic!("expected a WAIT");
    };
    assert!(matches!(value.kind, ExprKind::Literal(Literal::Int(500))));
}

#[test]
fn key_statements_cover_press_hold_and_release() {
    let StmtKind::KeyPress { key, duration } = one("A").kind else {
        panic!("expected a key press");
    };
    assert_eq!(key, "A");
    assert!(duration.is_none());

    let StmtKind::KeyPress { duration, .. } = one("A 100").kind else {
        panic!("expected a key press");
    };
    assert!(matches!(
        duration.unwrap().kind,
        ExprKind::Literal(Literal::Int(100))
    ));

    let StmtKind::KeyPress { duration, .. } = one("A $ms").kind else {
        panic!("expected a key press");
    };
    assert!(matches!(duration.unwrap().kind, ExprKind::Variable { .. }));

    let StmtKind::KeyAction { direction, .. } = one("A DOWN").kind else {
        panic!("expected a key action");
    };
    assert_eq!(direction, KeyDirection::Down);

    let StmtKind::KeyAction { direction, .. } = one("A UP").kind else {
        panic!("expected a key action");
    };
    assert_eq!(direction, KeyDirection::Up);
}

#[test]
fn stick_statements_cover_directions_angles_and_reset() {
    let StmtKind::StickAction { stick, direction } = one("LS UP").kind else {
        panic!("expected a stick action");
    };
    assert_eq!((stick.as_str(), direction.as_str()), ("LS", "UP"));

    let StmtKind::StickAction { direction, .. } = one("RS 90").kind else {
        panic!("expected a stick action");
    };
    assert_eq!(direction, "90");

    let StmtKind::StickAction { direction, .. } = one("LS RESET").kind else {
        panic!("expected a stick action");
    };
    assert_eq!(direction, "RESET");

    let StmtKind::StickPress {
        direction,
        duration,
        ..
    } = one("LS UP, 100").kind
    else {
        panic!("expected a stick press");
    };
    assert_eq!(direction, "UP");
    assert!(matches!(
        duration.unwrap().kind,
        ExprKind::Literal(Literal::Int(100))
    ));
}

#[test]
fn direction_first_key_statements_are_presses() {
    // `.NET` only special-cases the stick keywords.
    let StmtKind::KeyPress { key, .. } = one("UP 100").kind else {
        panic!("expected a key press");
    };
    assert_eq!(key, "UP");
}

#[test]
fn invalid_key_states_are_reported() {
    let codes = error_codes("A B");
    assert!(codes.contains(&codes::INVALID_KEY_ACTION), "{codes:?}");
    assert!(codes.contains(&codes::UNEXPECTED_TOKEN), "{codes:?}");
}

#[test]
fn call_statements_accept_both_argument_styles() {
    for code in [
        "greet \"World\"",
        "greet(\"World\")",
        "greet(\"a\", \"b\")",
        "greet \"a\", \"b\"",
    ] {
        let StmtKind::Call {
            namespace,
            name,
            args,
        } = one(code).kind
        else {
            panic!("expected a call for {code}");
        };
        assert!(namespace.is_none());
        assert_eq!(name, "greet");
        assert_eq!(args.len(), if code.contains('b') { 2 } else { 1 }, "{code}");
    }
}

#[test]
fn namespace_calls_split_namespace_and_name() {
    let StmtKind::Call {
        namespace,
        name,
        args,
    } = one("m.f(1, 2)").kind
    else {
        panic!("expected a call");
    };
    assert_eq!(namespace.as_deref(), Some("m"));
    assert_eq!(name, "f");
    assert_eq!(args.len(), 2);
}

#[test]
fn call_keyword_ignores_arguments() {
    let StmtKind::Call { name, args, .. } = one("CALL f").kind else {
        panic!("expected a call");
    };
    assert_eq!(name, "f");
    assert!(args.is_empty());

    let StmtKind::Call { name, args, .. } = one("CALL f()").kind else {
        panic!("expected a call");
    };
    assert_eq!(name, "f");
    assert!(args.is_empty());
}

#[test]
fn bare_identifiers_are_not_statements() {
    assert_eq!(error_codes("FOO"), [codes::INVALID_EXPRESSION_STATEMENT]);
}

#[test]
fn print_statement_collects_raw_words() {
    let StmtKind::Call { name, args, .. } = one("PRINT 共 & $n").kind else {
        panic!("expected a print call");
    };
    assert_eq!(name, "PRINT");
    assert_eq!(args.len(), 1, "`&` chains form a single expression");
    let ExprKind::Binary { op, .. } = args[0].kind else {
        panic!("expected a `&` expression");
    };
    assert_eq!(op, BinaryOp::BitAnd);
}

#[test]
fn alert_is_a_statement_call() {
    let StmtKind::Call { name, args, .. } = one("ALERT 完成 & $n & 次").kind else {
        panic!("expected an alert call");
    };
    assert_eq!(name, "ALERT");
    assert_eq!(args.len(), 1);
}

#[test]
fn expressions_follow_operator_precedence() {
    let StmtKind::Assign { value, .. } = one("$a = 1 + 2 * 3").kind else {
        panic!("expected an assignment");
    };
    let ExprKind::Binary {
        op: BinaryOp::Add,
        right,
        ..
    } = value.kind
    else {
        panic!("expected `+` at the root");
    };
    assert!(matches!(
        right.kind,
        ExprKind::Binary {
            op: BinaryOp::Mul,
            ..
        }
    ));
}

#[test]
fn unary_and_logical_operators() {
    let StmtKind::Assign { value, .. } = one("$a = -1").kind else {
        panic!("expected an assignment");
    };
    assert!(matches!(value.kind, ExprKind::Unary { .. }));

    let StmtKind::Assign { value, .. } = one("$a = not $b and $c").kind else {
        panic!("expected an assignment");
    };
    assert!(matches!(
        value.kind,
        ExprKind::Binary {
            op: BinaryOp::LogicAnd,
            ..
        }
    ));

    let StmtKind::Assign { value, .. } = one("$a = $b in $c").kind else {
        panic!("expected an assignment");
    };
    assert!(matches!(
        value.kind,
        ExprKind::Binary {
            op: BinaryOp::In,
            ..
        }
    ));
}

#[test]
fn indexing_slicing_and_fields() {
    let StmtKind::Assign { value, .. } = one("$a = $b[1]").kind else {
        panic!("expected an assignment");
    };
    assert!(matches!(value.kind, ExprKind::Index { .. }));

    let StmtKind::Assign { value, .. } = one("$a = $b[1:3]").kind else {
        panic!("expected an assignment");
    };
    let ExprKind::Slice { start, end, .. } = value.kind else {
        panic!("expected a slice");
    };
    assert!(start.is_some() && end.is_some());

    let StmtKind::Assign { value, .. } = one("$a = $b[:3]").kind else {
        panic!("expected an assignment");
    };
    let ExprKind::Slice { start, end, .. } = value.kind else {
        panic!("expected a slice");
    };
    assert!(start.is_none() && end.is_some());

    let StmtKind::Assign { value, .. } = one("$a = $b.field").kind else {
        panic!("expected an assignment");
    };
    let ExprKind::Field { name, .. } = value.kind else {
        panic!("expected a field access");
    };
    assert_eq!(name, "field");
}

#[test]
fn assignment_targets_accept_indexes_and_fields() {
    let StmtKind::Assign { target, .. } = one("$a[0].b[1] = 2").kind else {
        panic!("expected an assignment");
    };
    let ExprKind::Index { base, .. } = target.kind else {
        panic!("expected an index target");
    };
    assert!(matches!(base.kind, ExprKind::Field { .. }));
}

#[test]
fn typed_variables_and_array_literals() {
    let StmtKind::Assign {
        type_clause, value, ..
    } = one("$a:INT[] = [1, 2, 3]").kind
    else {
        panic!("expected an assignment");
    };
    let clause = type_clause.expect("type clause");
    assert_eq!(clause.name, "INT");
    assert!(clause.array);
    assert!(matches!(
        value.kind,
        ExprKind::ArrayLiteral { ref elements, .. } if elements.len() == 3
    ));

    let StmtKind::Assign { value, .. } = one("$a = []STRING").kind else {
        panic!("expected an assignment");
    };
    let ExprKind::ArrayLiteral { element_type, .. } = value.kind else {
        panic!("expected an array literal");
    };
    assert_eq!(element_type.as_deref(), Some("STRING"));
}

#[test]
fn array_elements_must_be_constants() {
    assert_eq!(
        error_codes("$a = [1, $x]"),
        [codes::ARRAY_CONSTANT_REQUIRED]
    );
    assert_eq!(
        error_codes("$a = [__TIME__]"),
        [codes::ARRAY_CONSTANT_REQUIRED]
    );
    assert!(
        parse("$a = [1, -2, \"x\", true, _C]")
            .diagnostics
            .is_empty()
    );
}

#[test]
fn struct_initializers_and_expression_calls() {
    let StmtKind::Assign { value, .. } = one("$a = Player{}").kind else {
        panic!("expected an assignment");
    };
    assert!(matches!(value.kind, ExprKind::StructInit { .. }));

    let StmtKind::Assign { value, .. } = one("$a = f(1)").kind else {
        panic!("expected an assignment");
    };
    let ExprKind::Call { callee, args } = value.kind else {
        panic!("expected a call");
    };
    assert!(matches!(callee, Callee::Name { .. }));
    assert_eq!(args.len(), 1);

    let StmtKind::Assign { value, .. } = one("$a = $fn(1)").kind else {
        panic!("expected an assignment");
    };
    let ExprKind::Call { callee, .. } = value.kind else {
        panic!("expected a call");
    };
    assert!(matches!(callee, Callee::Expr(_)));
}

#[test]
fn runtime_constants_are_kept_as_runtime_values() {
    let StmtKind::Assign { value, .. } = one("$a = __TIME__").kind else {
        panic!("expected an assignment");
    };
    let ExprKind::RuntimeValue { name } = value.kind else {
        panic!("expected a runtime value");
    };
    assert_eq!(name, "__TIME__");
}

#[test]
fn file_constant_resolves_from_the_source_name() {
    let result = easycon_ecs::parse_named("scripts/main.ecs", "$a = __FILE__");
    assert!(result.diagnostics.is_empty());
    let StmtKind::Assign { value, .. } = &result.unit.statements[0].kind else {
        panic!("expected an assignment");
    };
    let ExprKind::Literal(Literal::Str(path)) = &value.kind else {
        panic!("expected a string literal");
    };
    assert_eq!(path, "scripts");
}

#[test]
fn unclosed_and_stray_blocks_are_reported() {
    assert_eq!(error_codes("IF 1"), [codes::BAD_STRUCTURE]);
    assert_eq!(error_codes("FOR\n"), [codes::BAD_STRUCTURE]);
    assert_eq!(error_codes("END"), [codes::BAD_STRUCTURE]);
    assert_eq!(error_codes("ENDIF"), [codes::BAD_STRUCTURE]);
    assert_eq!(error_codes("NEXT"), [codes::BAD_STRUCTURE]);
    assert_eq!(error_codes("ENDFUNC"), [codes::BAD_STRUCTURE]);
}

#[test]
fn block_terminators_must_match_their_block() {
    for code in ["FOR\nENDIF", "IF 1\nNEXT", "FUNC f\nENDIF"] {
        // The mismatch is reported and the real block stays unclosed.
        assert_eq!(error_codes(code), [codes::BAD_STRUCTURE; 2], "{code:?}");
    }
    // `END` closes any block.
    assert!(parse("IF 1\nEND").diagnostics.is_empty());
}

#[test]
fn nested_blocks_are_assembled_in_order() {
    let result = parse_ok("FOR $i = 0 TO 2\nIF $i == 1\nCONTINUE\nENDIF\nNEXT");
    let StmtKind::For { body, .. } = &result.unit.statements[0].kind else {
        panic!("expected a FOR");
    };
    assert_eq!(body.len(), 1);
    let StmtKind::If { branches, .. } = &body[0].kind else {
        panic!("expected an IF inside the loop");
    };
    assert_eq!(branches[0].body.len(), 1);
}

#[test]
fn blocks_close_in_language_order() {
    let result = parse_ok("IF 1\nFOR 2\nNEXT\nENDIF");
    let StmtKind::If { branches, .. } = &result.unit.statements[0].kind else {
        panic!("expected an IF");
    };
    assert!(matches!(branches[0].body[0].kind, StmtKind::For { .. }));
}

#[test]
fn stray_end_inside_a_block_is_skipped() {
    let result = parse_err("IF 1\nENDIF\nENDIF");
    assert_eq!(result.unit.statements.len(), 2);
    assert!(matches!(result.unit.statements[1].kind, StmtKind::Empty));
}

#[test]
fn stray_tokens_after_a_statement_are_reported() {
    assert_eq!(error_codes("$a = 1 2"), [codes::INVALID_EOF]);
}

#[test]
fn statement_spans_cover_the_header() {
    let statement = one("IF $a == 1\nENDIF");
    assert_eq!(
        &"IF $a == 1\nENDIF"[statement.span.start..statement.span.end],
        "IF"
    );
}

#[test]
fn strict_profile_rejects_every_legacy_form() {
    let strict = SyntaxOptions::strict();
    let legacy = [
        "$a = 1\nif $a == 2",
        "IF $a = 1",
        "PRINT 共 & $n",
        "500",
        "AUDIO_LOAD \"track\"",
        "ls up",
    ];
    for code in legacy {
        assert!(
            easycon_ecs::parse_with_options(code, &strict).has_errors(),
            "strict mode should reject {code:?}"
        );
    }
}

#[test]
fn strict_profile_accepts_the_canonical_spelling() {
    let strict = SyntaxOptions::strict();
    for code in [
        "$a = 1\nIF $a == 2\nENDIF",
        "PRINT \"共\" & $n",
        "WAIT 500",
        "AUDIO_LOAD(\"track\")",
        "LS UP",
        "A 100",
        "FOR $i = 0 TO 2\nNEXT",
    ] {
        let result = easycon_ecs::parse_with_options(code, &strict);
        assert!(
            !result.has_errors(),
            "strict mode should accept {code:?}, got:\n{}",
            result.render_diagnostics()
        );
    }
}

#[test]
fn recovery_never_panics_on_partial_input() {
    for code in [
        "$",
        "IF",
        "FOR $",
        "STRUCT",
        "FUNC(",
        "A ",
        "LS",
        "PRINT",
        "(",
        "[",
        "$a = (",
        "$a[",
        "$a.",
        "@",
        "_",
        "EXTERN FUNC",
        "WAIT()",
        "WAIT(1,2)",
        "RAND()",
        "\u{feff}",
        "\n\n\n",
        "#",
    ] {
        let result = parse(code);
        assert!(result.tokens.iter().any(|t| t.kind == TokenKind::Eof));
    }
}

#[test]
fn wait_empty_parens_is_a_call_not_a_panic() {
    // Regression: `WAIT()` used to panic (`args.drain(1..)` on an empty list).
    // It now parses as a call so the runtime applies the default duration.
    let stmt = one("WAIT()");
    match stmt.kind {
        StmtKind::Call { name, args, .. } => {
            assert_eq!(name.to_ascii_lowercase(), "wait");
            assert!(args.is_empty());
        }
        other => panic!("WAIT() should be a call, got {other:?}"),
    }
    // The explicit form stays a Wait statement.
    assert!(matches!(one("WAIT(100)").kind, StmtKind::Wait(_)));
    assert!(matches!(one("WAIT 100").kind, StmtKind::Wait(_)));
}
