//! `serve` — start the Flow node HTTP service (design §3.2, aligned to the ng
//! baseline `src/EasyCon2.CLI/ServeCommand.cs:29-74`).
//!
//! `.NET`: only `--port` (int, default 19391). Banner prints normally. Builds a
//! self-hosted `FlowServiceState` (no device connection at startup, OCR "none")
//! and `FlowServiceHttp` bound to `http://127.0.0.1:{port}/` (loopback, no auth).
//! HTTP only — no MCP. On success prints the URL + the 14-endpoint list + the
//! Ctrl+C hint; Ctrl+C cancels and disposes state, exit 0. Bind failure →
//! stderr `错误: Flow 服务启动失败（端口 {port}）: {ex.Message}`, exit 1.
//!
//! Rust: the .NET-shaped 14 endpoints live in `easycon_web::flow` (decision A2:
//! IR-only task flow). `appDir` is the executable directory (the .NET
//! `AppDomain.BaseDirectory` analogue), used for relative `flow/run` paths.

use std::{path::PathBuf, process::ExitCode};

use easycon_web::{flow::FlowState, hardware::Hardware};

use crate::cli::ServeArgs;

/// The 14-endpoint startup banner, verbatim from `ServeCommand.cs:44-59`.
fn print_startup(authority: &str) {
    println!("EasyCon Flow 服务已启动: http://{authority}");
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
    println!("  POST /api/node/run               单节点试跑 {{type,params,inputs}} 或 {{graph,nodeId}}");
    println!("  POST /api/webrtc/offer           WebRTC 预览 SDP 协商（Rust 扩展，H264）");
    println!("  GET  /api/webrtc/player          WebRTC 预览播放器（推荐 Chrome/Edge）");
    println!("按 Ctrl+C 退出。");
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
    let runtime = match tokio::runtime::Builder::new_multi_thread().enable_all().build() {
        Ok(runtime) => runtime,
        Err(error) => {
            eprintln!("错误: Flow 服务启动失败（端口 {port}）: {error}");
            return ExitCode::from(1);
        }
    };
    let state = FlowState::new(Hardware::new(), app_dir());
    match runtime.block_on(easycon_web::serve_flow(state, port, print_startup)) {
        Ok(_) => ExitCode::SUCCESS,
        Err(error) => {
            eprintln!("错误: Flow 服务启动失败（端口 {port}）: {error}");
            ExitCode::from(1)
        }
    }
}