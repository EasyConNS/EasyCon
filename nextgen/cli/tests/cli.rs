//! End-to-end tests driving the real `ezcon` binary: banner, version, exit codes,
//! help suppression and the `port` command (design §2.1/§2.2/§3.5).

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

const BANNER_FIRST: &str = "------------------------------------------";
const BANNER_TITLE: &str = "----    EasyCon CLI Runner v0.0.1     ----";

#[test]
fn version_prints_banner_and_product_version() {
    let o = ezcon(&["--version"]);
    assert_eq!(o.status.code(), Some(0));
    let out = stdout(&o);
    assert!(out.starts_with(BANNER_FIRST), "banner first: {out:?}");
    assert!(out.contains(BANNER_TITLE));
    assert!(out.contains("1.7.0-rc1"));
}

#[test]
fn version_combined_with_other_args_fails() {
    let o = ezcon(&["--version", "run"]);
    assert_eq!(o.status.code(), Some(1));
    assert!(stderr(&o).contains("cannot be combined"));
}

#[test]
fn no_args_prints_help_and_required_command_error() {
    let o = ezcon(&[]);
    assert_eq!(o.status.code(), Some(1));
    assert!(stdout(&o).contains(BANNER_FIRST));
    assert!(stdout(&o).contains("Usage: ezcon"));
    assert!(stderr(&o).contains("Required command was not provided."));
}

#[test]
fn help_shows_banner_and_all_subcommands() {
    let o = ezcon(&["--help"]);
    assert_eq!(o.status.code(), Some(0));
    let out = stdout(&o);
    assert!(out.contains(BANNER_FIRST));
    for cmd in [
        "run", "port", "video", "format", "compile", "agent", "labels", "serve", "init",
    ] {
        assert!(out.contains(cmd), "help lists {cmd}: {out}");
    }
    for cmd in ["lsp", "flow"] {
        assert!(!out.contains(cmd), "help hides removed {cmd}: {out}");
    }
}

#[test]
fn format_help_suppresses_banner() {
    let o = ezcon(&["format", "--help"]);
    assert_eq!(o.status.code(), Some(0));
    assert!(
        !stdout(&o).contains(BANNER_TITLE),
        "banner suppressed for format"
    );
}

#[test]
fn port_without_list_fails_with_validator_message() {
    let o = ezcon(&["port"]);
    assert_eq!(o.status.code(), Some(1));
    assert!(stderr(&o).contains("请使用 --list 参数列出可用端口"));
}

#[test]
fn port_list_succeeds_and_prints_banner() {
    let o = ezcon(&["port", "--list"]);
    assert_eq!(o.status.code(), Some(0));
    assert!(stdout(&o).starts_with(BANNER_FIRST));
}

/// Port names are the non-banner stdout lines (banner rows start with `----`).
fn port_names(o: &Output) -> Vec<String> {
    stdout(o)
        .lines()
        .filter(|line| !line.is_empty() && !line.starts_with("----"))
        .map(str::to_owned)
        .collect()
}

#[test]
fn port_list_all_succeeds_and_prints_banner() {
    let o = ezcon(&["port", "--list", "--all"]);
    assert_eq!(o.status.code(), Some(0));
    assert!(stdout(&o).starts_with(BANNER_FIRST));
}

#[test]
fn port_default_list_filters_to_a_subset_of_all() {
    let default = ezcon(&["port", "--list"]);
    let all = ezcon(&["port", "--list", "--all"]);
    assert_eq!(default.status.code(), Some(0));
    assert_eq!(all.status.code(), Some(0));
    let default_names = port_names(&default);
    let all_names = port_names(&all);
    // Default hides phantom ports: it is a subset of --all and never larger.
    assert!(default_names.len() <= all_names.len());
    for name in &default_names {
        assert!(
            all_names.contains(name),
            "default port {name} missing from --all"
        );
    }
}

#[test]
fn unknown_command_fails() {
    let o = ezcon(&["definitely-not-a-command"]);
    assert_eq!(o.status.code(), Some(1));
}

#[test]
fn unimplemented_command_reports_milestone() {
    // `agent` is still a deferred milestone.
    let o = ezcon(&["agent"]);
    assert_eq!(o.status.code(), Some(1));
    assert!(stderr(&o).contains("尚未实现"));
    assert!(stderr(&o).contains("延后（决策 E）"));
}
