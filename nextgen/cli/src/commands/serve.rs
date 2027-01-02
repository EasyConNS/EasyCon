//! `serve` — start the Flow node HTTP service (design §3.2 and
//! serve-owner-lease-design.md, aligned to `src/EasyCon2.CLI/ServeCommand.cs`).
//!
//! `.NET`: only `--port` (int, default 19391). Banner prints normally. Builds a
//! self-hosted `FlowServiceState` (no device connection at startup, OCR "none")
//! and `FlowServiceHttp` bound to `http://127.0.0.1:{port}/` (loopback, no auth).
//! HTTP only — no MCP. On success prints the URL + the 14-endpoint list + the
//! Ctrl+C hint; Ctrl+C cancels and disposes state, exit 0. Bind failure →
//! stderr `错误: Flow 服务启动失败（端口 {port}）: {ex.Message}`, exit 1.
//!
//! Rust: the legacy `/api/*` endpoints live in `easycon_web::flow` (decision A2:
//! IR-only task flow); the `/api/v1` owner-lease surface lives in
//! `easycon_web::v1`. `appDir` is the executable directory (the .NET
//! `AppDomain.BaseDirectory` analogue), used for relative `flow/run` paths.

use std::{path::PathBuf, process::ExitCode, time::Duration};

use easycon_web::{flow::FlowState, hardware::Hardware, lease::LeasePolicy, v1::API_TOKEN};

use crate::cli::ServeArgs;

/// Startup banner: the full `/api/v1` owner-lease surface (aligned to .NET
/// `ServeCommand`), plus the Rust-only legacy `/api/*` extensions. `capture/stream`
/// is a WebSocket raw-frame stream, not MJPEG (the old banner wording was wrong).
fn startup_banner(authority: &str) -> String {
    let mut s = format!("EasyCon server 已启动: http://{authority}\n");
    s.push_str("  GET  /api/v1/health                健康检查（supportsOwner: true）\n");
    s.push_str("  POST /api/v1/leases                创建运行实例或续租 {reuse?}\n");
    s.push_str("  GET  /api/v1/leases                活跃租约列表\n");
    s.push_str("  DELETE /api/v1/leases/current      释放 X-EasyCon-Owner 对应租约\n");
    s.push_str("  GET  /api/v1/snapshot              状态快照（设备/采集/脚本/选项/日志/告警）\n");
    s.push_str("  GET  /api/v1/events                SSE 状态事件（Last-Event-ID 续传）\n");
    s.push_str("  GET  /api/v1/devices/mcu/ports     单片机串口列表\n");
    s.push_str("  POST /api/v1/devices/mcu/connect   {endpoint}（auto/mock）\n");
    s.push_str("  POST /api/v1/devices/mcu/disconnect\n");
    s.push_str("  POST /api/v1/devices/mcu/command   设备维护命令\n");
    s.push_str("  PUT  /api/v1/devices/mcu/debug     {enabled}\n");
    s.push_str("  GET  /api/v1/capture/sources       采集源列表\n");
    s.push_str("  POST /api/v1/capture/connect       {sourceId, backend}\n");
    s.push_str("  POST /api/v1/capture/disconnect\n");
    s.push_str("  GET  /api/v1/capture/stream        WebSocket 原始帧流（非 MJPEG）\n");
    s.push_str("  POST /api/v1/recognize             识别（crop 可用；ocr/template-match 待补）\n");
    s.push_str("  POST /api/v1/eval                  ECS 片段试算（待补）\n");
    s.push_str("  POST /api/v1/runs                  运行脚本（项目路径或脚本文本）\n");
    s.push_str("  GET  /api/v1/runs/current          当前运行状态\n");
    s.push_str("  GET  /api/v1/runs?limit=20         最近运行记录\n");
    s.push_str("  GET  /api/v1/runs/{runId}          单次运行记录\n");
    s.push_str("  POST /api/v1/runs/current/stop     停止当前 owner 的运行\n");
    s.push_str("  GET/PATCH /api/v1/options          服务选项\n");
    s.push_str("  POST /api/v1/pad/current           创建/获取手动输入会话\n");
    s.push_str("  DELETE /api/v1/pad/current         结束当前 owner 的手柄会话\n");
    s.push_str("  GET  /api/v1/pad/current/ws        手动输入 WebSocket\n");
    s.push_str("  POST /api/v1/shutdown              优雅关闭\n");
    s.push_str(&format!(
        "  鉴权：/api/v1 要求 Authorization: Bearer {API_TOKEN}；owner 身份由 X-EasyCon-Owner 携带\n"
    ));
    s.push_str("  Rust 扩展（legacy /api/*，不属于 v1）：/api/nodes、/api/flow/*、/api/node/run、/api/webrtc/*\n");
    s.push_str("按 Ctrl+C 退出。");
    s
}

fn print_startup(authority: &str) {
    println!("{}", startup_banner(authority));
}

/// Parse `--owner-ttl`: positive minutes (`30`, `1.5`) or a Duration such as
/// `00:30:00` / `1.02:03:04` (`d.hh:mm:ss`, optional fractional seconds).
fn parse_owner_ttl(text: &str) -> Result<Option<Duration>, String> {
    if text.trim().is_empty() {
        return Ok(None);
    }
    let trimmed = text.trim();
    if let Ok(minutes) = trimmed.parse::<f64>() {
        if !minutes.is_finite() || minutes <= 0.0 {
            return Err("--owner-ttl 必须大于 0 分钟".into());
        }
        let seconds = minutes * 60.0;
        return Duration::try_from_secs_f64(seconds)
            .map(Some)
            .map_err(|_| invalid_ttl(trimmed));
    }
    if trimmed.contains(':') {
        let (days, rest) = match trimmed.split_once('.') {
            Some((days, rest)) if !days.is_empty() && rest.contains(':') => {
                (days.parse::<u64>().map_err(|_| invalid_ttl(trimmed))?, rest)
            }
            _ => (0, trimmed),
        };
        let parts: Vec<&str> = rest.split(':').collect();
        if parts.len() == 2 || parts.len() == 3 {
            let hours = parts[0].parse::<u64>().map_err(|_| invalid_ttl(trimmed))?;
            let minutes = parts[1].parse::<u64>().map_err(|_| invalid_ttl(trimmed))?;
            let seconds = if parts.len() == 3 {
                let value = parts[2].parse::<f64>().map_err(|_| invalid_ttl(trimmed))?;
                if !value.is_finite() || !(0.0..60.0).contains(&value) {
                    return Err(invalid_ttl(trimmed));
                }
                value
            } else {
                0.0
            };
            if hours > 23 || minutes > 59 {
                return Err(invalid_ttl(trimmed));
            }
            let total = (days as f64) * 86_400.0
                + (hours as f64) * 3_600.0
                + (minutes as f64) * 60.0
                + seconds;
            if total > 0.0 {
                return Duration::try_from_secs_f64(total)
                    .map(Some)
                    .map_err(|_| invalid_ttl(trimmed));
            }
        }
    }
    Err(invalid_ttl(trimmed))
}

fn invalid_ttl(text: &str) -> String {
    format!("无效的 --owner-ttl 值: {text}（示例: 30 或 00:30:00）")
}

/// `appDir` = executable directory (.NET `AppDomain.CurrentDomain.BaseDirectory`),
/// falling back to the current directory when the exe path is unavailable.
fn app_dir() -> PathBuf {
    std::env::current_exe()
        .ok()
        .and_then(|path| path.parent().map(PathBuf::from))
        .unwrap_or_else(|| std::env::current_dir().unwrap_or_default())
}

pub fn run(args: ServeArgs) -> ExitCode {
    let port = args.port;
    let owner_ttl = match args.owner_ttl.as_deref().map(parse_owner_ttl) {
        Some(Ok(ttl)) => ttl,
        Some(Err(error)) => {
            eprintln!("错误: {error}");
            return ExitCode::from(1);
        }
        None => None,
    };
    // Deferred capabilities (decision §8): accept the flags for drop-in startup
    // compatibility, but honestly report that the capability is unavailable.
    if args.mcp_allow_dangerous {
        println!("提示: MCP 延后实现，--mcp-allow-dangerous 已接受，但 /mcp 端点当前不可用。");
    }
    if args.python_dll.is_some() {
        println!(
            "提示: Python 运行延后实现，--python-dll 已接受，但 .py 脚本当前不可用（runs 返回 unsupported）。"
        );
    }
    if args.ocr_profile.is_some() {
        println!(
            "提示: --ocr-profile 已接受；原生 OCR 配置映射待补，recognize 的 ocr/template-match 当前返回 capability-missing。"
        );
    }
    let runtime = match tokio::runtime::Builder::new_multi_thread()
        .enable_all()
        .build()
    {
        Ok(runtime) => runtime,
        Err(error) => {
            eprintln!("错误: server 启动失败（端口 {port}）: {error}");
            return ExitCode::from(1);
        }
    };
    let policy = match owner_ttl {
        Some(ttl) => LeasePolicy::new(ttl),
        None => LeasePolicy::default(),
    };
    let state = FlowState::with_lease_policy(Hardware::new(), app_dir(), policy);
    match runtime.block_on(easycon_web::serve_flow(
        state,
        port,
        args.exit_when_idle,
        print_startup,
    )) {
        Ok(_) => ExitCode::SUCCESS,
        Err(error) => {
            eprintln!("错误: server 启动失败（端口 {port}）: {error}");
            ExitCode::from(1)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::cli::{Cli, Command};
    use clap::Parser;

    #[test]
    fn serve_accepts_all_dotnet_options() {
        let cli = Cli::try_parse_from([
            "ezcon",
            "serve",
            "--port",
            "0",
            "--mcp-allow-dangerous",
            "--exit-when-idle",
            "--ocr-profile",
            "p.json",
            "--python-dll",
            "libpython.so",
            "--owner-ttl",
            "30",
        ])
        .unwrap();
        match cli.command {
            Command::Serve(a) => {
                assert_eq!(a.port, 0);
                assert!(a.mcp_allow_dangerous);
                assert!(a.exit_when_idle);
                assert_eq!(a.ocr_profile.as_deref(), Some("p.json"));
                assert_eq!(a.python_dll.as_deref(), Some("libpython.so"));
                assert_eq!(a.owner_ttl.as_deref(), Some("30"));
            }
            _ => panic!("expected serve"),
        }
    }

    #[test]
    fn serve_defaults_match_dotnet() {
        let cli = Cli::try_parse_from(["ezcon", "serve"]).unwrap();
        match cli.command {
            Command::Serve(a) => {
                assert_eq!(a.port, 19391);
                assert!(!a.mcp_allow_dangerous);
                assert!(!a.exit_when_idle);
                assert!(a.ocr_profile.is_none());
                assert!(a.python_dll.is_none());
                assert!(a.owner_ttl.is_none());
            }
            _ => panic!("expected serve"),
        }
    }

    #[test]
    fn banner_lists_v1_surface_and_corrects_stream_wording() {
        let banner = startup_banner("127.0.0.1:19391");
        assert!(banner.contains("EasyCon server 已启动: http://127.0.0.1:19391"));
        for endpoint in [
            "/api/v1/snapshot",
            "/api/v1/events",
            "/api/v1/runs",
            "/api/v1/recognize",
            "/api/v1/pad/current/ws",
            "/api/v1/shutdown",
        ] {
            assert!(banner.contains(endpoint), "{endpoint}");
        }
        assert!(banner.contains("WebSocket 原始帧流"));
        assert!(!banner.contains("MJPEG 实时帧"));
        assert!(banner.contains(API_TOKEN));
    }

    #[test]
    fn parses_owner_ttl_minutes_and_durations() {
        assert_eq!(parse_owner_ttl("30"), Ok(Some(Duration::from_secs(1800))));
        assert_eq!(parse_owner_ttl("1.5"), Ok(Some(Duration::from_secs(90))));
        assert_eq!(
            parse_owner_ttl("00:30:00"),
            Ok(Some(Duration::from_secs(1800)))
        );
        assert_eq!(
            parse_owner_ttl("01:00"),
            Ok(Some(Duration::from_secs(3600)))
        );
        assert_eq!(
            parse_owner_ttl("1.02:03:04"),
            Ok(Some(Duration::from_secs(93_784)))
        );
        assert_eq!(
            parse_owner_ttl("00:00:00.5"),
            Ok(Some(Duration::from_millis(500)))
        );
        assert_eq!(parse_owner_ttl("  "), Ok(None));
    }

    #[test]
    fn rejects_non_positive_and_malformed_owner_ttl() {
        assert_eq!(
            parse_owner_ttl("0"),
            Err("--owner-ttl 必须大于 0 分钟".into())
        );
        assert_eq!(
            parse_owner_ttl("-5"),
            Err("--owner-ttl 必须大于 0 分钟".into())
        );
        assert_eq!(
            parse_owner_ttl("NaN"),
            Err("--owner-ttl 必须大于 0 分钟".into())
        );
        for text in ["", "nope", "00:00:00", "24:00:00", "00:60:00", "00:30:60"] {
            if text.is_empty() {
                continue;
            }
            assert!(parse_owner_ttl(text).is_err(), "{text}");
        }
    }
}
