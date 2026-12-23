//! Shared helpers for the C lean VM differential tests.
//!
//! Each test binary compiles the whole module but uses only part of it.
#![allow(dead_code)]

use std::path::{Path, PathBuf};
use std::process::Command;

pub fn manifest_dir() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
}

/// Compiles the C lean VM into `work` and returns the binary path.
pub fn build_c_vm(work: &Path) -> PathBuf {
    let src = manifest_dir().join("native/ecs_lean.c");
    let bin = work.join("ecs_lean");
    let status = Command::new("cc")
        .args(["-O2", "-std=c99", "-Wall", "-Wextra", "-Werror"])
        .arg(&src)
        .args(["-lm", "-o"])
        .arg(&bin)
        .status()
        .expect("invoke cc");
    assert!(status.success(), "C lean VM failed to compile");
    bin
}

pub struct Parsed {
    pub stdout: Vec<String>,
    pub alerts: Vec<String>,
    pub events: Vec<String>,
}

pub fn parse(output: &str) -> Parsed {
    let mut p = Parsed {
        stdout: Vec::new(),
        alerts: Vec::new(),
        events: Vec::new(),
    };
    for line in output.lines() {
        if let Some(rest) = line.strip_prefix("P\t") {
            p.stdout.push(rest.to_owned());
        } else if let Some(rest) = line.strip_prefix("A\t") {
            p.alerts.push(rest.to_owned());
        } else if let Some(rest) = line.strip_prefix("E\t") {
            p.events.push(rest.to_owned());
        }
    }
    p
}

/// Runs the C VM on pre-encoded ECL2 wire bytes, returning its parsed output
/// (panics on C failure).
pub fn run_c_bytes(bin: &Path, work: &Path, tag: &str, bytes: &[u8]) -> Parsed {
    let img = work.join(format!("{tag}.ecl"));
    std::fs::write(&img, bytes).unwrap();
    let out = Command::new(bin).arg(&img).output().expect("run C VM");
    assert!(
        out.status.success(),
        "{tag}: C VM exited {:?}: {}",
        out.status.code(),
        String::from_utf8_lossy(&out.stderr)
    );
    parse(&String::from_utf8_lossy(&out.stdout))
}

/// Runs the C VM on `source`, returning its parsed output (panics on C failure).
pub fn run_c(bin: &Path, work: &Path, tag: &str, source: &str) -> Parsed {
    let bytes = easycon_ecs_run::compile_mcu_bytes(source).expect("compile");
    run_c_bytes(bin, work, tag, &bytes)
}

/// Runs the C VM on `source` expecting a runtime failure (non-zero exit).
pub fn run_c_expect_failure(bin: &Path, work: &Path, tag: &str, source: &str) {
    let bytes = easycon_ecs_run::compile_mcu_bytes(source).expect("compile");
    let img = work.join(format!("{tag}.ecl"));
    std::fs::write(&img, bytes).unwrap();
    let out = Command::new(bin).arg(&img).output().expect("run C VM");
    assert!(
        !out.status.success(),
        "{tag}: expected C VM runtime failure, got success"
    );
}
