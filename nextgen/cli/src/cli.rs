//! clap command surface for `ezcon`.
//!
//! Subcommand set and option names follow design doc §2.4 / §3 (aligned to the
//! .NET CLI). Debug/dev commands (`ir`, `modules`, `maa`) and the deferred
//! `--mcp` mode are intentionally not registered here. `labels convert` keeps
//! its name/arguments but uses native inventory+validation semantics (decision
//! D removes MAA; see `commands::labels`).

use clap::{Args, Parser, Subcommand};

#[derive(Parser)]
#[command(
    name = "ezcon",
    bin_name = "ezcon",
    about = "EasyCon CLI — Nintendo Switch automation",
    disable_version_flag = true
)]
pub struct Cli {
    #[command(subcommand)]
    pub command: Command,
}

#[derive(Subcommand)]
pub enum Command {
    /// 运行 ECS 脚本
    Run(RunArgs),
    /// 列出可用串口
    Port(PortArgs),
    /// 列出可用视频采集设备
    Video(VideoArgs),
    /// 格式化 ECS 脚本
    Format(FormatArgs),
    /// 编译 ECS 脚本为 MCU 字节码
    Compile(CompileArgs),
    /// ECS 语言服务（LSP）
    Lsp(LspArgs),
    /// AI 代理（延后里程碑）
    Agent(AgentArgs),
    /// 运行 IR 工作流
    Flow(FlowArgs),
    /// 旧 IL 标签资源工具（原生盘点/校验）
    Labels(LabelsArgs),
    /// 启动 HTTP 服务
    Serve(ServeArgs),
    /// 初始化脚本项目
    Init(InitArgs),
}

/// `run` — design §3.1.
#[derive(Args)]
pub struct RunArgs {
    /// 脚本文件路径
    pub file: String,
    /// 手柄设备索引
    #[arg(short = 'd', long, default_value_t = 0, allow_hyphen_values = true)]
    pub device: i32,
    /// 串口（mock = 虚拟手柄）
    #[arg(short = 'p', long, default_value = "COM22")]
    pub port: String,
    /// 采集设备类型
    #[arg(long = "videotype", default_value = "ANY")]
    pub videotype: String,
    /// 详细输出
    #[arg(short = 'v', long)]
    pub verbose: bool,
    /// 运行参数（JSON）
    #[arg(long)]
    pub profiles: Option<String>,
}

/// `port` — design §3.5.
#[derive(Args)]
pub struct PortArgs {
    /// 列出所有端口
    #[arg(short = 'l', long)]
    pub list: bool,
    /// 连同无效（phantom）串口一起列出；默认只列有效串口
    #[arg(long)]
    pub all: bool,
}

/// `video` — design §3.5.
#[derive(Args)]
pub struct VideoArgs {
    /// 列出所有可用的视频采集设备
    #[arg(short = 'l', long)]
    pub list: bool,
}

/// `format` — design §3.5.
#[derive(Args)]
pub struct FormatArgs {
    /// 脚本文件路径
    pub file: String,
    /// 输出路径（缺省原地格式化）
    #[arg(short = 'o')]
    pub out: Option<String>,
}

/// `compile` — design §3.6.
#[derive(Args)]
pub struct CompileArgs {
    /// 脚本文件路径
    pub file: String,
    /// 输出 .ecx 路径
    #[arg(short = 'o', long)]
    pub out: Option<String>,
    /// 保留调试符号
    #[arg(long = "no-strip")]
    pub no_strip: bool,
    /// 诊断输出格式：text（缺省）| json
    #[arg(long = "diagnostic-format", default_value = "text")]
    pub diagnostic_format: String,
}

/// `lsp` — design §3.7 (deferred).
#[derive(Args)]
pub struct LspArgs {
    /// 通过 stdio 通信
    #[arg(long)]
    pub stdio: bool,
    /// 通过 TCP 通信（端口）
    #[arg(long)]
    pub tcp: Option<u16>,
}

/// `agent` — deferred (design decision E).
#[derive(Args)]
pub struct AgentArgs {
    /// 提示词
    pub prompt: Option<String>,
}

/// `flow` — design §3.9 (IR workflow, decision A2).
#[derive(Args)]
pub struct FlowArgs {
    /// IR 工作流文件（*.ir.json）
    pub file: String,
    /// 串口（mock = 虚拟手柄）
    #[arg(short = 'p', long, default_value = "mock")]
    pub port: String,
    /// 手柄设备索引
    #[arg(short = 'v', long, default_value_t = -1)]
    pub device: i32,
    /// 采集设备类型
    #[arg(long = "videotype", default_value = "ANY")]
    pub videotype: String,
    /// 最大步数（0 = 不限）
    #[arg(long = "max-steps", default_value_t = 0)]
    pub max_steps: u64,
    /// 超时秒数（0 = 不限）
    #[arg(long = "timeout-sec", default_value_t = 0)]
    pub timeout_sec: u64,
}

/// `labels` — design §3.5 (native inventory/validation, decision D + labels).
#[derive(Args)]
pub struct LabelsArgs {
    #[command(subcommand)]
    pub command: LabelsCommand,
}

#[derive(Subcommand)]
pub enum LabelsCommand {
    /// 盘点并校验 ImgLabel 目录（原生语义，不产 Maa 资源）
    Convert(ConvertArgs),
}

/// `labels convert` — keeps the .NET name/arguments; `--compatibility` and
/// `--ocr-profile` are dropped (decision D3, MAA removed).
#[derive(Args)]
pub struct ConvertArgs {
    /// ImgLabel 目录本身（不再追加 ImgLabel）
    pub directory: String,
    /// 派生目录（写原生 catalog.json 清单）
    #[arg(long)]
    pub output: Option<String>,
    /// 递归盘点（旧脚本运行的发现规则仍不递归）
    #[arg(long)]
    pub recursive: bool,
}

/// `serve` — design §3.2.
#[derive(Args)]
pub struct ServeArgs {
    /// 监听端口
    #[arg(long, default_value_t = 19391)]
    pub port: u16,
}

/// `init` — design §3.4.
#[derive(Args)]
pub struct InitArgs {
    /// 目标目录
    #[arg(default_value = ".")]
    pub path: String,
    /// 覆盖已有文件
    #[arg(short = 'f', long)]
    pub force: bool,
}
