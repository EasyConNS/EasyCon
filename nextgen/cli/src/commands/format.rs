//! `format` — whitespace-only formatter for an ECS script (design §3.5; user
//! direction m01518 / m01550). Banner is suppressed for this command.
//!
//! Flow: validate file → load image labels (duplicate labels reported on stdout)
//! → parse → on error print each diagnostic `line {n}: {message}` to stderr and
//! exit 1 → otherwise `format_source`, write to `-o` when given, and print the
//! formatted source to stdout regardless. No device is connected.
//!
//! The formatter only normalizes indentation (four spaces per block level) and
//! separates the word operator `not` from its operand; every line's content and
//! all comments are preserved verbatim, so the output re-parses to the same
//! program and still compiles. It does not canonicalize keyword spellings,
//! expression spacing or call forms. Parse diagnostics (not .NET compilation
//! diagnostics) gate the format; binder-level errors are not raised here.

use std::path::{Path, PathBuf};
use std::process::ExitCode;

use easycon_sense::ecs_vision::LabelCatalog;

use crate::cli::FormatArgs;

pub fn run(args: FormatArgs) -> ExitCode {
    let path = PathBuf::from(&args.file);
    if !path.is_file() {
        eprintln!("脚本文件不存在");
        return ExitCode::from(1);
    }

    // Load labels: script directory then application directory (first wins).
    let script_dir = path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or(Path::new("."))
        .to_path_buf();
    let app_dir = std::env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(Path::to_path_buf))
        .unwrap_or_else(|| PathBuf::from("."));
    let catalog = LabelCatalog::scan(&[
        script_dir.join("ImgLabel"),
        script_dir.join("imglabel"),
        app_dir.join("ImgLabel"),
        app_dir.join("imglabel"),
    ]);
    for (name, losing) in &catalog.shadows {
        println!("重复标签:{name}, 路径：{}", losing.display());
    }

    let source = match std::fs::read_to_string(&path) {
        Ok(source) => source,
        Err(error) => {
            eprintln!("错误: {error}");
            return ExitCode::from(1);
        }
    };
    let parsed = easycon_ecs::parse_named(&path.display().to_string(), &source);
    if parsed.has_errors() {
        for diagnostic in &parsed.diagnostics {
            let location = parsed.source.location(diagnostic.span.start);
            eprintln!("line {}: {}", location.line, diagnostic.message);
        }
        return ExitCode::from(1);
    }

    let formatted = easycon_ecs::format_source(&parsed.source, &parsed.tokens);

    if let Some(out) = &args.out {
        if let Err(error) = std::fs::write(out, &formatted) {
            eprintln!("错误: {error}");
            return ExitCode::from(1);
        }
    }
    // .NET Console.Write(formatted): no trailing newline added.
    print!("{formatted}");
    ExitCode::SUCCESS
}
