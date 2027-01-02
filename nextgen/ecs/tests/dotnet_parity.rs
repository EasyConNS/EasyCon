//! Differential cases captured from the .NET front end
//! (`src/EasyCon.Script/Syntax`), used as a regression contract.
//!
//! Each entry is a snippet plus whether `SyntaxTree.Parse` reports an error.
//! Only snippets whose outcome does not depend on the file system are listed
//! (`IMPORT` is checked by the host, not by this crate).
//!
//! Deliberate supersets are *not* listed here: this crate accepts
//! `greet("a", "b")` and `CALL f()` as statement calls and `WAIT(ms)`, all of
//! which the .NET front end rejects. See `README.md` for the full list.

mod common;

use easycon_ecs::parse;

const ACCEPTED: &[&str] = &[
    "$a.b = 1",
    "A DOWN",
    "LS 45",
    "$a = 1 + 2 * 3",
    "$a = not $b",
    "$a = -1",
    "RETURN",
    "BREAK 0",
    "STRUCT S\n$f:INT[3]\nEND",
    "$f:INT[3]",
    "FUNC f\nEND",
    "FUNC f($a)\nEND",
    "$a = 1\n\n\n$b = 2",
    "WHILE 1\nBREAK\nEND",
    "UNTIL 0\nEND",
    "IF 1\nELSE\nENDIF",
    "EXTERN FUNC f() FROM \"x\"",
    "    PRINT $a",
    "PRINT $a\nPRINT $b",
    "print $a",
    "alert hi",
    "$a = \"x\" & \"y\"",
    "$a = []STRING",
    "#comment",
    "$a = 1 # c\n$a = 2",
    "$a = 1.5",
    "$$a = 1",
    "$a = @label",
    "$a = @label[0]",
    "$字符 = \"hi\"",
    "A",
    "a",
    "ls up",
    "Not true",
    "$a = \"tab\\t\"",
    "$a = 'single'",
    "FOR $i = 0 TO 2\nIF $i = 1\nCONTINUE\nENDIF\nNEXT",
    "STRUCT S\nEND",
    "STRUCT S\n$f:INT\n$g:STRING[2]\nEND",
    "FUNC f($a:INT[]):STRING[]\nRETURN $a\nENDFUNC",
    "CALL f",
    "call F",
    "Wait 5",
    "WAIT $x",
    "FOR $i = 0 TO 2 STEP 1\nNEXT",
];

const REJECTED: &[&str] = &[
    "$a = \"abc",
    "ELIF 1",
    "IF 1\nELSE\nELIF 2\nENDIF",
    "IF 1\nELSE\nELSE\nENDIF",
    "$a.IF = 1",
    "PRINT",
    "A B",
    "-5",
    "$a[1:2]",
    "$a = [1, $x]",
    "END",
    "STRUCT S\n$a:INT[]\nEND",
    "FUNC f(1)\nEND",
    "$a = $b ? 1 : 2",
    "IF 1\nELSE",
    "NEXT",
    "ENDFUNC",
    "ENDIF",
    "ELSE",
    "FUNC f()\nEXTERN FUNC g() FROM \"x\"\nENDFUNC",
    "// comment",
    "1.5",
    "$a = .5",
    "$a = 1..2",
    "@label",
    "字符 = 1",
    "Ls Up",
    "TRUE",
    "true",
    "'abc",
    "IF $a = 1 ELSE",
];

#[test]
fn dotnet_accepted_snippets_still_parse() {
    for code in ACCEPTED {
        let result = parse(code);
        assert!(
            !result.has_errors(),
            "{code:?} must parse, got:\n{}",
            result.render_diagnostics()
        );
    }
}

#[test]
fn dotnet_rejected_snippets_still_fail() {
    for code in REJECTED {
        let result = parse(code);
        assert!(
            result.has_errors(),
            "{code:?} must be rejected, but it parsed cleanly"
        );
    }
}
