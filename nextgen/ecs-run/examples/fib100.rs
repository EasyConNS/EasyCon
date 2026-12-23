//! Rust mirror of `examples/fib100.ecs` — the same tail-recursive Fibonacci(100)
//! with `f64` (ECS `DOUBLE`) accumulators. Run with `cargo run --example fib100`.
//!
//! ECS `INT` is i32 and wraps past F(46), so the accumulators are floating point
//! here too; `{}` on f64 is the shortest round-trip decimal, matching the ECS
//! `PRINT` formatting for values ≥ 1e15. The output must equal the ECS run.

fn fib(n: i32, a: f64, b: f64) -> f64 {
    if n <= 0 {
        return a;
    }
    fib(n - 1, b, a + b)
}

fn main() {
    let r = fib(100, 0.0, 1.0);
    println!("{r}");
}
