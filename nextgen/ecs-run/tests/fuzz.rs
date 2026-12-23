//! M5 differential fuzz: deterministic pseudo-random pure-subset programs must
//! produce identical events on the PC TreeWalk and the C99 lean VM (the only
//! MCU bytecode executor). PRINT is elided from MCU bytecode, so each final
//! value is surfaced via a WAIT event. Exercises codegen control flow (jumps,
//! loops, calls, short-circuit) where divergence bugs hide. No external deps; a
//! small LCG drives generation.

mod common;

struct Rng(u64);

impl Rng {
    fn next(&mut self) -> u64 {
        // Numerical Recipes LCG.
        self.0 = self
            .0
            .wrapping_mul(6364136223846793005)
            .wrapping_add(1442695040888963407);
        self.0 >> 33
    }
    fn below(&mut self, n: u64) -> u64 {
        self.next() % n
    }
    fn pick<'a, T>(&mut self, xs: &'a [T]) -> &'a T {
        &xs[self.below(xs.len() as u64) as usize]
    }
}

const VARS: &[&str] = &["$a", "$b", "$c"];

fn expr(r: &mut Rng, depth: u32) -> String {
    if depth == 0 || r.below(3) == 0 {
        return match r.below(3) {
            0 => r.pick(VARS).to_string(),
            1 => format!("{}", r.below(9)),
            _ => format!("_K{}", r.below(3)),
        };
    }
    match r.below(6) {
        0 => format!("({} + {})", expr(r, depth - 1), expr(r, depth - 1)),
        1 => format!("({} - {})", expr(r, depth - 1), expr(r, depth - 1)),
        2 => format!("({} * {})", expr(r, depth - 1), expr(r, depth - 1)),
        3 => format!("({} \\ 2)", expr(r, depth - 1)),
        4 => format!("({} % 3)", expr(r, depth - 1)),
        _ => format!("(-{})", expr(r, depth - 1)),
    }
}

fn cond(r: &mut Rng, depth: u32) -> String {
    let atom = |r: &mut Rng| {
        let op = *r.pick(&["<", "<=", ">", ">=", "==", "!="]);
        format!("{} {op} {}", expr(r, depth), expr(r, depth))
    };
    match r.below(4) {
        0 => atom(r),
        1 => format!("({} and {})", atom(r), atom(r)),
        2 => format!("({} or {})", atom(r), atom(r)),
        _ => format!("(not ({}))", atom(r)),
    }
}

fn stmt(r: &mut Rng, depth: u32, out: &mut String, indent: usize) {
    let pad = "    ".repeat(indent);
    let kind = if depth == 0 { r.below(2) } else { r.below(6) };
    match kind {
        0 | 1 => {
            let v = r.pick(VARS);
            out.push_str(&format!("{pad}{v} = {}\n", expr(r, 2)));
        }
        2 => {
            let n = 1 + r.below(4);
            // Distinct loop variable per nesting depth: reusing one counter in
            // nested FORs is a genuine infinite loop in .NET/MCU alike.
            out.push_str(&format!("{pad}FOR $i{depth} = 1 TO {n}\n"));
            stmt(r, depth - 1, out, indent + 1);
            stmt(r, depth - 1, out, indent + 1);
            out.push_str(&format!("{pad}NEXT\n"));
        }
        3 => {
            out.push_str(&format!("{pad}IF {}\n", cond(r, 1)));
            stmt(r, depth - 1, out, indent + 1);
            out.push_str(&format!("{pad}ELSE\n"));
            stmt(r, depth - 1, out, indent + 1);
            out.push_str(&format!("{pad}ENDIF\n"));
        }
        4 => {
            // Bounded WHILE: a fresh counter counts down to guarantee termination.
            let n = 1 + r.below(4);
            out.push_str(&format!("{pad}$w{depth} = {n}\n"));
            out.push_str(&format!("{pad}WHILE $w{depth} > 0\n"));
            stmt(r, depth - 1, out, indent + 1);
            out.push_str(&format!("{pad}$w{depth} -= 1\n"));
            out.push_str(&format!("{pad}END\n"));
        }
        _ => {
            let v = r.pick(VARS);
            out.push_str(&format!("{pad}{v} = mix({})\n", expr(r, 1)));
        }
    }
}

fn program(seed: u64) -> String {
    let mut r = Rng(seed);
    let mut s = String::from("_K0 = 2\n_K1 = 3\n_K2 = 5\n");
    s.push_str("FUNC mix($x):INT\nIF $x < 0\nRETURN 0 - $x\nENDIF\nRETURN $x + 1\nENDFUNC\n");
    for v in VARS {
        s.push_str(&format!("{v} = {}\n", r.below(7)));
    }
    let n = 3 + r.below(5);
    for _ in 0..n {
        stmt(&mut r, 2, &mut s, 0);
    }
    for v in VARS {
        s.push_str(&format!("WAIT {v}\n"));
    }
    s
}

#[test]
fn c_vm_fuzz_zero_divergence() {
    let work = std::env::temp_dir().join(format!("ecs-cfuzz-{}", std::process::id()));
    std::fs::create_dir_all(&work).unwrap();
    let bin = common::build_c_vm(&work);
    let mut checked = 0;
    for seed in 0..400u64 {
        let src = program(seed * 7919 + 13);
        let pc = easycon_ecs_run::run(&src);
        assert_eq!(pc.error, None, "seed {seed}: PC error {:?}", pc.error);
        let c = common::run_c(&bin, &work, &format!("s{seed}"), &src);
        assert_eq!(
            pc.events, c.events,
            "seed {seed}: C-vs-PC divergence\npc={:?}\nc={:?}\n{src}",
            pc.events, c.events
        );
        checked += 1;
    }
    let _ = std::fs::remove_dir_all(&work);
    assert_eq!(checked, 400);
}
