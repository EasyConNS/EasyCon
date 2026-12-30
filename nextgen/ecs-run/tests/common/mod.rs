//! Shared helpers for VMN1 CVM execution tests and ECL2 comparison tests.
//!
//! Execution tests invoke the standalone VMN CVM binary at
//! `src/EasyCon.Vm/native/vmn-vm` (built by `ci/build-vm.sh`) as an external
//! process; neither the PC TreeWalk interpreter nor the compiler library calls
//! a C VM. ECL2 `compile_mcu` / `encode` / `decode` remain available for
//! comparison tests only.
#![allow(dead_code)]

use std::path::{Path, PathBuf};
use std::process::Command;

pub fn manifest_dir() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
}

pub fn repo_root() -> PathBuf {
    let mut dir = manifest_dir();
    loop {
        if dir.join("ci/build-vm.sh").is_file() {
            return dir;
        }
        assert!(dir.pop(), "repo root (ci/build-vm.sh) not found");
    }
}

/// Path to the single VMN CVM binary; builds it via `ci/build-vm.sh` if absent.
pub fn vmn_vm_bin() -> PathBuf {
    let bin = repo_root().join("src/EasyCon.Vm/native/vmn-vm");
    if !bin.is_file() {
        let status = Command::new("sh")
            .arg(repo_root().join("ci/build-vm.sh"))
            .status()
            .expect("invoke ci/build-vm.sh");
        assert!(status.success(), "ci/build-vm.sh failed");
    }
    bin
}

pub struct Parsed {
    pub stdout: Vec<String>,
    pub alerts: Vec<String>,
    pub events: Vec<String>,
}

const TRACE_GROUPS: [&str; 7] = ["KEY", "KEYST", "STICK", "STICKC", "WAIT", "AMIIBO", "BEEP"];

/// Reorders chronological `vmn-vm --trace` TSV lines into the PC host's
/// `grouped_events()` order so the two event streams are directly comparable.
pub fn group_trace(lines: &[String]) -> Vec<String> {
    let mut out = Vec::with_capacity(lines.len());
    for group in TRACE_GROUPS {
        for line in lines {
            if line.starts_with(group) && line.as_bytes().get(group.len()) == Some(&b' ') {
                out.push(line.clone());
            }
        }
    }
    out
}

/// Runs the standalone VMN CVM on a VMN1 image, returning parsed output.
pub fn run_vmn_bytes(bytes: &[u8], work: &Path, tag: &str) -> Parsed {
    let img = work.join(format!("{tag}.vmn"));
    std::fs::write(&img, bytes).unwrap();
    let out = Command::new(vmn_vm_bin())
        .args(["run"])
        .arg(&img)
        .args(["--print", "--trace", "--max-steps", "10000000"])
        .output()
        .expect("run vmn-vm");
    assert!(
        out.status.success(),
        "{tag}: vmn-vm exited {:?}: {}",
        out.status.code(),
        String::from_utf8_lossy(&out.stderr)
    );
    let stdout_raw = String::from_utf8_lossy(&out.stdout);
    let mut stdout = Vec::new();
    let mut alerts = Vec::new();
    for line in stdout_raw.lines() {
        if let Some(rest) = line.strip_prefix("P\t") {
            stdout.push(rest.to_owned());
        } else if let Some(rest) = line.strip_prefix("A\t") {
            alerts.push(rest.to_owned());
        }
    }
    let trace: Vec<String> = String::from_utf8_lossy(&out.stderr)
        .lines()
        .map(str::to_owned)
        .collect();
    Parsed {
        stdout,
        alerts,
        events: group_trace(&trace),
    }
}

/// Compiles `source` to VMN1 bytes and runs them on the standalone CVM.
pub fn run_vmn(source: &str, work: &Path, tag: &str) -> Parsed {
    let bytes = easycon_ecs_run::compile_vmn(source).expect("compile_vmn");
    run_vmn_bytes(&bytes, work, tag)
}

/// Compiles `source` to VMN1 bytes and asserts the standalone CVM rejects it.
pub fn run_vmn_expect_failure(source: &str, work: &Path, tag: &str) {
    let bytes = easycon_ecs_run::compile_vmn(source).expect("compile_vmn");
    let img = work.join(format!("{tag}.vmn"));
    std::fs::write(&img, bytes).unwrap();
    let out = Command::new(vmn_vm_bin())
        .args(["run"])
        .arg(&img)
        .args(["--trace", "--max-steps", "200000"])
        .output()
        .expect("run vmn-vm");
    assert!(
        !out.status.success(),
        "{tag}: expected vmn-vm runtime failure, got success"
    );
}
