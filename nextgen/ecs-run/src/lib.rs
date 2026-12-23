//! `easycon-ecs-run`: PC TreeWalk execution of ECS scripts + MCU lean bytecode
//! compilation.
//!
//! Consumes the [`easycon_ecs`] front end (`ParseResult`). The PC path
//! interprets the AST directly — no bytecode, no SSA. The MCU path compiles
//! the pure subset to the ECL2 lean wire format ([`compile_mcu_bytes`]); the
//! C99 VM in `native/ecs_lean.c` is the only bytecode executor, differential-
//! tested against the PC TreeWalk. It is also the MCU port target: firmware
//! will load an image from a dedicated flash block and execute it there.
//!
//! Unsupported constructs return a runtime error rather than being silently
//! mis-executed; the capability gate ([`check_mcu`]) rejects PC-only scripts at
//! compile time.

mod caps;
mod codegen;
mod encode;
mod host;
mod interp;
mod keys;
mod lean;
mod modules;
mod opt;
mod platform;
mod tailcall;
mod value;
mod vision;

#[cfg(test)]
mod vision_tests;

pub use caps::{McuCheck, check_mcu};
pub use encode::{decode, encode};
pub use host::Host;
pub use lean::{CompileError, FuncCode, Image, Op, syscall};
pub use modules::{Module, load_project};
pub use opt::{OptimizeOptions, optimize_unit, optimize_units};
pub use value::Value;
pub use vision::VisionPort;

/// Result of running a script.
#[derive(Debug, Default)]
pub struct RunOutput {
    /// `PRINT` output lines, in order.
    pub stdout: Vec<String>,
    /// `ALERT` messages, in order.
    pub alerts: Vec<String>,
    /// Pad/wait events in golden group order (KEY..BEEP).
    pub events: Vec<String>,
    /// Parse or runtime error, if any.
    pub error: Option<String>,
}

/// Parses and runs `source`.
pub fn run(source: &str) -> RunOutput {
    run_named(source, "<eval>")
}

/// Parses and runs `source` under a display name (used in diagnostics).
pub fn run_named(source: &str, name: &str) -> RunOutput {
    run_named_with_options(source, name, &OptimizeOptions::default())
}

/// Like [`run_named`] with explicit optimization options (used by the opt-on/off
/// equivalence harness).
pub fn run_named_with_options(source: &str, name: &str, opts: &OptimizeOptions) -> RunOutput {
    let parsed = easycon_ecs::parse_named(name, source);
    if parsed.has_errors() {
        return RunOutput {
            error: Some(parsed.render_diagnostics()),
            ..RunOutput::default()
        };
    }
    let unit = opt::optimize_unit(&parsed.unit, opts);
    let mut host = Host::new();
    let mut interp = interp::Interp::new(&mut host);
    interp.set_tail_recursion(opts.tre_enabled());
    let error = interp.exec_unit(&unit.statements).err();
    let events = host.grouped_events();
    RunOutput {
        stdout: host.stdout,
        alerts: host.alerts,
        events,
        error,
    }
}

/// Discovers, parses and runs a multi-module project rooted at `main_path`
/// (M3). Modules are merged into one environment and run in compile order.
pub fn run_project(main_path: &std::path::Path) -> RunOutput {
    let modules = match modules::load_project(main_path) {
        Ok(m) => m,
        Err(e) => {
            return RunOutput {
                error: Some(e),
                ..RunOutput::default()
            };
        }
    };
    let units: Vec<&easycon_ecs::Unit> = modules.iter().map(|m| &m.unit).collect();
    let folded = opt::optimize_units(&units, &OptimizeOptions::default());
    let units: Vec<&easycon_ecs::Unit> = folded.iter().collect();
    let mut host = Host::new();
    let mut interp = interp::Interp::new(&mut host);
    interp.set_tail_recursion(OptimizeOptions::default().tre_enabled());
    let error = interp.exec_project(&units).err();
    let events = host.grouped_events();
    RunOutput {
        stdout: host.stdout,
        alerts: host.alerts,
        events,
        error,
    }
}

/// Compiles a single script to the MCU lean image (M4). The capability gate
/// rejects PC-only scripts with a [`CompileError`].
pub fn compile_mcu(source: &str) -> Result<Image, CompileError> {
    compile_mcu_with_options(source, &OptimizeOptions::default())
}

/// Like [`compile_mcu`] with explicit optimization options.
pub fn compile_mcu_with_options(
    source: &str,
    opts: &OptimizeOptions,
) -> Result<Image, CompileError> {
    let parsed = easycon_ecs::parse(source);
    if parsed.has_errors() {
        return Err(CompileError(parsed.render_diagnostics()));
    }
    let unit = opt::optimize_unit(&parsed.unit, opts);
    codegen::compile(&[&unit], opts.tre_enabled())
}

/// Compiles a script to the MCU lean **wire bytes** (M4 native stage). This is
/// the image the C99 lean VM loads; its length is the MCU ROM footprint.
pub fn compile_mcu_bytes(source: &str) -> Result<Vec<u8>, CompileError> {
    Ok(encode::encode(&compile_mcu(source)?))
}

/// Compiles to wire bytes and enforces a ROM budget (M5). Returns an error if
/// the encoded image exceeds `max_bytes` (the MCU program-slot capacity).
pub fn compile_mcu_bytes_budget(source: &str, max_bytes: usize) -> Result<Vec<u8>, CompileError> {
    let bytes = compile_mcu_bytes(source)?;
    if bytes.len() > max_bytes {
        return Err(CompileError(format!(
            "MCU image {} bytes exceeds budget of {max_bytes} bytes",
            bytes.len()
        )));
    }
    Ok(bytes)
}

/// Compiles a multi-module project to MCU lean wire bytes (M4 linker merge).
pub fn compile_project_mcu_bytes(main_path: &std::path::Path) -> Result<Vec<u8>, String> {
    let modules = modules::load_project(main_path)?;
    let units: Vec<&easycon_ecs::Unit> = modules.iter().map(|m| &m.unit).collect();
    let folded = opt::optimize_units(&units, &OptimizeOptions::default());
    let units: Vec<&easycon_ecs::Unit> = folded.iter().collect();
    let image =
        codegen::compile(&units, OptimizeOptions::default().tre_enabled()).map_err(|e| e.0)?;
    Ok(encode::encode(&image))
}
