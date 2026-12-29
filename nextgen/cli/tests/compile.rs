//! End-to-end `ezcon compile` tests (design §3.6): ECL2 export, default output
//! path, error literals and exit codes, structured JSON diagnostics.

use std::process::{Command, Output};

fn ezcon(args: &[&str]) -> Output {
    Command::new(env!("CARGO_BIN_EXE_ezcon"))
        .args(args)
        .output()
        .expect("spawn ezcon")
}

fn stdout(o: &Output) -> String {
    String::from_utf8_lossy(&o.stdout).into_owned()
}

fn stderr(o: &Output) -> String {
    String::from_utf8_lossy(&o.stderr).into_owned()
}

fn temp_dir(tag: &str) -> std::path::PathBuf {
    let dir = std::env::temp_dir().join(format!("ezcon_compile_{tag}_{}", std::process::id()));
    std::fs::create_dir_all(&dir).expect("create temp dir");
    dir
}

#[test]
fn missing_file_fails_with_literal() {
    let o = ezcon(&["compile", "/nonexistent/ezcon_missing.ecs"]);
    assert_eq!(o.status.code(), Some(1));
    assert!(stderr(&o).contains("脚本文件不存在"));
}

#[test]
fn exports_ecl2_and_reports_success() {
    let dir = temp_dir("ok");
    let script = dir.join("main.ecs");
    std::fs::write(&script, "A 50\nWAIT 100\nB 30\n").unwrap();
    let out = dir.join("main.ecx");
    let o = ezcon(&["compile", script.to_str().unwrap(), "-o", out.to_str().unwrap()]);
    assert_eq!(o.status.code(), Some(0), "stderr: {}", stderr(&o));
    let text = stdout(&o);
    assert!(text.contains(&format!("已生成 {}", out.display())));
    assert!(text.contains("函数"));
    assert!(text.contains(&format!("执行: ecs-vm run {}", out.display())));
    let bytes = std::fs::read(&out).unwrap();
    assert_eq!(&bytes[..4], b"ECL2", "product must be the ECL2 wire");
}

#[test]
fn default_output_is_same_name_ecx() {
    let dir = temp_dir("default");
    let script = dir.join("prog.ecs");
    std::fs::write(&script, "A 50\n").unwrap();
    let o = ezcon(&["compile", script.to_str().unwrap()]);
    assert_eq!(o.status.code(), Some(0));
    let expected = dir.join("prog.ecx");
    assert!(expected.is_file(), "default .ecx must sit beside the script");
    assert!(stdout(&o).contains(&format!("已生成 {}", expected.display())));
}

#[test]
fn parse_error_text_mode_reports_failure() {
    let dir = temp_dir("texterr");
    let script = dir.join("bad.ecs");
    std::fs::write(&script, "FOR\n").unwrap();
    let o = ezcon(&["compile", script.to_str().unwrap()]);
    assert_eq!(o.status.code(), Some(1));
    assert!(stderr(&o).contains("错误:"));
}

#[test]
fn parse_error_json_mode_is_structured() {
    let dir = temp_dir("jsonerr");
    let script = dir.join("bad.ecs");
    std::fs::write(&script, "FOR\n").unwrap();
    let o = ezcon(&[
        "compile",
        script.to_str().unwrap(),
        "--diagnostic-format",
        "json",
    ]);
    assert_eq!(o.status.code(), Some(1));
    // The startup banner precedes the JSON on stdout (matches .NET, where
    // `compile` is not banner-suppressed); parse from the first array bracket.
    let text = stdout(&o);
    let json_start = text.find('[').expect("JSON array present");
    let value: serde_json::Value =
        serde_json::from_str(&text[json_start..]).expect("valid JSON array");
    let arr = value.as_array().expect("array");
    assert!(!arr.is_empty());
    let first = &arr[0];
    assert_eq!(first["severity"], "error");
    assert!(first["message"].as_str().unwrap().len() > 0);
    assert!(first.get("line").is_some());
    assert!(first.get("character").is_some());
    assert!(first.get("fileName").is_some());
}

#[test]
fn desktop_dependency_is_gated_out() {
    let dir = temp_dir("gate");
    let script = dir.join("gate.ecs");
    // FRAME() is PC-only; the MCU export gate must reject it.
    std::fs::write(&script, "$x = FRAME()\n").unwrap();
    let o = ezcon(&["compile", script.to_str().unwrap()]);
    assert_eq!(o.status.code(), Some(1));
    assert!(stderr(&o).contains("MCU-incompatible"));
}