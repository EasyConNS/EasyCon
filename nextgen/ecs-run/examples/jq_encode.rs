//! stdlib native holes on the PC interpreter: JQ (JSON path query) and ENCODE
//! (byte-array → text). Both are PC-only (MCU-unavailable); see tests/stdlib_holes.rs.
//! ECS strings use single-quote delimiters here so the JSON's double quotes need
//! no escaping.
use easycon_ecs_run::run;

fn main() {
    let src = r#"
$r1 = JQ('{"a":1,"b":{"c":2}}', '.b.c')
PRINT $r1
$r2 = ENCODE([72,105], "utf8")
PRINT $r2
$r3 = ENCODE([72,0,105,0], "unicode")
PRINT $r3
$r4 = ENCODE([72,105])
PRINT $r4
"#;
    let out = run(src);
    if let Some(e) = out.error {
        eprintln!("error: {e}");
        std::process::exit(1);
    }
    for line in &out.stdout {
        println!("{line}");
    }
}
