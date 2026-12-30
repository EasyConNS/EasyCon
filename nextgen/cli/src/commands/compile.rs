//! `compile` — ECS 脚本编译为 VMN1 字节码（与 .NET `VmnExportService` 同构）。

use std::path::PathBuf;
use std::process::ExitCode;

use crate::cli::CompileArgs;

pub fn run(args: CompileArgs) -> ExitCode {
    let path = PathBuf::from(&args.file);
    if !path.is_file() {
        eprintln!("脚本文件不存在: {}", path.display());
        return ExitCode::from(1);
    }

    let source = match std::fs::read_to_string(&path) {
        Ok(s) => s,
        Err(err) => {
            eprintln!("无法读取脚本文件: {err}");
            return ExitCode::from(1);
        }
    };

    match easycon_ecs_run::compile_vmn(&source) {
        Ok(bytes) => {
            let out_path = args
                .out
                .as_deref()
                .map(PathBuf::from)
                .unwrap_or_else(|| path.with_extension("vmn"));
            if let Err(err) = std::fs::write(&out_path, &bytes) {
                eprintln!("写入输出文件失败: {err}");
                return ExitCode::from(1);
            }
            println!(
                "已生成 {}（{} B，VMN1 字节码）",
                out_path.display(),
                bytes.len()
            );
            ExitCode::SUCCESS
        }
        Err(diags) => {
            if args.diagnostic_format.as_deref() == Some("json") {
                let payload: Vec<_> = diags
                    .iter()
                    .map(|d| serde_json::json!({ "severity": "error", "message": d.message }))
                    .collect();
                println!("{}", serde_json::Value::Array(payload));
            } else {
                for d in &diags {
                    eprintln!("错误: {}", d.message);
                }
            }
            ExitCode::from(1)
        }
    }
}
