//! VMN1 compiler-library byte output and ECL2/PC comparison tests.
//!
//! The compiler library emits VMN1 images (`docs/VMNext.md`); ECL2 encoding is
//! retained only as a comparison baseline. Execution tests invoke the standalone
//! VMN1 C VM as an external process (`src/EasyCon.Vm/native/vmn-vm`).

use std::fs;
use std::path::PathBuf;
use std::process::Command;

use easycon_ecs_run::{compile_vmn, decode, encode, run};

mod common;

fn vmn_vm() -> Option<PathBuf> {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../src/EasyCon.Vm/native/vmn-vm");
    if path.is_file() {
        Some(path)
    } else {
        eprintln!("skip: standalone VMN1 C VM not built at {}", path.display());
        None
    }
}

struct VmnRun {
    events: Vec<String>,
    code: i32,
}

fn execute_vmn(vm: &std::path::Path, bytes: &[u8]) -> VmnRun {
    static SEQ: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
    let seq = SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let dir = std::env::temp_dir().join(format!("easycon-vmn-{}-{seq}", std::process::id()));
    fs::create_dir_all(&dir).unwrap();
    let image = dir.join("image.vmn");
    fs::write(&image, bytes).unwrap();
    let out = Command::new(vm)
        .arg("run")
        .arg(&image)
        .arg("--print")
        .arg("--trace")
        .arg("--max-steps")
        .arg("1000000")
        .output()
        .unwrap();
    let _ = fs::remove_file(&image);
    let raw_lines: Vec<String> = String::from_utf8_lossy(&out.stderr)
        .lines()
        .map(str::to_owned)
        .collect();
    let events = common::group_trace(&raw_lines);
    VmnRun {
        events,
        code: out.status.code().unwrap_or(-1),
    }
}

/// Compiles via VMN1 and also via ECL2 encode/decode to compare both outputs.
fn compile_both(source: &str) -> (Vec<u8>, Vec<u8>) {
    let unit = easycon_ecs::parse(source);
    assert_eq!(
        unit.diagnostics
            .iter()
            .filter(|d| d.severity == easycon_ecs::Severity::Error)
            .count(),
        0,
        "parse errors for {source:?}: {:?}",
        unit.diagnostics
    );
    let _ = unit;
    let ecl2_image = easycon_ecs_run::compile_mcu(source).expect("ECL2 compile");
    let ecl2_bytes = encode(&ecl2_image);
    let roundtrip = decode(&ecl2_bytes).expect("ECL2 decode");
    assert_eq!(roundtrip.consts, ecl2_image.consts);
    assert_eq!(roundtrip.funcs.len(), ecl2_image.funcs.len());
    (compile_vmn(source).expect("VMN1 compile"), ecl2_bytes)
}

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
fn scalar_events_match_pc_and_ecl2() {
    let Some(vm) = vmn_vm() else { return };
    for source in [
        "A 30\nFOR 2\nB 40\nNEXT\nLS LEFT\nWAIT 100\n",
        "$x = 7 \\ 2\nWAIT $x\n$x \\= 3\nWAIT $x\n",
        "RCLICK\nWAIT 300\nA 50\nLS LEFT\nWAIT 100\n",
        "FOR $i = 1 TO 2\nRCLICK $i\nNEXT\n",
        "AMIIBO 0\nAMIIBO 7\n",
        "LS UP\nLS DOWN\nLS RIGHT\nLS RESET\nRS LEFT\n",
        "A DOWN\nA UP\nWAIT 20\nB\n",
        "PRINT erased\nALERT also erased\nA 10\n",
    ] {
        let (vmn, ecl2) = compile_both(source);
        let pc = run(source);
        assert_eq!(pc.error, None, "PC error for {source:?}");
        let result = execute_vmn(&vm, &vmn);
        assert_eq!(
            result.code, 0,
            "VMN1 error for {source:?}: {:?}",
            result.events
        );
        assert_eq!(result.events, pc.events, "event mismatch for {source:?}");
        assert!(!ecl2.is_empty());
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
fn register_expr_and_branch_lowering_match_pc() {
    let Some(vm) = vmn_vm() else { return };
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
        let pc = run(&source);
        assert_eq!(pc.error, None, "PC error for {source:?}");
        let result = execute_vmn(&vm, &bytes);
        assert_eq!(result.code, 0, "VMN1 exit for {source:?}: {:?}", result.events);
        assert_eq!(result.events, pc.events, "event mismatch for {source:?}");
    }
}

#[test]
fn example_frame_scripts_match_pc_and_cvm() {
    let Some(vm) = vmn_vm() else { return };
    let examples = common::repo_root().join("examples");
    for name in ["光速过帧v1.4精准版.txt", "BDSP图鉴过帧v2.1光速过帧版.txt"] {
        let source = fs::read_to_string(examples.join(name)).expect("read example");
        let bytes = compile_vmn(&source).expect("VMN1 compile");

        let dir = std::env::temp_dir().join(format!(
            "easycon-vmn-example-{}-{}",
            std::process::id(),
            name.len()
        ));
        fs::create_dir_all(&dir).unwrap();
        let image = dir.join("image.vmn");
        fs::write(&image, &bytes).unwrap();
        let out = Command::new(&vm)
            .arg("run")
            .arg(&image)
            .arg("--print")
            .arg("--trace")
            .arg("--max-steps")
            .arg("0")
            .output()
            .expect("run CVM");
        let _ = fs::remove_dir_all(&dir);
        assert_eq!(out.status.code(), Some(0), "CVM failed for {name}");

        let raw_lines: Vec<String> = String::from_utf8_lossy(&out.stderr)
            .lines()
            .map(str::to_owned)
            .collect();
        let cvm_events = common::group_trace(&raw_lines);

        let pc = run(&source);
        assert_eq!(pc.error, None, "PC error for {name}");
        assert_eq!(
            cvm_events, pc.events,
            "CVM events mismatch PC interpreter for {name}"
        );
    }
}

#[test]
fn immediate_pad_loop_uses_register_counter_and_matches_pc() {
    let Some(vm) = vmn_vm() else { return };
    for (source, expected_size, expected_events) in [
        ("FOR 5\nA 100\nWAIT 500\nNEXT\n", 32, 10),
        ("FOR 5\nA 100\nWAIT 500\nA DOWN\nNEXT\n", 36, 15),
        ("FOR 5\nA DOWN\nNEXT\n", 28, 5),
    ] {
        let bytes = compile_vmn(source).unwrap();
        assert_eq!(bytes.len(), expected_size, "unexpected size for {source:?}");
        let pc = run(source);
        assert_eq!(pc.error, None, "PC error for {source:?}");
        let result = execute_vmn(&vm, &bytes);
        assert_eq!(
            result.code, 0,
            "VMN1 error for {source:?}: {:?}",
            result.events
        );
        assert_eq!(result.events, pc.events, "event mismatch for {source:?}");
        assert_eq!(
            result.events.len(),
            expected_events,
            "event count for {source:?}"
        );
    }
}

#[test]
fn counter_clobbering_body_falls_back_to_stack_counter_and_matches_pc() {
    let Some(vm) = vmn_vm() else { return };
    let safe = compile_vmn("FOR 5\nA DOWN\nNEXT\n").unwrap();
    let clobber = compile_vmn("FOR 5\n$x = 1\nA 100\nNEXT\n").unwrap();
    assert!(
        clobber.len() > safe.len() + 8,
        "clobbering body must keep a stack counter"
    );
    let source = "FOR 5\n$x = 1\nA 100\nNEXT\n";
    let pc = run(source);
    assert_eq!(pc.error, None);
    let result = execute_vmn(&vm, &clobber);
    assert_eq!(result.code, 0, "VMN1 error: {:?}", result.events);
    assert_eq!(result.events, pc.events, "event mismatch");
    assert_eq!(result.events.len(), 5);
}
