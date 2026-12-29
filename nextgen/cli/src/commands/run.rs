//! `run` — execute an ECS script (design §3.1, aligned to `Program.cs:56,65-335`).
//!
//! Flow: validate → profiles → labels → parse/optimize (timed) → hardware
//! requirements → pad/capture connect → interpret (timed) → timing report →
//! exit-code mapping. The PC interpreter runs on the blocking [`HostEffects`]
//! seam: a mock console pad (`--port mock`) or a live serial [`Gamepad`], plus
//! the [`EcsVision`] bridge over capture / template-match / labels.
//!
//! Deferred refinements (tracked in design §3.1): full `--profiles`
//! controller/capture/OCR schema (M2), Ctrl+C → `脚本已终止` exit 130 (needs an
//! interpreter cancellation seam), verbose serial traffic dump.

use std::path::{Path, PathBuf};
use std::process::ExitCode;
use std::time::{Duration, Instant};

use easycon_device::{Button, Gamepad, Hat, Stick, StickId};
use easycon_ecs_run::{
    Host, HostEffects, OptimizeOptions, Requirements, analyze, exec_project, key_name,
    load_project, optimize_units, stick_name,
};
use easycon_sense::CaptureClock;
use easycon_sense::ecs_vision::{CaptureFrameProvider, EcsVision, LabelCatalog};
use easycon_sense::video::{self, VideoSession};
use easycon_sense::vision::{TemplateBackendKind, create_template_matcher};
use tokio_util::sync::CancellationToken;

use crate::cli::RunArgs;

pub fn run(args: RunArgs) -> ExitCode {
    let path = PathBuf::from(&args.file);
    if !path.is_file() {
        eprintln!("脚本文件不存在");
        return ExitCode::from(1);
    }
    if args.device < 0 {
        eprintln!("采集卡序号不能是负数");
        return ExitCode::from(1);
    }

    // profiles (M1: parse + validate JSON; full controller/capture/OCR schema is M2).
    let profiles = match parse_profiles(args.profiles.as_deref()) {
        Ok(profiles) => profiles,
        Err(message) => {
            eprintln!("{message}");
            return ExitCode::from(1);
        }
    };

    let port = profiles
        .controller_port
        .clone()
        .unwrap_or_else(|| args.port.clone());
    let mock = port.eq_ignore_ascii_case("mock");
    let v_id = profiles
        .capture_source
        .clone()
        .unwrap_or_else(|| format!("{}:{}", args.videotype, args.device));

    // 3. environment banner.
    println!("准备执行脚本...  环境信息=>采集设备：{v_id}[]  单片机端口：{port}");

    // 4. labels: script directory then application directory, first source wins.
    println!("准备加载搜图标签...");
    let script_dir = path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or(Path::new("."))
        .to_path_buf();
    println!("标签（脚本）路径：{}", script_dir.display());
    let app_dir = std::env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(Path::to_path_buf))
        .unwrap_or_else(|| PathBuf::from("."));
    let catalog = LabelCatalog::scan(&[
        script_dir.join("ImgLabel"),
        script_dir.join("imglabel"),
        app_dir.join("ImgLabel"),
        app_dir.join("imglabel"),
    ]);
    println!(
        "已加载标签：{}/{}",
        catalog.selected_count(),
        catalog.total_files
    );
    for (_name, losing) in &catalog.shadows {
        eprintln!("同名标签由更早来源胜出: {}", losing.display());
    }

    // 5. parse (timed) — load_project discovers IMPORT / lib modules.
    println!("正在解析脚本...");
    let parse_start = Instant::now();
    let modules = match load_project(&path) {
        Ok(modules) => modules,
        Err(error) => {
            eprintln!("!!编译失败!!{error}");
            return ExitCode::from(1);
        }
    };
    let parse_ms = parse_start.elapsed().as_secs_f64() * 1000.0;

    // optimize (timed).
    let opt_start = Instant::now();
    let opts = OptimizeOptions::default();
    let units = modules.iter().map(|m| &m.unit).collect::<Vec<_>>();
    let folded = optimize_units(&units, &opts);
    let opt_ms = opt_start.elapsed().as_secs_f64() * 1000.0;

    // 6. hardware requirements across all units.
    let mut req = Requirements::default();
    for unit in &folded {
        let r = analyze(unit);
        req.key_action |= r.key_action;
        req.requires_capture |= r.requires_capture;
        for label in r.labels {
            if !req.labels.contains(&label) {
                req.labels.push(label);
            }
        }
    }

    let token = CancellationToken::new();

    // 7. pad connect (only when the script presses keys/sticks).
    let mut pad: Option<Box<dyn Gamepad>> = None;
    if req.key_action {
        if mock {
            println!("使用虚拟单片机(Mock)模式");
        } else {
            println!("准备连接单片机...");
            match easycon_device::connect_serial(&port, &token) {
                Ok(device) => {
                    println!("单片机连接成功.");
                    pad = Some(device);
                }
                Err(error) => {
                    eprintln!("单片机连接失败！！");
                    eprintln!("{error}");
                    return ExitCode::from(1);
                }
            }
        }
    }

    // 8. capture source (only when the script needs live frames).
    let mut session: Option<VideoSession> = None;
    let mut vision: Option<EcsVision> = None;
    if req.requires_capture {
        println!("准备打开采集源...");
        let devices = video::devices().unwrap_or_default();
        let index = args.device as usize;
        let Some(device) = devices.get(index) else {
            if devices.is_empty() {
                eprintln!("采集配置没有可用来源；请显式选择，不会回退 0 号源");
            } else {
                eprintln!("采集源打开失败！！");
            }
            cleanup(&mut pad, &mut session, mock);
            return ExitCode::from(1);
        };
        match VideoSession::open_default(&device.id, CaptureClock::default()) {
            Ok(opened) => {
                println!(
                    "采集源已连接: {} ({})",
                    opened.format().width,
                    device.description
                );
                let reader = opened.subscribe();
                session = Some(opened);
                let matcher = create_template_matcher(TemplateBackendKind::OpenCv5).ok();
                // OCR config arrives via profiles (M2); unavailable for now.
                vision = Some(EcsVision::new(
                    Box::new(CaptureFrameProvider::new(reader)),
                    matcher,
                    None,
                    Box::new(catalog),
                ));
            }
            Err(error) => {
                eprintln!("采集源打开失败！！");
                eprintln!("{error}");
                cleanup(&mut pad, &mut session, mock);
                return ExitCode::from(1);
            }
        }
    }

    // 10. begin execution.
    println!("==>开始执行脚本：{}", path.display());
    println!();

    // 11. interpret (timed) on the live/mock effects seam.
    let effects = PadEffects {
        pad,
        mock,
        verbose: args.verbose,
    };
    let mut host = Host::with_effects(Box::new(effects));
    if let Some(vision) = vision {
        host.vision = Some(Box::new(vision));
    }
    let interp_start = Instant::now();
    let folded_refs = folded.iter().collect::<Vec<_>>();
    let output = exec_project(&folded_refs, &opts, host);
    let interp_ms = interp_start.elapsed().as_secs_f64() * 1000.0;

    // The pad lives inside the Host's effects seam and is disconnected when the
    // host drops at the end of exec_project (PadEffects::drop). Stop the capture
    // session here; the timing report and exit-code mapping follow.
    if let Some(mut opened) = session {
        let _ = opened.stop();
    }

    // timing report (design C1: real parse / optimize / interp phases).
    print_timing(parse_ms, opt_ms, interp_ms);

    // 12. exit-code mapping.
    match output.error {
        None => {
            println!("脚本运行完成");
            ExitCode::SUCCESS
        }
        Some(error) => {
            eprintln!("!!运行出错!!{error}");
            ExitCode::from(1)
        }
    }
}

/// Physical teardown on the early-exit paths (design §3.1 finally clause).
fn cleanup(pad: &mut Option<Box<dyn Gamepad>>, session: &mut Option<VideoSession>, mock: bool) {
    if !mock {
        if let Some(pad) = pad {
            let _ = pad.disconnect();
        }
    }
    if let Some(session) = session {
        let _ = session.stop();
    }
}

/// Minimal `--profiles` parsing (M1). The full controller/capture/OCR schema is
/// M2; here we accept a JSON object and pull the two source selectors the run
/// flow needs, rejecting malformed JSON with the .NET-style literal.
struct Profiles {
    controller_port: Option<String>,
    capture_source: Option<String>,
}

fn parse_profiles(raw: Option<&str>) -> Result<Profiles, String> {
    let Some(raw) = raw else {
        return Ok(Profiles {
            controller_port: None,
            capture_source: None,
        });
    };
    let value: serde_json::Value =
        serde_json::from_str(raw).map_err(|e| format!("profiles 解析失败: {e}"))?;
    let controller_port = value
        .get("controller_profile")
        .and_then(|c| c.get("port"))
        .and_then(|p| p.as_str())
        .map(str::to_owned);
    let capture_source = value
        .get("capture_profile")
        .and_then(|c| c.get("source"))
        .and_then(|s| s.as_str())
        .map(str::to_owned);
    Ok(Profiles {
        controller_port,
        capture_source,
    })
}

/// Compile/execution timing report (design §3.1.1, C1 real Rust phases).
fn print_timing(parse_ms: f64, opt_ms: f64, interp_ms: f64) {
    let total = parse_ms + opt_ms + interp_ms;
    println!("===== 编译管线耗时分析 =====");
    for (label, ms) in [
        ("parse", parse_ms),
        ("optimize", opt_ms),
        ("interp", interp_ms),
    ] {
        let pct = if total > 0.0 { ms / total * 100.0 } else { 0.0 };
        let bar = "█".repeat((pct / 2.0) as usize);
        println!("  {:<40} {:>8.2} ms  ({:>5.1}%) {}", label, ms, pct, bar);
    }
    println!("总计: {total:.2} ms");
    println!("============================");
}

/// A `GamePadKey` code resolved to a physical button bit or HAT direction.
enum KeyTarget {
    Button(Button),
    Hat(Hat),
}

fn key_target(code: u32) -> Option<KeyTarget> {
    Some(match code {
        1 => KeyTarget::Button(Button::Y),
        2 => KeyTarget::Button(Button::B),
        3 => KeyTarget::Button(Button::A),
        4 => KeyTarget::Button(Button::X),
        5 => KeyTarget::Button(Button::L),
        6 => KeyTarget::Button(Button::R),
        7 => KeyTarget::Button(Button::ZL),
        8 => KeyTarget::Button(Button::ZR),
        9 => KeyTarget::Button(Button::Minus),
        10 => KeyTarget::Button(Button::Plus),
        11 | 32 => KeyTarget::Button(Button::LeftStick),
        12 | 33 => KeyTarget::Button(Button::RightStick),
        13 => KeyTarget::Button(Button::Home),
        14 => KeyTarget::Button(Button::Capture),
        16 => KeyTarget::Hat(Hat::Up),
        17 => KeyTarget::Hat(Hat::UpRight),
        18 => KeyTarget::Hat(Hat::Right),
        19 => KeyTarget::Hat(Hat::DownRight),
        20 => KeyTarget::Hat(Hat::Down),
        21 => KeyTarget::Hat(Hat::DownLeft),
        22 => KeyTarget::Hat(Hat::Left),
        23 => KeyTarget::Hat(Hat::UpLeft),
        _ => return None,
    })
}

fn stick_id(index: u32) -> StickId {
    if index == 1 {
        StickId::Right
    } else {
        StickId::Left
    }
}

/// The blocking [`HostEffects`] backing the PC interpreter: a mock console pad
/// (`pad == None`) or a live serial [`Gamepad`]. PRINT/ALERT stream to stdout in
/// both modes; the mock renders `[MOCK] …` lines (design §3.1 MockGamePad).
struct PadEffects {
    pad: Option<Box<dyn Gamepad>>,
    mock: bool,
    verbose: bool,
}

impl PadEffects {
    fn sleep_ms(ms: i32) {
        if ms > 0 {
            std::thread::sleep(Duration::from_millis(ms as u64));
        }
    }

    fn apply(&mut self, code: u32, down: bool) {
        let Some(target) = key_target(code) else {
            return;
        };
        let token = CancellationToken::new();
        if let Some(pad) = self.pad.as_mut() {
            let _ = match target {
                KeyTarget::Button(button) => {
                    if down {
                        pad.press(button, &token)
                    } else {
                        pad.release(button, &token)
                    }
                }
                KeyTarget::Hat(hat) => {
                    pad.set_hat(if down { hat } else { Hat::Center }, &token)
                }
            };
        }
    }
}

impl HostEffects for PadEffects {
    fn wait(&mut self, ms: i32) {
        Self::sleep_ms(ms);
    }

    fn key(&mut self, code: u32, duration: i32) {
        if self.mock {
            let name = key_name(code).unwrap_or("?");
            println!("[MOCK] Button {name} CLICK {duration}ms");
        }
        self.apply(code, true);
        Self::sleep_ms(duration);
        self.apply(code, false);
    }

    fn key_state(&mut self, code: u32, down: bool) {
        if self.mock {
            let name = key_name(code).unwrap_or("?");
            let state = if down { "DOWN" } else { "UP" };
            println!("[MOCK] Button {name} {state}");
        }
        self.apply(code, down);
    }

    fn stick_set(&mut self, stick: u32, x: u8, y: u8) {
        if self.mock {
            let name = stick_name(stick).unwrap_or("?");
            if x == 128 && y == 128 {
                println!("[MOCK] Stick {name} RESET");
            } else {
                println!("[MOCK] Stick {name} ({x},{y})");
            }
        }
        if let Some(pad) = self.pad.as_mut() {
            let token = CancellationToken::new();
            let _ = pad.set_stick(stick_id(stick), Stick { x, y }, &token);
        }
    }

    fn stick_click(&mut self, stick: u32, x: u8, y: u8, duration: i32) {
        if self.mock {
            let name = stick_name(stick).unwrap_or("?");
            println!("[MOCK] Stick {name} ({x},{y}) CLICK {duration}ms");
        }
        if let Some(pad) = self.pad.as_mut() {
            let token = CancellationToken::new();
            let _ = pad.set_stick(stick_id(stick), Stick { x, y }, &token);
            Self::sleep_ms(duration);
            let _ = pad.center_stick(stick_id(stick), &token);
        } else {
            Self::sleep_ms(duration);
        }
    }

    fn amiibo(&mut self, index: u32) {
        if self.mock {
            println!("[MOCK] Amiibo -> {index}");
        }
        // Live serial amiibo delivery is not yet in the device protocol; the
        // event is still recorded by the Host.
    }

    fn print(&mut self, line: String) {
        let _ = self.verbose;
        println!("{line}");
    }

    fn alert(&mut self, message: String) {
        println!("[ALERT] {message}");
    }
}

/// The pad is moved into the [`Host`] for execution; when the host drops at the
/// end of `exec_project`, disconnect the physical controller (neutral reset,
/// design §3.1 finally clause). Mock mode has nothing to release.
impl Drop for PadEffects {
    fn drop(&mut self) {
        if !self.mock {
            if let Some(pad) = self.pad.as_mut() {
                let _ = pad.disconnect();
            }
        }
    }
}