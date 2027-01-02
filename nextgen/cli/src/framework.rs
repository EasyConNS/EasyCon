//! CLI framework: banner, version, global special cases, exit codes.
//!
//! Aligned to .NET `src/EasyCon2.CLI/Program.cs` (design doc §2.1/§2.2):
//! - banner is printed to stdout before parsing unless `args[0]` is one of the
//!   suppressed commands;
//! - `--version` alone prints the product version and exits 0;
//! - no arguments prints help + "Required command was not provided." and exits 1.

use std::process::ExitCode;

use clap::CommandFactory;

/// Product version, aligned to `src/Directory.Build.props:7` (`--version` output).
pub const VERSION: &str = "1.7.0-rc1";

/// Startup banner (stdout), byte-for-byte from `Program.cs:48-51`.
pub const BANNER: [&str; 4] = [
    "------------------------------------------",
    "----    EasyCon CLI Runner v0.0.1     ----",
    "---- 仅供内部测试，不代表最终发布表现 ----",
    "------------------------------------------",
];

/// Commands whose first token suppresses the banner (`Program.cs:667`).
pub fn banner_suppressed(first: Option<&str>) -> bool {
    matches!(
        first,
        Some("format") | Some("lsp") | Some("--mcp") | Some("labels") | Some("maa") | Some("init")
    )
}

pub fn emit_banner(first: Option<&str>) {
    if !banner_suppressed(first) {
        for line in BANNER {
            println!("{line}");
        }
    }
}

/// Global cases handled before clap parsing. Returns `Some(code)` when handled.
pub fn handle_global(args: &[String]) -> Option<ExitCode> {
    if args.is_empty() {
        let mut cmd = crate::cli::Cli::command();
        let _ = cmd.print_help();
        println!();
        eprintln!("Required command was not provided.");
        return Some(ExitCode::from(1));
    }
    if args[0] == "--version" {
        if args.len() == 1 {
            println!("{VERSION}");
            return Some(ExitCode::SUCCESS);
        }
        eprintln!("--version option cannot be combined with other arguments.");
        return Some(ExitCode::from(1));
    }
    if args[0] == "--mcp" {
        // Deferred milestone (design decision E): MCP mode is not yet implemented.
        eprintln!("--mcp 为延后里程碑（设计决策 E），尚未实现。");
        return Some(ExitCode::from(1));
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn banner_suppression_matches_dotnet() {
        for suppressed in ["format", "lsp", "--mcp", "labels", "maa", "init"] {
            assert!(banner_suppressed(Some(suppressed)), "{suppressed}");
        }
        for shown in ["run", "port", "video", "serve", "--help", "--version"] {
            assert!(!banner_suppressed(Some(shown)), "{shown}");
        }
        assert!(!banner_suppressed(None));
    }

    #[test]
    fn version_literal_matches_dotnet() {
        assert_eq!(VERSION, "1.7.0-rc1");
    }

    #[test]
    fn serve_service_version_matches_cli_product_version() {
        assert_eq!(easycon_web::PRODUCT_VERSION, VERSION);
    }

    #[test]
    fn banner_is_four_lines() {
        assert_eq!(BANNER.len(), 4);
        assert_eq!(BANNER[0].len(), 42);
        assert_eq!(BANNER[3].len(), 42);
        assert!(BANNER[1].contains("EasyCon CLI Runner v0.0.1"));
    }

    #[test]
    fn version_alone_succeeds() {
        let code = handle_global(&["--version".to_owned()]).unwrap();
        assert_eq!(code, ExitCode::SUCCESS);
    }

    #[test]
    fn version_combined_fails() {
        let code = handle_global(&["--version".to_owned(), "run".to_owned()]).unwrap();
        assert_eq!(code, ExitCode::from(1));
    }

    #[test]
    fn no_args_fails() {
        let code = handle_global(&[]).unwrap();
        assert_eq!(code, ExitCode::from(1));
    }

    #[test]
    fn mcp_deferred_fails() {
        let code = handle_global(&["--mcp".to_owned()]).unwrap();
        assert_eq!(code, ExitCode::from(1));
    }

    #[test]
    fn normal_command_not_handled_globally() {
        assert!(handle_global(&["port".to_owned(), "--list".to_owned()]).is_none());
    }
}
