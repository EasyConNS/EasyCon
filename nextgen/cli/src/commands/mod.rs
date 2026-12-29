//! Subcommand dispatch. Each handler returns a process exit code aligned to the
//! .NET CLI (design §2.2 / §3). Commands land milestone by milestone; until then
//! they report a clear "not yet implemented" and exit 1.

pub mod compile;
pub mod format;
pub mod init;
pub mod labels;
pub mod port;
pub mod run;
pub mod serve;
pub mod video;

use std::process::ExitCode;

use crate::cli::{Cli, Command};

pub fn dispatch(cli: Cli) -> ExitCode {
    match cli.command {
        Command::Port(args) => port::run(args),
        Command::Run(args) => run::run(args),
        Command::Video(args) => video::run(args),
        Command::Format(args) => format::run(args),
        Command::Compile(args) => compile::run(args),
        Command::Lsp(_) => pending("lsp", "M6"),
        Command::Agent(_) => pending("agent", "延后（决策 E）"),
        Command::Flow(_) => pending("flow", "M7"),
        Command::Labels(args) => labels::run(args),
        Command::Serve(args) => serve::run(args),
        Command::Init(args) => init::run(args),
    }
}

fn pending(name: &str, milestone: &str) -> ExitCode {
    eprintln!("命令 '{name}' 尚未实现（里程碑 {milestone}）。");
    ExitCode::from(1)
}
