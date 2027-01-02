//! Automatic discovery over the device crate's built-in serial backends.

use std::{
    io, thread,
    time::{Duration, Instant},
};

use tokio_util::sync::CancellationToken;

use crate::{
    AttemptFailure, ConnectOptions, DeviceError, DeviceSession, Gamepad, GamepadBackend, Result,
    Transport,
    backends::{EasyCon, Pokeldn, pokeldn},
    protocol::{IO_POLL, ProtocolIo, cancelled},
};

/// A serial handle that can change its line rate in place without reopening.
pub(crate) trait DiscoveryPort: Transport {
    fn pending(&self) -> Result<u32>;
    /// False means the driver rejected the rate but the handle is still usable.
    fn set_rate(&mut self, rate: u32) -> Result<bool>;
    fn discard_input(&mut self) -> Result<()>;
}

const TOTAL_BUDGET: Duration = Duration::from_secs(5);
const MAX_ROUNDS: usize = 4;
const DRAIN_BUDGET: Duration = Duration::from_millis(50);
const HELLO: [u8; 3] = [0xa5, 0xa5, 0x81];

/// Blocking: one open, then EasyCon 921600/115200/9600 and Pokeldn 921600 in place.
/// Only handshake/open failures allow fallback; established-session failures must surface.
pub fn connect_serial(port: &str, token: &CancellationToken) -> Result<Box<dyn Gamepad>> {
    cancelled(token)?;
    let transport = crate::NativeTransport::open(port, 115_200, EasyCon.line_policy())?;
    detect(port, transport, token, Duration::from_millis(300))
}

fn detect<T: DiscoveryPort + 'static>(
    name: &str,
    mut port: T,
    token: &CancellationToken,
    slot: Duration,
) -> Result<Box<dyn Gamepad>> {
    port.set_timeout(IO_POLL)
        .map_err(|error| DeviceError::io("set timeout", error))?;
    let total = Instant::now();
    // (baud, is_pad); the two 921600 entries use different handshakes.
    let candidates: [(u32, bool); 4] = [
        (921_600, false),
        (115_200, false),
        (9_600, false),
        (921_600, true),
    ];
    let mut current = 115_200u32;
    let mut fast_rejected = false;
    let mut easycon_errors: [Option<DeviceError>; 3] = [None, None, None];
    let mut pad_error: Option<DeviceError> = None;

    for _round in 0..MAX_ROUNDS {
        for (index, (baud, pad)) in candidates.iter().enumerate() {
            cancelled(token)?;
            let remaining = TOTAL_BUDGET.saturating_sub(total.elapsed());
            if remaining.is_zero() {
                break;
            }
            if fast_rejected && *baud == 921_600 {
                continue;
            }
            if *baud != current {
                drain(&port, token, total)?;
                if !port.set_rate(*baud)? {
                    if *baud == 921_600 {
                        fast_rejected = true;
                        easycon_errors[0] = Some(DeviceError::io(
                            "set baud rate",
                            io::ErrorKind::InvalidInput.into(),
                        ));
                        continue;
                    }
                    return Err(DeviceError::io(
                        "set baud rate",
                        io::ErrorKind::InvalidInput.into(),
                    ));
                }
                current = *baud;
            }
            port.discard_input()?;
            let deadline = Instant::now() + slot.min(remaining);
            let result = if *pad {
                pad_handshake(&mut port, deadline, token)
            } else {
                easycon_handshake(&mut port, deadline, token)
            };
            match result {
                Ok(()) => {
                    cancelled(token)?;
                    return adopt(name, *baud, *pad, port, token);
                }
                Err(DeviceError::Cancelled) => return Err(DeviceError::Cancelled),
                Err(error @ DeviceError::HandshakeTimeout) => {
                    if *pad {
                        pad_error = Some(error);
                    } else {
                        easycon_errors[index] = Some(error);
                    }
                }
                Err(error) => return Err(error),
            }
        }
    }

    let easycon_attempts = easycon_errors
        .into_iter()
        .enumerate()
        .filter_map(|(index, error)| {
            error.map(|error| AttemptFailure {
                baud_rate: candidates[index].0,
                error,
            })
        })
        .collect();
    let pokeldn_attempts = pad_error
        .map(|error| {
            vec![AttemptFailure {
                baud_rate: 921_600,
                error,
            }]
        })
        .unwrap_or_default();
    Err(DeviceError::ProtocolDetectionFailed {
        easycon: Box::new(DeviceError::ConnectionFailed {
            attempts: easycon_attempts,
        }),
        pokeldn: Box::new(DeviceError::ConnectionFailed {
            attempts: pokeldn_attempts,
        }),
    })
}

fn drain<T: DiscoveryPort>(port: &T, token: &CancellationToken, total: Instant) -> Result<()> {
    let start = Instant::now();
    while port.pending()? > 0 {
        cancelled(token)?;
        if start.elapsed() >= DRAIN_BUDGET || total.elapsed() >= TOTAL_BUDGET {
            return Err(DeviceError::io("drain", io::ErrorKind::TimedOut.into()));
        }
        thread::sleep(Duration::from_millis(1));
    }
    Ok(())
}

/// Two independent HELLOs must each draw an 0x80; a single chunk of 80 80 is not confirmation.
fn easycon_handshake<T: DiscoveryPort>(
    port: &mut T,
    deadline: Instant,
    token: &CancellationToken,
) -> Result<()> {
    let mut buffer = [0u8; 64];
    {
        let mut io = ProtocolIo {
            transport: port,
            deadline,
            token,
            timeout_error: DeviceError::HandshakeTimeout,
        };
        io.write(&HELLO)?;
        loop {
            let count = io.read(&mut buffer)?;
            if buffer[..count].contains(&0x80) {
                break;
            }
        }
    }
    port.discard_input()?;
    let mut io = ProtocolIo {
        transport: port,
        deadline,
        token,
        timeout_error: DeviceError::HandshakeTimeout,
    };
    io.write(&HELLO)?;
    loop {
        let count = io.read(&mut buffer)?;
        if buffer[..count].contains(&0x80) {
            return Ok(());
        }
    }
}

fn pad_handshake<T: Transport>(
    port: &mut T,
    deadline: Instant,
    token: &CancellationToken,
) -> Result<()> {
    let query = pokeldn::frame(0x02, &[])?;
    let mut decoder = pokeldn::FrameDecoder::default();
    let mut io = ProtocolIo {
        transport: port,
        deadline,
        token,
        timeout_error: DeviceError::HandshakeTimeout,
    };
    io.write(&query)?;
    let mut buffer = [0u8; 128];
    loop {
        let count = io.read(&mut buffer)?;
        for byte in &buffer[..count] {
            let mut message = decoder.push(*byte);
            while let Some(frame) = message {
                if frame.kind == 0x82 && valid_status(&frame.payload) {
                    return Ok(());
                }
                message = decoder.next_frame();
            }
        }
    }
}

fn valid_status(payload: &[u8]) -> bool {
    payload.len() >= 5 && payload[0] <= 1 && (payload.len() == 5 || payload.len() >= 14)
}

fn adopt<T: DiscoveryPort + 'static>(
    name: &str,
    baud: u32,
    pad: bool,
    port: T,
    token: &CancellationToken,
) -> Result<Box<dyn Gamepad>> {
    let options = ConnectOptions::default();
    let write_timeout = options.write_timeout.unwrap_or(Duration::from_millis(200));
    if pad {
        Ok(Box::new(DeviceSession::from_transport(
            Pokeldn,
            name,
            baud,
            port,
            write_timeout,
            token,
        )?))
    } else {
        Ok(Box::new(DeviceSession::from_transport(
            EasyCon,
            name,
            baud,
            port,
            write_timeout,
            token,
        )?))
    }
}

#[cfg(test)]
mod tests;
