//! End-to-end `ezcon run` tests (design §3.1): mock execution, error literals and
//! exit-code mapping. Mock mode (`--port mock`) needs no hardware.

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

/// Write `script` into a fresh temp directory and return its path.
fn script_file(name: &str, script: &str) -> std::path::PathBuf {
    let dir = std::env::temp_dir().join(format!("ezcon_run_test_{name}_{}", std::process::id()));
    std::fs::create_dir_all(&dir).expect("create temp dir");
    let path = dir.join("main.ecs");
    std::fs::write(&path, script).expect("write script");
    path
}

#[test]
fn missing_file_fails_with_literal() {
    let o = ezcon(&["run", "/nonexistent/ezcon_missing.ecs"]);
    assert_eq!(o.status.code(), Some(1));
    assert!(stderr(&o).contains("脚本文件不存在"));
}

#[test]
fn negative_device_is_rejected() {
    let path = script_file("negdev", "PRINT 1\n");
    let o = ezcon(&[
        "run",
        path.to_str().unwrap(),
        "--port",
        "mock",
        "--device",
        "-1",
    ]);
    assert_eq!(o.status.code(), Some(1));
    assert!(stderr(&o).contains("采集卡序号不能是负数"));
}

#[test]
fn mock_run_prints_environment_and_mock_events() {
    let path = script_file(
        "mockok",
        "PRINT 123\nA 50\nWAIT 10\nLS UP,50\nAMIIBO 3\n",
    );
    let o = ezcon(&["run", path.to_str().unwrap(), "--port", "mock"]);
    assert_eq!(o.status.code(), Some(0), "stderr: {}", stderr(&o));
    let out = stdout(&o);
    assert!(out.contains("准备执行脚本..."));
    assert!(out.contains("使用虚拟单片机(Mock)模式"));
    assert!(out.contains("[MOCK] Button A CLICK 50ms"));
    assert!(out.contains("[MOCK] Stick LS ("));
    assert!(out.contains("CLICK 50ms"));
    assert!(out.contains("[MOCK] Amiibo -> 3"));
    assert!(out.contains("脚本运行完成"));
    assert!(out.contains("===== 编译管线耗时分析 ====="));
}

#[test]
fn compile_error_reports_failure_literal() {
    let path = script_file("compileerr", "FOR\n");
    let o = ezcon(&["run", path.to_str().unwrap(), "--port", "mock"]);
    assert_eq!(o.status.code(), Some(1));
    assert!(stderr(&o).contains("!!编译失败!!"));
}

#[test]
fn runtime_error_reports_failure_literal_and_exit_one() {
    // WAIT evaluates its duration at run time, so `(1 / 0)` raises a runtime
    // division-by-zero (a bare constant PRINT is folded before execution).
    let path = script_file("runtimeerr", "WAIT (1 / 0)\n");
    let o = ezcon(&["run", path.to_str().unwrap(), "--port", "mock"]);
    assert_eq!(o.status.code(), Some(1));
    let err = stderr(&o);
    assert!(err.contains("!!运行出错!!"), "stderr: {err}");
    assert!(err.contains("division by zero"));
}

#[test]
fn capture_required_without_device_exits_one() {
    // FRAME() pulls a live frame, so the run flow must open a capture source.
    let path = script_file("nocapture", "$x = FRAME()\n");
    let o = ezcon(&[
        "run",
        path.to_str().unwrap(),
        "--port",
        "mock",
        "--device",
        "99",
    ]);
    assert_eq!(o.status.code(), Some(1));
    let err = stderr(&o);
    assert!(
        err.contains("采集配置没有可用来源") || err.contains("采集源打开失败"),
        "stderr: {err}"
    );
}

#[test]
fn malformed_profiles_is_rejected() {
    let path = script_file("badprofiles", "PRINT 1\n");
    let o = ezcon(&[
        "run",
        path.to_str().unwrap(),
        "--port",
        "mock",
        "--profiles",
        "{not json",
    ]);
    assert_eq!(o.status.code(), Some(1));
    assert!(stderr(&o).contains("profiles 解析失败"));
}