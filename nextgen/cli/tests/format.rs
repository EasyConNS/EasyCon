//! End-to-end `ezcon format` tests (design §3.5; user direction m01518/m01550).
//! The formatter is whitespace-only: it normalizes indentation (4 spaces per
//! block level) and separates `not` from its operand, preserving every line's
//! content and all comments verbatim so the output still compiles. No device is
//! connected and the startup banner is suppressed.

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

/// Write `script` to a unique temp file and return its path.
fn script_file(name: &str, script: &str) -> PathBuf {
    let dir = std::env::temp_dir().join(format!("ezcon_format_test_{name}_{}", std::process::id()));
    std::fs::create_dir_all(&dir).expect("create temp dir");
    let path = dir.join("main.ecs");
    std::fs::write(&path, script).expect("write script");
    path
}

#[test]
fn missing_file_reports_literal_and_exit_one() {
    let o = ezcon(&["format", "/nonexistent/ezcon_format_missing.ecs"]);
    assert_eq!(o.status.code(), Some(1));
    assert!(stderr(&o).contains("脚本文件不存在"));
}

#[test]
fn normalizes_indentation_but_preserves_content_verbatim() {
    // Messy indentation is normalized; expression spacing (`$x=1`, `$x>0`) and
    // keyword spellings are preserved exactly as written.
    let path = script_file(
        "nested",
        "$x=1\nIF $x>0\nA 50\nFOR 3\nB\nNEXT\nELSE\nX\nENDIF\nFUNC foo($a: INT): INT\nRETURN $a+1\nENDFUNC\nPRINT \"hi\"\n",
    );
    let o = ezcon(&["format", path.to_str().unwrap()]);
    assert_eq!(o.status.code(), Some(0), "stderr: {}", stderr(&o));
    let expected = concat!(
        "$x=1\n",
        "IF $x>0\n",
        "    A 50\n",
        "    FOR 3\n",
        "        B\n",
        "    NEXT\n",
        "ELSE\n",
        "    X\n",
        "ENDIF\n",
        "FUNC foo($a: INT): INT\n",
        "    RETURN $a+1\n",
        "ENDFUNC\n",
        "PRINT \"hi\"",
    );
    assert_eq!(stdout(&o), expected);
}

#[test]
fn banner_is_suppressed_for_format() {
    let path = script_file("banner", "A 50\n");
    let o = ezcon(&["format", path.to_str().unwrap()]);
    assert_eq!(o.status.code(), Some(0));
    assert!(
        !stdout(&o).contains("EasyCon"),
        "banner leaked: {}",
        stdout(&o)
    );
    assert_eq!(stdout(&o), "A 50");
}

#[test]
fn parse_error_reports_line_and_exit_one() {
    let path = script_file("bad", "IF $x\n");
    let o = ezcon(&["format", path.to_str().unwrap()]);
    assert_eq!(o.status.code(), Some(1));
    assert!(stderr(&o).contains("line 1:"), "stderr: {}", stderr(&o));
}

#[test]
fn dash_o_writes_file_and_still_prints() {
    let path = script_file("dasho", "$x=1\nA\n");
    let out = path.with_file_name("out.ecs");
    let o = ezcon(&[
        "format",
        path.to_str().unwrap(),
        "-o",
        out.to_str().unwrap(),
    ]);
    assert_eq!(o.status.code(), Some(0), "stderr: {}", stderr(&o));
    assert_eq!(stdout(&o), "$x=1\nA");
    let written = std::fs::read_to_string(&out).expect("read -o output");
    assert_eq!(written, "$x=1\nA");
}

#[test]
fn preserves_all_comments_including_elif_else_terminator() {
    let path = script_file(
        "comments",
        "IF $x>0 # if c\nA # a c\nELIF $x<0 # elif c\nB\nELSE # else c\nX\nENDIF # end c\n# standalone\n",
    );
    let o = ezcon(&["format", path.to_str().unwrap()]);
    assert_eq!(o.status.code(), Some(0), "stderr: {}", stderr(&o));
    let expected = concat!(
        "IF $x>0 # if c\n",
        "    A # a c\n",
        "ELIF $x<0 # elif c\n",
        "    B\n",
        "ELSE # else c\n",
        "    X\n",
        "ENDIF # end c\n",
        "# standalone",
    );
    assert_eq!(stdout(&o), expected);
}

#[test]
fn not_operator_gets_space_and_output_still_compiles() {
    let path = script_file("not", "IF not$x\nA\nENDIF\n");
    let o = ezcon(&["format", path.to_str().unwrap()]);
    assert_eq!(o.status.code(), Some(0), "stderr: {}", stderr(&o));
    assert_eq!(stdout(&o), "IF not $x\n    A\nENDIF");
    // Re-formatting the output must succeed (it still parses/compiles).
    let again = script_file("not2", &stdout(&o));
    let second = ezcon(&["format", again.to_str().unwrap()]);
    assert_eq!(second.status.code(), Some(0), "stderr: {}", stderr(&second));
    assert_eq!(stdout(&o), stdout(&second));
}

#[test]
fn format_is_idempotent() {
    let path = script_file("idem", "$x=1\nIF $x>0\nA 50\nENDIF\n");
    let first = ezcon(&["format", path.to_str().unwrap()]);
    assert_eq!(first.status.code(), Some(0));
    let again = script_file("idem2", &stdout(&first));
    let second = ezcon(&["format", again.to_str().unwrap()]);
    assert_eq!(second.status.code(), Some(0));
    assert_eq!(stdout(&first), stdout(&second));
}

#[test]
fn uppercases_keywords_end_to_end() {
    let path = script_file(
        "kwcase",
        "if $x>0\na 50 # press\nfor 3\nb\nnext\nelse\nx\nendif\nls up\nfunc f()\nreturn 1\nendfunc\n",
    );
    let o = ezcon(&["format", path.to_str().unwrap()]);
    assert_eq!(o.status.code(), Some(0), "stderr: {}", stderr(&o));
    let expected = concat!(
        "IF $x>0\n",
        "    A 50 # press\n",
        "    FOR 3\n",
        "        B\n",
        "    NEXT\n",
        "ELSE\n",
        "    X\n",
        "ENDIF\n",
        "LS UP\n",
        "FUNC f()\n",
        "    RETURN 1\n",
        "ENDFUNC",
    );
    assert_eq!(stdout(&o), expected);
}
