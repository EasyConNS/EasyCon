//! M3 multi-module project parity. Recreates the three `FullChainVerificationTests`
//! fixtures (nested lib dependency, two-import func calls, cross-module structs)
//! on disk and runs them through `run_project`, asserting stdout/events.

use std::path::{Path, PathBuf};

fn temp_root(tag: &str) -> PathBuf {
    let dir = std::env::temp_dir().join(format!("ecs-run-m3-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();
    dir
}

fn write(root: &Path, rel: &str, content: &str) {
    let path = root.join(rel);
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).unwrap();
    }
    std::fs::write(path, content).unwrap();
}

fn run(root: &Path) -> easycon_ecs_run::RunOutput {
    let out = easycon_ecs_run::run_project(&root.join("main.ecs"));
    let _ = std::fs::remove_dir_all(root);
    out
}

#[test]
fn nested_lib_dependency() {
    let root = temp_root("nested");
    write(
        &root,
        "lib/utils.ecs",
        "_scale = 3\nFUNC scale($x:INT):INT\nRETURN $x * _scale\nENDFUNC\n",
    );
    write(
        &root,
        "lib/level.ecs",
        "FUNC level($x:INT):INT\nRETURN scale($x) + 1\nENDFUNC\n",
    );
    write(&root, "main.ecs", "$r = level(4)\nPRINT $r\n");
    let out = run(&root);
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["13"]);
}

#[test]
fn two_imports_func_calls() {
    let root = temp_root("twoimports");
    write(
        &root,
        "lib/answer.ecs",
        "FUNC answer():INT\nRETURN 42\nENDFUNC\n",
    );
    write(
        &root,
        "lib/math.ecs",
        "FUNC add($a:INT, $b:INT):INT\nRETURN $a + $b\nENDFUNC\n",
    );
    write(
        &root,
        "main.ecs",
        "$total = 0\nFOR $i = 1 TO 5\n$total = add($total, answer())\nNEXT\nPRINT $total\nPRINT add(answer(), 1)\n",
    );
    let out = run(&root);
    assert_eq!(out.error, None);
    // PRINT add(...) is a raw line (literal), matching the .NET golden.
    assert_eq!(out.stdout, vec!["210", "add(answer(), 1)"]);
}

#[test]
fn nested_struct_cross_module() {
    let root = temp_root("struct");
    write(
        &root,
        "lib/geo.ecs",
        "STRUCT Item\n$v:INT\nEND\nSTRUCT Box\n$it:Item\n$n:INT\nEND\nFUNC make():Box\n$b = Box{}\n$b.it.v = 41\n$b.n = 9\nRETURN $b\nENDFUNC\nFUNC getv($b:Box):INT\nRETURN $b.it.v\nENDFUNC\n",
    );
    write(
        &root,
        "main.ecs",
        "$o = make()\n$r = getv($o)\nPRINT $r\n$w = $o.n\nPRINT $w\n",
    );
    let out = run(&root);
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["41", "9"]);
}

#[test]
fn explicit_import_and_missing_target() {
    let root = temp_root("explicit");
    write(
        &root,
        "sub/helper.ecs",
        "FUNC twice($x:INT):INT\nRETURN $x * 2\nENDFUNC\n",
    );
    write(
        &root,
        "main.ecs",
        "IMPORT \"sub/helper.ecs\"\n$r = twice(21)\nPRINT $r\n",
    );
    let out = run(&root);
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["42"]);

    let bad = temp_root("missing");
    write(&bad, "main.ecs", "IMPORT \"nope.ecs\"\nPRINT 1\n");
    let out = run(&bad);
    assert!(out.error.is_some(), "missing import must fail loudly");
    assert!(out.error.unwrap().contains("ECX0113"));
}
