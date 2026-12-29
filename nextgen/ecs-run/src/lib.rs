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
mod requirements;
mod tailcall;
mod value;
mod vision;

#[cfg(test)]
mod vision_tests;

pub use caps::{McuCheck, check_mcu};
pub use encode::{decode, encode};
pub use host::{Host, HostEffects};
pub use keys::{key_name, stick_name};
pub use lean::{CompileError, FuncCode, Image, Op, syscall};
pub use modules::{Module, load_project};
pub use opt::{OptimizeOptions, optimize_unit, optimize_units};
pub use requirements::{Requirements, analyze};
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
    run_with_host(source, name, opts, Host::new())
}

/// Parses and runs `source` on a caller-configured [`Host`] (live effects and/or
/// vision injected by the workbench). The mock default ([`run`]) uses
/// `Host::new()` (record-only). Events/`PRINT`/`ALERT` are still recorded.
pub fn run_with_host(
    source: &str,
    name: &str,
    opts: &OptimizeOptions,
    mut host: Host,
) -> RunOutput {
    let parsed = easycon_ecs::parse_named(name, source);
    if parsed.has_errors() {
        return RunOutput {
            error: Some(parsed.render_diagnostics()),
            ..RunOutput::default()
        };
    }
    let unit = opt::optimize_unit(&parsed.unit, opts);
    let error = {
        let mut interp = interp::Interp::new(&mut host);
        interp.set_tail_recursion(opts.tre_enabled());
        interp.exec_unit(&unit.statements).err()
    };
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
    run_project_with_host(main_path, &OptimizeOptions::default(), Host::new())
}

/// Like [`run_project`] on a caller-configured [`Host`] (live effects / vision).
pub fn run_project_with_host(
    main_path: &std::path::Path,
    opts: &OptimizeOptions,
    mut host: Host,
) -> RunOutput {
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
    let folded = opt::optimize_units(&units, opts);
    let units: Vec<&easycon_ecs::Unit> = folded.iter().collect();
    let error = {
        let mut interp = interp::Interp::new(&mut host);
        interp.set_tail_recursion(opts.tre_enabled());
        interp.exec_project(&units).err()
    };
    let events = host.grouped_events();
    RunOutput {
        stdout: host.stdout,
        alerts: host.alerts,
        events,
        error,
    }
}

/// Interprets an already-optimized unit on a caller-configured [`Host`].
///
/// The CLI uses this to time the parse / optimize / interpret phases
/// separately (the .NET `解析耗时` / `优化耗时` / `执行耗时` lines), connecting
/// hardware between parse and optimize based on [`analyze`].
pub fn exec_unit(unit: &easycon_ecs::Unit, opts: &OptimizeOptions, mut host: Host) -> RunOutput {
    let error = {
        let mut interp = interp::Interp::new(&mut host);
        interp.set_tail_recursion(opts.tre_enabled());
        interp.exec_unit(&unit.statements).err()
    };
    let events = host.grouped_events();
    RunOutput {
        stdout: host.stdout,
        alerts: host.alerts,
        events,
        error,
    }
}

/// Interprets already-optimized project units on a caller-configured [`Host`].
pub fn exec_project(
    units: &[&easycon_ecs::Unit],
    opts: &OptimizeOptions,
    mut host: Host,
) -> RunOutput {
    let error = {
        let mut interp = interp::Interp::new(&mut host);
        interp.set_tail_recursion(opts.tre_enabled());
        interp.exec_project(units).err()
    };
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

/// A compiled MCU project image plus its module provenance (CLI reporting).
pub struct ProjectImage {
    /// The linked lean image (index 0 = entry).
    pub image: Image,
    /// Module names in link order (entry first), for the `模块: a → b` report.
    pub module_names: Vec<String>,
}

/// Compiles a multi-module project to an MCU lean image, retaining module names
/// and the function table so a host can report footprint / provenance.
pub fn compile_project_mcu(main_path: &std::path::Path) -> Result<ProjectImage, String> {
    let modules = modules::load_project(main_path)?;
    let module_names = modules.iter().map(|m| m.name.clone()).collect();
    let units: Vec<&easycon_ecs::Unit> = modules.iter().map(|m| &m.unit).collect();
    let folded = opt::optimize_units(&units, &OptimizeOptions::default());
    let units: Vec<&easycon_ecs::Unit> = folded.iter().collect();
    let image =
        codegen::compile(&units, OptimizeOptions::default().tre_enabled()).map_err(|e| e.0)?;
    Ok(ProjectImage {
        image,
        module_names,
    })
}

/// Compiles a multi-module project to MCU lean wire bytes (M4 linker merge).
pub fn compile_project_mcu_bytes(main_path: &std::path::Path) -> Result<Vec<u8>, String> {
    Ok(encode::encode(&compile_project_mcu(main_path)?.image))
}
