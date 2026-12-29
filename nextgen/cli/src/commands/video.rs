//! `video` — enumerate capture devices (design §3.5, aligned to
//! `Program.cs:363-384` / `CaptureSourceCatalog.cs`).
//!
//! `.NET`: validator requires `--list` (else "请使用 --list 参数列出可用设备",
//! exit 1); each line is `[{Index}] {DisplayKey} (id={Id}, temporary={!Persistent})`
//! with `DisplayKey = "{Name} [{Backend}/{SHA256(Id) first 8 hex, upper}]"`.
//!
//! Alignment note (design §3.5 deviation): the Rust capture stack is `ccap-rs`,
//! whose device ids are **name-scoped, not stable hardware identities**
//! (`VideoDevice.id` doc). So every Rust device is reported `temporary=true`
//! and the `Id` is the ccap name id, not the .NET `{backend}:{stableId}` /
//! `temporary:{session}:…` scheme. The line *shape*, the per-OS backend label
//! (ANY → DSHOW/V4L2/AVFOUNDATION) and the SHA256[..8] DisplayKey digest are
//! replicated; the identity semantics differ because the capture backend does.

use std::process::ExitCode;

use sha2::{Digest, Sha256};

use crate::cli::VideoArgs;

/// ANY backend resolution per OS, matching `CaptureSourceCatalog` (Windows
/// DirectShow, Linux V4L2, macOS AVFoundation). ccap wraps these underneath.
fn backend_label() -> &'static str {
    if cfg!(target_os = "windows") {
        "DSHOW"
    } else if cfg!(target_os = "macos") {
        "AVFOUNDATION"
    } else if cfg!(target_os = "linux") {
        "V4L2"
    } else {
        "CCAP"
    }
}

/// First 8 hex digits of SHA256(id), uppercase — the DisplayKey digest.
fn id_digest(id: &str) -> String {
    let hash = Sha256::digest(id.as_bytes());
    let hex: String = hash.iter().map(|b| format!("{b:02X}")).collect();
    hex[..8].to_string()
}

pub fn run(args: VideoArgs) -> ExitCode {
    if !args.list {
        eprintln!("请使用 --list 参数列出可用设备");
        return ExitCode::from(1);
    }
    let backend = backend_label();
    match easycon_sense::video::devices() {
        Ok(devices) => {
            for (index, device) in devices.iter().enumerate() {
                let display_key = format!("{} [{}/{}]", device.name, backend, id_digest(&device.id));
                // ccap name ids are not stable hardware identities → temporary.
                println!(
                    "[{index}] {display_key} (id={}, temporary=true)",
                    device.id
                );
            }
            ExitCode::SUCCESS
        }
        Err(error) => {
            eprintln!("{error}");
            ExitCode::from(1)
        }
    }
}