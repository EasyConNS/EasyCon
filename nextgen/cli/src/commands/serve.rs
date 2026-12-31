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

/// Startup banner: the legacy `/api/*` list plus the `/api/v1` lease surface.
fn print_startup(authority: &str) {
    println!("EasyCon Flow 服务已启动: http://{authority}");
    println!("  GET  /api/v1/health              健康检查（supportsOwner: true）");
    println!("  POST /api/v1/leases              创建运行实例或续租 {{reuse?}}");
    println!("  GET  /api/v1/leases              活跃租约列表");
    println!("  DELETE /api/v1/leases/current    释放 X-EasyCon-Owner 对应租约");
    println!("  鉴权：/api/v1 要求 Authorization: Bearer {API_TOKEN}");
    println!("        owner 身份由请求头 X-EasyCon-Owner 携带");
    println!("  GET  /api/health                 健康检查");
    println!("  GET  /api/nodes                  节点目录（画布渲染的单一事实源）");
    println!("  GET  /api/options                服务选项（OCR 后端等）");
    println!("  POST /api/options                {{ocrBackend, ocrModelDir}}");
    println!("  GET  /api/device/video           视频源列表/连接状态");
    println!("  POST /api/device/video/connect   {{index, api}}");
    println!("  POST /api/device/video/disconnect");
    println!("  GET  /api/device/mcu             单片机端口/连接状态");
    println!("  POST /api/device/mcu/connect     {{port}}（mock = 虚拟手柄）");
    println!("  POST /api/device/mcu/disconnect");
    println!("  POST /api/flow/run               {{json}} 或 {{path}}");
    println!("  POST /api/flow/stop              {{runId}}");
    println!("  GET  /api/flow/status?runId=     运行状态/事件/节点计时");
    println!(
        "  POST /api/node/run               单节点试跑 {{type,params,inputs}} 或 {{graph,nodeId}}"
    );
    println!("  POST /api/webrtc/offer           WebRTC 预览 SDP 协商（Rust 扩展，H264）");
    println!("  GET  /api/webrtc/player          WebRTC 预览播放器（推荐 Chrome/Edge）");
    println!("按 Ctrl+C 退出。");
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
    let runtime = match tokio::runtime::Builder::new_multi_thread()
        .enable_all()
        .build()
    {
        Ok(runtime) => runtime,
        Err(error) => {
            eprintln!("错误: Flow 服务启动失败（端口 {port}）: {error}");
            return ExitCode::from(1);
        }
    };
    let policy = match owner_ttl {
        Some(ttl) => LeasePolicy::new(ttl),
        None => LeasePolicy::default(),
    };
    let state = FlowState::with_lease_policy(Hardware::new(), app_dir(), policy);
    match runtime.block_on(easycon_web::serve_flow(state, port, print_startup)) {
        Ok(_) => ExitCode::SUCCESS,
        Err(error) => {
            eprintln!("错误: Flow 服务启动失败（端口 {port}）: {error}");
            ExitCode::from(1)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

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
