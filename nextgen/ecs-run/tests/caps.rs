//! MCU capability gate: pure scripts pass, vision/OCR/ONNX/FFI/file scripts
//! are hard-rejected. Classification mirrors the .NET BuiltinFunctions manifest.

use easycon_ecs_run::check_mcu;

fn check(source: &str) -> easycon_ecs_run::McuCheck {
    let parsed = easycon_ecs::parse(source);
    assert!(
        !parsed.has_errors(),
        "parse failed: {}",
        parsed.render_diagnostics()
    );
    check_mcu(&parsed.unit)
}

#[test]
fn pure_scripts_are_mcu_compatible() {
    for source in [
        "FOR $i = 1 TO 2\nRCLICK $i\nNEXT",
        "$a = [1, 2, 3]\n$b = $a[0:2]\nPRINT LEN($a)\nAMIIBO 7",
        "WAIT 100\nA 50\nLS LEFT",
    ] {
        let c = check(source);
        assert!(
            c.compatible,
            "expected compatible, blockers: {:?}",
            c.blockers
        );
        assert!(c.blockers.is_empty());
    }
}

#[test]
fn beep_and_time_are_mcu_compatible() {
    // BEEP is elided (silent like PRINT) and TIME is a syscall: both pass the gate,
    // in statement and expression form, as does the __TIME__ runtime value.
    for source in [
        "BEEP(440, 100)",
        "$x = BEEP(440, 100)",
        "$t = TIME()",
        "$t = __TIME__",
    ] {
        let c = check(source);
        assert!(
            c.compatible,
            "expected compatible for {source}, blockers: {:?}",
            c.blockers
        );
    }
}

#[test]
fn vision_ocr_onnx_are_rejected() {
    for (source, blocker) in [
        ("$c = OCR_CONF()", "OCR_CONF"),
        ("$n = NET_LOAD(\"m.onnx\")", "NET_LOAD"),
        ("$x = YOLO_COUNT()", "YOLO_COUNT"),
        ("AUDIO_LOAD(\"s\")", "AUDIO_LOAD"),
    ] {
        let c = check(source);
        assert!(!c.compatible, "expected reject for {source}");
        assert!(
            c.blockers.contains(&blocker.to_string()),
            "{:?}",
            c.blockers
        );
    }
}

#[test]
fn file_and_ffi_and_capture_are_rejected() {
    let f = check("$h = FOPEN(\"x\", \"r\")");
    assert!(!f.compatible);
    assert!(f.blockers.contains(&"FOPEN".to_string()));

    let ffi = check("EXTERN FUNC foo():INT FROM \"lib\"");
    assert!(!ffi.compatible);
    assert!(ffi.blockers.iter().any(|b| b.starts_with("EXTERN:")));

    let cap = check("$img = @screenshot");
    assert!(!cap.compatible);
    assert!(cap.blockers.iter().any(|b| b.starts_with('@')));
}

#[test]
fn pc_only_call_nested_in_expression_is_caught() {
    // The blocker is inside an assignment RHS / IF condition, not a top statement.
    let c = check("$x = 1 + OCR_CONF()\nIF $x > 0\nPRINT \"y\"\nENDIF");
    assert!(!c.compatible);
    assert!(c.blockers.contains(&"OCR_CONF".to_string()));
}
