use std::{
    io::{self, Read, Write},
    time::Duration,
};

use serialport::{ClearBuffer, DataBits, FlowControl, Parity, SerialPort, StopBits};

use crate::{DeviceError, Result};

/// A caller-supplied transport must honor finite read/write timeouts and release its port on Drop.
pub trait Transport: Read + Write + Send {
    fn set_timeout(&mut self, timeout: Duration) -> io::Result<()>;
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct LinePolicy {
    pub dtr_on_open: bool,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct PortInfo {
    pub name: String,
    pub usb_vendor_id: Option<u16>,
    pub usb_product_id: Option<u16>,
    pub serial_number: Option<String>,
    /// Whether real hardware backs this port. USB/Bluetooth/PCI ports are always
    /// valid; a platform `ttyS*` slot is valid only when sysfs shows a device-tree
    /// node, an ACPI/PNP firmware node, a USB ancestor or a detected UART type.
    /// Empty `serial8250` placeholder slots are invalid (phantom-port filtering,
    /// design §3.5; user m01478).
    pub valid: bool,
}

/// Enumeration only; no port is opened or automatically probed. Every port is
/// returned with a [`PortInfo::valid`] flag; callers decide whether to hide the
/// invalid (phantom) ones (`port --list` does by default, `--all` shows them).
pub fn ports() -> Result<Vec<PortInfo>> {
    serialport::available_ports()
        .map_err(|error| DeviceError::io("enumerate", error.into()))
        .map(|ports| {
            ports
                .into_iter()
                .map(|port| {
                    let (usb_vendor_id, usb_product_id, serial_number, hardware) =
                        match port.port_type {
                            serialport::SerialPortType::UsbPort(info) => {
                                (Some(info.vid), Some(info.pid), info.serial_number, true)
                            }
                            serialport::SerialPortType::BluetoothPort
                            | serialport::SerialPortType::PciPort => (None, None, None, true),
                            serialport::SerialPortType::Unknown => (None, None, None, false),
                        };
                    let valid = hardware || platform_port_valid(&port.port_name);
                    PortInfo {
                        name: port.port_name,
                        usb_vendor_id,
                        usb_product_id,
                        serial_number,
                        valid,
                    }
                })
                .collect()
        })
}

/// A platform (non-USB) tty port is valid only if sysfs shows real hardware
/// behind it. Bare `serial8250` placeholder slots (the empty `/dev/ttyS*` the
/// kernel pre-registers) expose none of these signals and are filtered out.
#[cfg(target_os = "linux")]
fn platform_port_valid(name: &str) -> bool {
    let tty = name.rsplit('/').next().unwrap_or(name);
    let device = format!("/sys/class/tty/{tty}/device");
    let of_node = std::path::Path::new(&format!("{device}/of_node")).exists();
    let firmware_node = std::path::Path::new(&format!("{device}/firmware_node")).exists();
    let usb_ancestor = std::fs::read_link(&device)
        .map(|link| link.to_string_lossy().contains("usb"))
        .unwrap_or(false);
    let uart_type = std::fs::read_to_string(format!("/sys/class/tty/{tty}/type"))
        .ok()
        .and_then(|text| text.trim().parse::<u32>().ok())
        .unwrap_or(0);
    platform_signals_valid(of_node, firmware_node, usb_ancestor, uart_type)
}

/// Pure validity decision from the sysfs hardware signals, split out so the
/// heuristic can be unit-tested without real ports. A phantom `serial8250` slot
/// has none of them (no device-tree/ACPI node, no USB ancestor, UART type 0).
#[cfg(target_os = "linux")]
fn platform_signals_valid(
    of_node: bool,
    firmware_node: bool,
    usb_ancestor: bool,
    uart_type: u32,
) -> bool {
    of_node || firmware_node || usb_ancestor || uart_type != 0
}

/// macOS/Windows enumeration already yields only real ports.
#[cfg(not(target_os = "linux"))]
fn platform_port_valid(_name: &str) -> bool {
    true
}

pub struct NativeTransport(Box<dyn SerialPort>);

impl NativeTransport {
    pub(crate) fn open(name: &str, baud_rate: u32, lines: LinePolicy) -> Result<Self> {
        let mut port = serialport::new(name, baud_rate)
            .data_bits(DataBits::Eight)
            .parity(Parity::None)
            .stop_bits(StopBits::One)
            .flow_control(FlowControl::None)
            .timeout(Duration::from_millis(10))
            .dtr_on_open(lines.dtr_on_open)
            .open()
            .map_err(|error| DeviceError::io("open", error.into()))?;
        // Lower RTS before DTR to avoid the reset-triggering RTS-high/DTR-low state on ESP boards.
        port.write_request_to_send(false)
            .map_err(|error| DeviceError::io("clear RTS", error.into()))?;
        port.write_data_terminal_ready(false)
            .map_err(|error| DeviceError::io("clear DTR", error.into()))?;
        port.clear(ClearBuffer::All)
            .map_err(|error| DeviceError::io("clear buffers", error.into()))?;
        Ok(Self(port))
    }
}

impl Read for NativeTransport {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        self.0.read(buffer)
    }
}

impl Write for NativeTransport {
    fn write(&mut self, buffer: &[u8]) -> io::Result<usize> {
        self.0.write(buffer)
    }
    fn flush(&mut self) -> io::Result<()> {
        self.0.flush()
    }
}

impl Transport for NativeTransport {
    fn set_timeout(&mut self, timeout: Duration) -> io::Result<()> {
        self.0.set_timeout(timeout).map_err(Into::into)
    }
}

impl crate::discovery::DiscoveryPort for NativeTransport {
    fn pending(&self) -> crate::Result<u32> {
        self.0
            .bytes_to_write()
            .map_err(|error| crate::DeviceError::io("bytes to write", error.into()))
    }

    fn set_rate(&mut self, rate: u32) -> crate::Result<bool> {
        match self.0.set_baud_rate(rate) {
            Ok(()) => Ok(true),
            Err(error) if error.kind() == serialport::ErrorKind::NoDevice => {
                Err(crate::DeviceError::io("set baud rate", error.into()))
            }
            Err(_) => Ok(false),
        }
    }

    fn discard_input(&mut self) -> crate::Result<()> {
        self.0
            .clear(ClearBuffer::Input)
            .map_err(|error| crate::DeviceError::io("clear input", error.into()))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Every USB-backed port must be reported valid regardless of platform.
    #[test]
    fn usb_ports_are_always_valid() {
        let ports = ports().expect("enumerate ports");
        for port in ports {
            if port.usb_vendor_id.is_some() {
                assert!(port.valid, "USB port {} must be valid", port.name);
            }
        }
    }

    #[cfg(target_os = "linux")]
    mod validity {
        use super::super::platform_signals_valid;

        #[test]
        fn phantom_serial8250_slot_is_invalid() {
            assert!(!platform_signals_valid(false, false, false, 0));
        }

        #[test]
        fn device_tree_uart_is_valid() {
            assert!(platform_signals_valid(true, false, false, 0));
        }

        #[test]
        fn acpi_pnp_uart_is_valid() {
            assert!(platform_signals_valid(false, true, false, 0));
        }

        #[test]
        fn usb_ancestor_is_valid() {
            assert!(platform_signals_valid(false, false, true, 0));
        }

        #[test]
        fn detected_uart_type_is_valid() {
            assert!(platform_signals_valid(false, false, false, 4));
        }
    }
}
