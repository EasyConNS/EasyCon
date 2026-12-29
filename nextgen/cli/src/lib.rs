//! `easycon-cli` — the `ezcon` command-line front end.
//!
//! Re-implements the .NET `ezcon` CLI (design doc `docs/design/rust-ezcon-design.md`).
//! Global behavior (banner / version / exit codes) is aligned to
//! `src/EasyCon2.CLI/Program.cs`; subcommand parsing uses clap (decision F2).

pub mod cli;
pub mod commands;
pub mod framework;

use std::process::ExitCode;

use clap::Parser;

/// Entry point shared by the `ezcon` binary and integration tests.
pub fn run(args: Vec<String>) -> ExitCode {
    framework::emit_banner(args.first().map(String::as_str));
    if let Some(code) = framework::handle_global(&args) {
        return code;
    }
    let parsed =
        cli::Cli::try_parse_from(std::iter::once("ezcon".to_owned()).chain(args.iter().cloned()));
    match parsed {
        Ok(cli) => commands::dispatch(cli),
        Err(err) => {
            let _ = err.print();
            // .NET exits 1 on parse/validation errors, 0 on help/version display.
            if err.use_stderr() {
                ExitCode::from(1)
            } else {
                ExitCode::SUCCESS
            }
        }
    }
}
