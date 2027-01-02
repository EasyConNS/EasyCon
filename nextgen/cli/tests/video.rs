//! End-to-end `ezcon video` tests (design §3.5). Device enumeration is
//! hardware-dependent; these cover the argument contract and exit codes, which
//! hold on any machine (an empty device list is still a successful listing).

use std::process::{Command, Output};

fn ezcon(args: &[&str]) -> Output {
    Command::new(env!("CARGO_BIN_EXE_ezcon"))
        .args(args)
        .output()
        .expect("spawn ezcon")
}

fn stderr(o: &Output) -> String {
    String::from_utf8_lossy(&o.stderr).into_owned()
}

#[test]
fn without_list_requires_the_flag() {
    let o = ezcon(&["video"]);
    assert_eq!(o.status.code(), Some(1));
    assert!(stderr(&o).contains("请使用 --list 参数列出可用设备"));
}

#[test]
fn list_succeeds_even_with_no_devices() {
    let o = ezcon(&["video", "--list"]);
    assert_eq!(o.status.code(), Some(0), "stderr: {}", stderr(&o));
    // Any device line must follow the .NET shape:
    //   [index] Name [BACKEND/HASH8] (id=…, temporary=true)
    for line in String::from_utf8_lossy(&o.stdout).lines() {
        if line.starts_with('[') {
            assert!(line.contains("] "), "missing index bracket: {line}");
            assert!(line.contains("(id="), "missing id field: {line}");
            assert!(
                line.contains("temporary="),
                "missing temporary field: {line}"
            );
        }
    }
}
