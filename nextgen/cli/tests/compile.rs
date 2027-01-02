//! End-to-end tests for `ezcon compile` (VMN1 byte output) and cross-side parity
//! with the .NET CLI on decompiled `.scs` scripts when `psc_decompiler` is present.

use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Command, Output};

fn ezcon(args: &[&str]) -> Output {
    Command::new(env!("CARGO_BIN_EXE_ezcon"))
        .args(args)
        .output()
        .expect("spawn ezcon")
}

struct TempDir(PathBuf);

impl TempDir {
    fn new(tag: &str) -> Self {
        let p = std::env::temp_dir().join(format!(
            "ezcon-compile-{tag}-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        fs::create_dir_all(&p).unwrap();
        Self(p)
    }
}

impl Drop for TempDir {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

#[test]
fn compile_writes_vmn_matching_library_and_default_extension() {
    let dir = TempDir::new("lib");
    let src_path = dir.0.join("demo.ecs");
    let src = "FOR 2\n    A 50\nNEXT\nWAIT 100\nRETURN 0\n";
    fs::write(&src_path, src).unwrap();

    let out = ezcon(&["compile", src_path.to_str().unwrap()]);
    assert!(out.status.success(), "compile failed: {:?}", out);
    let default_vmn = dir.0.join("demo.vmn");
    assert!(default_vmn.exists(), "default .vmn not created");
    let bytes = fs::read(&default_vmn).unwrap();
    assert_eq!(bytes, easycon_ecs_run::compile_vmn(src).unwrap());
    assert_eq!(&bytes[0..2], &(bytes.len() as u16 - 8).to_le_bytes());

    let custom = dir.0.join("custom.bin");
    let out2 = ezcon(&[
        "compile",
        src_path.to_str().unwrap(),
        "-o",
        custom.to_str().unwrap(),
    ]);
    assert!(out2.status.success());
    assert_eq!(fs::read(&custom).unwrap(), bytes);
}

#[test]
fn compile_rejects_unsupported_script_without_output_and_bad_path() {
    let dir = TempDir::new("err");
    let bad_path = dir.0.join("bad.ecs");
    fs::write(&bad_path, "RETURN \"hello\"\n").unwrap();

    let out = ezcon(&["compile", bad_path.to_str().unwrap()]);
    assert_eq!(out.status.code(), Some(1));
    assert!(!dir.0.join("bad.vmn").exists());

    let missing = dir.0.join("missing.ecs");
    let out2 = ezcon(&["compile", missing.to_str().unwrap()]);
    assert_eq!(out2.status.code(), Some(1));
}

fn run_cmd(program: &str, args: &[&str]) -> std::io::Result<Output> {
    Command::new(program).args(args).output()
}

#[test]
fn cross_cli_matches_dotnet_ezcon_on_decompiled_scs() {
    let repo_root = Path::new(env!("CARGO_MANIFEST_DIR"))
        .parent()
        .and_then(Path::parent)
        .expect("workspace root")
        .parent()
        .expect("repo root")
        .to_path_buf();
    let psc_dir = repo_root.parent().map(|p| p.join("psc_decompiler"));
    let Some(psc_dir) = psc_dir.filter(|p| p.is_dir()) else {
        eprintln!("skip: sibling psc_decompiler directory not present");
        return;
    };
    let decomp = ["target/release/psc_decomp", "target/debug/psc_decomp"]
        .iter()
        .map(|rel| psc_dir.join(rel))
        .find(|p| p.is_file())
        .expect("psc_decomp binary built");

    // Locate or build the .NET CLI.
    let mut net_dll = ["Debug", "Release"]
        .iter()
        .map(|cfg| {
            repo_root.join(format!(
                "src/EasyCon2.CLI/bin/{cfg}/net10.0/EasyCon2.CLI.dll"
            ))
        })
        .find(|p| p.is_file());
    if net_dll.is_none() {
        let proj = repo_root.join("src/EasyCon2.CLI/EasyCon2.CLI.csproj");
        let _ = run_cmd(
            "dotnet",
            &["build", proj.to_str().unwrap(), "--nologo", "-v", "q"],
        );
        net_dll = Some(repo_root.join("src/EasyCon2.CLI/bin/Debug/net10.0/EasyCon2.CLI.dll"));
    }
    let net_dll = net_dll.unwrap();
    assert!(
        net_dll.is_file(),
        ".NET CLI dll missing: {}",
        net_dll.display()
    );

    let dir = TempDir::new("parity");
    for fixture in ["人森自动喂饭.scs", "火叶邮件复制.scs"] {
        let scs = psc_dir.join("tests/fixtures").join(fixture);
        assert!(scs.is_file(), "missing fixture {}", scs.display());
        let ecs = dir.0.join(format!("{fixture}.ecs"));
        let dec = run_cmd(
            decomp.to_str().unwrap(),
            &[scs.to_str().unwrap(), "-o", ecs.to_str().unwrap()],
        )
        .expect("run psc_decomp");
        assert!(dec.status.success(), "decomp failed: {dec:?}");

        let net_vmn = dir.0.join(format!("net_{fixture}.vmn"));
        let rust_vmn = dir.0.join(format!("rust_{fixture}.vmn"));

        let net = run_cmd(
            "dotnet",
            &[
                "exec",
                net_dll.to_str().unwrap(),
                "compile",
                ecs.to_str().unwrap(),
                "-o",
                net_vmn.to_str().unwrap(),
            ],
        )
        .expect("run .NET CLI");
        assert!(net.status.success(), ".NET compile failed: {net:?}");

        let rust = run_cmd(
            env!("CARGO_BIN_EXE_ezcon"),
            &[
                "compile",
                ecs.to_str().unwrap(),
                "-o",
                rust_vmn.to_str().unwrap(),
            ],
        )
        .expect("run Rust CLI");
        assert!(rust.status.success(), "Rust compile failed: {rust:?}");

        assert_eq!(
            fs::read(&net_vmn).unwrap(),
            fs::read(&rust_vmn).unwrap(),
            "byte mismatch for {fixture}"
        );
    }
}
