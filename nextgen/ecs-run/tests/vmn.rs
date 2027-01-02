//! VMN1 compiler-library byte output and PC execution tests.
//!
//! The compiler library emits VMN1 images (`docs/VMNext.md`).

use std::fs;

use easycon_ecs_run::{compile_vmn, run};

#[test]
fn header_and_isa_contract() {
    let bytes = compile_vmn("A 50\nWAIT 100\n").expect("VMN1 compile");
    assert_eq!(bytes.len() % 4, 0);
    let text_bytes = u16::from_le_bytes([bytes[0], bytes[1]]) as usize;
    let data_bytes = u16::from_le_bytes([bytes[2], bytes[3]]) as usize;
    let stack_bytes = u16::from_le_bytes([bytes[4], bytes[5]]) as usize;
    let data_init_bytes = u16::from_le_bytes([bytes[6], bytes[7]]) as usize;
    assert_eq!(8 + text_bytes, bytes.len());
    assert_eq!(text_bytes % 4, 0);
    assert_eq!(data_bytes % 8, 0);
    assert_eq!((data_bytes + stack_bytes) % 8, 0);
    assert_eq!(data_init_bytes, 0);
    assert!(stack_bytes >= 64);

    let allowed = [
        0x03, 0x13, 0x23, 0x33, 0x37, 0x63, 0x6f, 0x67, 0x73, 0x0b, 0x2b,
    ];
    for chunk in bytes[8..].as_chunks::<4>().0 {
        let word = u32::from_le_bytes(*chunk);
        assert!(
            allowed.contains(&(word & 0x7f)),
            "unexpected opcode {:#x}",
            word & 0x7f
        );
    }
}

#[test]
fn strict_gate_rejects_non_scalar_and_desktop_features() {
    for source in [
        "$a = [1, 2, 3]\n",
        "$x = 1.5\n",
        "STRUCT P\n  INT x\nEND STRUCT\n",
        "IMPORT \"other.ecs\"\n",
        "EXTERN foo()\n",
        "$x = 1 IN [1, 2]\n",
    ] {
        let err = compile_vmn(source).expect_err(&format!("should reject: {source:?}"));
        assert!(!err.is_empty(), "no diagnostic for {source:?}");
    }
}

#[test]
fn register_expr_and_branch_lowering_compiles_and_runs_on_pc() {
    for source in [
        r#"_LIMIT = 50
$g = 3
IF $g > 2
    $g += 4
ELIF $g == 1
    $g = 10
ELSE
    $g = 0
ENDIF

FUNC addmul($a, $b): INT
    $t = $a * 2 + $b
    IF $t > 100
        $t = $t - 50
    ELIF $t < 0
        $t = -$t
    ENDIF
    RETURN $t
ENDFUNC

$x = addmul($g, 5)
$y = ($g & 7) | ($x ^ 3)
$z = ~$y + (-$g)
$q = 17 \ 3
$r = $x % 4
$s = 1 << 3
$t2 = 32 >> 2
$g = $g + 1
$g *= 2

WHILE $g > 10
    $g = $g - 3
    IF $g == 7
        CONTINUE
    ENDIF
    IF $g < 0
        BREAK
    ENDIF
    WAIT $g
END

$g = 5
UNTIL $g >= 12
    $g = $g + 2
    IF $g == 9
        CONTINUE
    ENDIF
END

FOR $i = 1 TO 5
    $s += $i
    IF $i == 3
        CONTINUE
    ENDIF
NEXT

B 15
A 25
LS UP, 15
RS DOWN, $x
WAIT $s
A $g
IF $s > _LIMIT
    A 12
ELSE
    A 13
ENDIF
RETURN 0
"#.to_string(),
        "FUNC T($n): INT\n    IF $n <= 0\n        RETURN 0\n    ENDIF\n    RETURN T($n - 1) + 1\nENDFUNC\n$x = T(20)\n$y = 0\nUNTIL $y >= $x\n    $y += 1\n    IF $y % 2 == 0\n        CONTINUE\n    ENDIF\n    A $y\nEND\nWHILE $x > $y\n    $x -= 1\nEND\nRETURN 0\n".to_string(),
    ] {
        let bytes = compile_vmn(&source).expect("VMN1 compile");
        assert!(!bytes.is_empty());
        let pc = run(&source);
        assert_eq!(pc.error, None, "PC error for {source:?}");
    }
}

#[test]
fn example_frame_scripts_compile_and_run_on_pc() {
    let examples = std::path::PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../examples");
    for name in ["光速过帧v1.4精准版.txt", "BDSP图鉴过帧v2.1光速过帧版.txt"] {
        let source = fs::read_to_string(examples.join(name)).expect("read example");
        let bytes = compile_vmn(&source).expect("VMN1 compile");
        assert!(!bytes.is_empty());

        let pc = run(&source);
        assert_eq!(pc.error, None, "PC error for {name}");
    }
}

#[test]
fn immediate_pad_loop_uses_register_counter() {
    for (source, expected_size, expected_events) in [
        ("FOR 5\nA 100\nWAIT 500\nNEXT\n", 32, 10),
        ("FOR 5\nA 100\nWAIT 500\nA DOWN\nNEXT\n", 36, 15),
        ("FOR 5\nA DOWN\nNEXT\n", 28, 5),
    ] {
        let bytes = compile_vmn(source).unwrap();
        assert_eq!(bytes.len(), expected_size, "unexpected size for {source:?}");
        let pc = run(source);
        assert_eq!(pc.error, None, "PC error for {source:?}");
        assert_eq!(
            pc.events.len(),
            expected_events,
            "event count for {source:?}"
        );
    }
}

#[test]
fn counter_clobbering_body_falls_back_to_stack_counter() {
    let safe = compile_vmn("FOR 5\nA DOWN\nNEXT\n").unwrap();
    let clobber = compile_vmn("FOR 5\n$x = 1\nA 100\nNEXT\n").unwrap();
    assert!(
        clobber.len() > safe.len() + 8,
        "clobbering body must keep a stack counter"
    );
    let source = "FOR 5\n$x = 1\nA 100\nNEXT\n";
    let pc = run(source);
    assert_eq!(pc.error, None);
    assert_eq!(pc.events.len(), 5);
}
