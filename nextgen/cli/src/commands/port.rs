//! `port` — enumerate serial ports (design §3.5, aligned to `Program.cs:344-359`).
//!
//! `.NET`: validator requires `--list` (else "请使用 --list 参数列出可用端口",
//! exit 1); action prints each `ECCore.GetDeviceNames()` entry on its own line.
//! Rust `easycon_device::ports()` enumerates the same physical serial port names.
//! By default only valid ports are printed (phantom `serial8250` slots hidden,
//! user m01478); `--all` lists every enumerated port including invalid ones.

use std::process::ExitCode;

use crate::cli::PortArgs;

pub fn run(args: PortArgs) -> ExitCode {
    if !args.list {
        eprintln!("请使用 --list 参数列出可用端口");
        return ExitCode::from(1);
    }
    match easycon_device::ports() {
        Ok(ports) => {
            for port in ports {
                if args.all || port.valid {
                    println!("{}", port.name);
                }
            }
            ExitCode::SUCCESS
        }
        Err(error) => {
            eprintln!("{error}");
            ExitCode::from(1)
        }
    }
}
