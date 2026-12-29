//! `compile` — export an ECS script to MCU bytecode (design §3.6, aligned to
//! `Program.cs:524-574`).
//!
//! Decision B (deferred): the Rust product is the **ECL2** lean wire
//! (`b"ECL2"`, 4 B/instruction), not the .NET **ECX1** flat image. The two are
//! incompatible; the format comparison is a tracked follow-up (design §9). The
//! CLI surface (args, exit codes, success report, `ecs-vm run` hint) is aligned;
//! two ECX1-specific details cannot be honestly reproduced under ECL2 and are
//! flagged in the design对照:
//!   * `--no-strip` is accepted but a no-op — ECL2 carries no debug segment
//!     (SEC_LINES/DEBUG_NAMES), so the `stripDebug`/`含调试段` report segment is
//!     omitted rather than faked.
//!   * `--diagnostic-format json` re-parses the entry file for structured
//!     parse diagnostics; a capability-gate rejection is emitted as one error
//!     object (the gate carries no source span).

use std::path::PathBuf;
use std::process::ExitCode;

use easycon_ecs_run::{compile_project_mcu, encode};

use crate::cli::CompileArgs;

pub fn run(args: CompileArgs) -> ExitCode {
    let path = PathBuf::from(&args.file);
    if !path.is_file() {
        eprintln!("脚本文件不存在");
        return ExitCode::from(1);
    }
    let out_path = args
        .out
        .map(PathBuf::from)
        .unwrap_or_else(|| path.with_extension("ecx"));
    let json_diag = args.diagnostic_format == "json";
    // strip = !no_strip; ECL2 has no debug segment, so the flag is a no-op.
    let _strip = !args.no_strip;

    match compile_project_mcu(&path) {
        Ok(project) => {
            let bytes = encode(&project.image);
            if let Err(error) = std::fs::write(&out_path, &bytes) {
                eprintln!("错误: {error}");
                return ExitCode::from(1);
            }
            let func_count = project.image.funcs.len();
            let modules = project.module_names.join(" → ");
            println!(
                "已生成 {}（{} B，{} 函数，模块: {}）",
                out_path.display(),
                bytes.len(),
                func_count,
                modules
            );
            println!("执行: ecs-vm run {}", out_path.display());
            ExitCode::SUCCESS
        }
        Err(message) => {
            if json_diag {
                println!("{}", diagnostics_json(&path, &message));
            } else {
                eprintln!("错误: {message}");
            }
            ExitCode::from(1)
        }
    }
}

/// Structured diagnostics for `--diagnostic-format json`, matching the .NET
/// `DiagnosticFormat.ToJson` field set (code/severity/message/fileName/line/
/// character/endLine/endCharacter). Lines are 0-based to match .NET
/// `Location.StartLine`; the Rust front end reports 1-based, so subtract one.
fn diagnostics_json(path: &std::path::Path, gate_message: &str) -> String {
    let file_name = path.display().to_string();
    let source = std::fs::read_to_string(path).unwrap_or_default();
    let parsed = easycon_ecs::parse_named(&file_name, &source);

    let mut items: Vec<serde_json::Value> = Vec::new();
    for diagnostic in &parsed.diagnostics {
        let start = parsed.source.location(diagnostic.span.start);
        let end = parsed.source.location(diagnostic.span.end);
        items.push(serde_json::json!({
            "code": diagnostic.code,
            "severity": diagnostic.severity.as_str(),
            "message": diagnostic.message,
            "fileName": file_name,
            "line": start.line.saturating_sub(1),
            "character": start.column.saturating_sub(1),
            "endLine": end.line.saturating_sub(1),
            "endCharacter": end.column.saturating_sub(1),
        }));
    }
    // A clean parse that still failed compilation is a capability-gate
    // rejection; surface it as a single span-less error object.
    if items.is_empty() {
        items.push(serde_json::json!({
            "severity": "error",
            "message": gate_message,
            "fileName": file_name,
            "line": 0,
            "character": 0,
            "endLine": 0,
            "endCharacter": 0,
        }));
    }
    serde_json::to_string_pretty(&items).unwrap_or_else(|_| "[]".to_string())
}