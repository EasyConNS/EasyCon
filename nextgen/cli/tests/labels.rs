//! End-to-end `ezcon labels convert` tests (design §3.5, decision D + labels).
//! Native inventory+validation semantics: no Maa resource is produced; the JSON
//! keeps the .NET `{Published, generation, directory, Report}` shape. Banner is
//! suppressed for `labels`.

use std::path::PathBuf;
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

fn temp_dir(name: &str) -> PathBuf {
    let dir = std::env::temp_dir().join(format!("ezcon_labels_test_{name}_{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).expect("create temp dir");
    dir
}

/// A known-valid `.il` template shipped with the repo examples.
fn example_il() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../examples/capture-match/imglabel/target.il")
}

/// Build an ImgLabel dir containing one valid template copied from the example.
fn valid_imglabel(name: &str) -> PathBuf {
    let root = temp_dir(name);
    let dir = root.join("ImgLabel");
    std::fs::create_dir_all(&dir).expect("create ImgLabel");
    std::fs::copy(example_il(), dir.join("target.il")).expect("copy example .il");
    dir
}

#[test]
fn missing_dir_reports_failure_and_exit_one() {
    let o = ezcon(&["labels", "convert", "/nonexistent/ezcon_labels_dir"]);
    assert_eq!(o.status.code(), Some(1));
    assert!(
        stderr(&o).contains("标签转换失败"),
        "stderr: {}",
        stderr(&o)
    );
}

#[test]
fn valid_dir_publishes_with_report() {
    let dir = valid_imglabel("publish");
    let o = ezcon(&["labels", "convert", dir.to_str().unwrap()]);
    assert_eq!(o.status.code(), Some(0), "stderr: {}", stderr(&o));
    let v: serde_json::Value = serde_json::from_str(&stdout(&o)).expect("JSON output");
    assert_eq!(v["Published"], serde_json::json!(true));
    assert_eq!(v["Report"]["ErrorCount"], serde_json::json!(0));
    assert_eq!(v["Report"]["Selected"], serde_json::json!(1));
    assert_eq!(v["Report"]["Valid"], serde_json::json!(1));
    assert!(v["generation"].is_string());
}

#[test]
fn banner_is_suppressed_for_labels() {
    let dir = valid_imglabel("banner");
    let o = ezcon(&["labels", "convert", dir.to_str().unwrap()]);
    assert!(!stdout(&o).contains("EasyCon CLI Runner"), "banner leaked");
}

#[test]
fn output_writes_native_manifest() {
    let dir = valid_imglabel("manifest");
    let out = dir.with_file_name("derived");
    let o = ezcon(&[
        "labels",
        "convert",
        dir.to_str().unwrap(),
        "--output",
        out.to_str().unwrap(),
    ]);
    assert_eq!(o.status.code(), Some(0), "stderr: {}", stderr(&o));
    let v: serde_json::Value = serde_json::from_str(&stdout(&o)).expect("JSON");
    assert!(v["directory"].is_string(), "directory should be reported");
    let manifest = out.join("catalog.json");
    assert!(manifest.is_file(), "catalog.json not written");
    let m: serde_json::Value =
        serde_json::from_str(&std::fs::read_to_string(&manifest).unwrap()).expect("manifest JSON");
    assert_eq!(m["Selected"], serde_json::json!(1));
}

#[test]
fn invalid_template_fails_publish() {
    let root = temp_dir("invalid");
    let dir = root.join("ImgLabel");
    std::fs::create_dir_all(&dir).unwrap();
    // searchMethod 99 is outside the supported 0..=5 range.
    std::fs::write(
        dir.join("bad.il"),
        r#"{"searchMethod":99,"ImgBase64":"AAAA"}"#,
    )
    .unwrap();
    let o = ezcon(&["labels", "convert", dir.to_str().unwrap()]);
    assert_eq!(o.status.code(), Some(1));
    let v: serde_json::Value = serde_json::from_str(&stdout(&o)).expect("JSON");
    assert_eq!(v["Published"], serde_json::json!(false));
    assert_eq!(v["Report"]["ErrorCount"], serde_json::json!(1));
}

#[test]
fn recursive_inventory_includes_subdirectories() {
    let root = temp_dir("recursive");
    let dir = root.join("ImgLabel");
    let nested = dir.join("nested");
    std::fs::create_dir_all(&nested).unwrap();
    std::fs::copy(example_il(), nested.join("deep.il")).unwrap();

    // Non-recursive: the nested template is not discovered.
    let flat = ezcon(&["labels", "convert", dir.to_str().unwrap()]);
    let fv: serde_json::Value = serde_json::from_str(&stdout(&flat)).unwrap();
    assert_eq!(fv["Report"]["Selected"], serde_json::json!(0));

    // Recursive: it is discovered and validated.
    let rec = ezcon(&["labels", "convert", dir.to_str().unwrap(), "--recursive"]);
    assert_eq!(rec.status.code(), Some(0), "stderr: {}", stderr(&rec));
    let rv: serde_json::Value = serde_json::from_str(&stdout(&rec)).unwrap();
    assert_eq!(rv["Report"]["Selected"], serde_json::json!(1));
    assert_eq!(rv["Published"], serde_json::json!(true));
}
