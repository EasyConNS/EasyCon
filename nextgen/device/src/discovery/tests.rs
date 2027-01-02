use super::*;
use crate::{GamepadBackend, Transport};
use std::{
    collections::VecDeque,
    io::{self, Read, Write},
    sync::{Arc, Mutex},
    time::Duration,
};

#[derive(Default)]
struct Events {
    writes: Vec<(u32, Vec<u8>)>,
    rates: Vec<u32>,
    closed: usize,
}

#[derive(Default)]
struct Wire {
    events: Arc<Mutex<Events>>,
    rate: u32,
    winner: u32,
    pad: bool,
    reject_fast: bool,
    boot: bool,
    reject_report: bool,
    eof: bool,
    blocked: bool,
    cancel: Option<CancellationToken>,
    input: VecDeque<u8>,
}

impl Wire {
    fn new(winner: u32, pad: bool) -> Self {
        let mut wire = Wire::default();
        wire.winner = winner;
        wire.pad = pad;
        wire
    }

    fn connect(mut self) -> Result<Box<dyn Gamepad>> {
        self.rate = 115_200;
        let token = self.cancel.clone().unwrap_or_default();
        detect("test", self, &token, Duration::from_millis(25))
    }
}

impl DiscoveryPort for Wire {
    fn pending(&self) -> Result<u32> {
        Ok(u32::from(self.blocked))
    }
    fn set_rate(&mut self, rate: u32) -> Result<bool> {
        self.events.lock().unwrap().rates.push(rate);
        if self.reject_fast && rate == 921_600 {
            return Ok(false);
        }
        self.rate = rate;
        Ok(true)
    }
    fn discard_input(&mut self) -> Result<()> {
        self.input.clear();
        Ok(())
    }
}

impl Transport for Wire {
    fn set_timeout(&mut self, _: Duration) -> io::Result<()> {
        Ok(())
    }
}
impl Drop for Wire {
    fn drop(&mut self) {
        self.events.lock().unwrap().closed += 1;
    }
}
impl Read for Wire {
    fn read(&mut self, bytes: &mut [u8]) -> io::Result<usize> {
        if self.eof {
            return Ok(0);
        }
        if self.input.is_empty() {
            return Err(io::ErrorKind::TimedOut.into());
        }
        let count = bytes.len().min(self.input.len()).min(3);
        for byte in &mut bytes[..count] {
            *byte = self.input.pop_front().unwrap();
        }
        Ok(count)
    }
}

const HELLO: &[u8] = &[0xa5, 0xa5, 0x81];
const STATUS: &[u8] = &[0xa5, 0x5a, 1, 0, 2, 2];
impl Write for Wire {
    fn write(&mut self, bytes: &[u8]) -> io::Result<usize> {
        let mut events = self.events.lock().unwrap();
        events.writes.push((self.rate, bytes.to_vec()));
        if let Some(token) = &self.cancel {
            token.cancel();
        }
        if self.rate == self.winner {
            if bytes == HELLO {
                if !self.pad || (self.boot && events.writes.len() == 1) {
                    self.input.extend([0x45, 0x80, 0x80]);
                }
            } else if self.pad && bytes == STATUS {
                let attempt = events.writes.iter().filter(|(_, b)| b == STATUS).count();
                if self.boot && attempt < 3 {
                    self.input.extend([0xa5, 0x5a, 0x58, 2]);
                } else {
                    self.input.extend([0xa5, 0x5a, 2, 0, 0x81, 0, 0x81]);
                    self.input
                        .extend([0xa5, 0x5a, 6, 0, 0x82, 2, 0, 0, 0, 0, 0x84]);
                    self.input
                        .extend([0xa5, 0x5a, 6, 0, 0x82, 0, 0, 0, 0, 0, 0x82]);
                }
            } else if self.pad {
                let code = if self.reject_report { 0xff } else { 0 };
                self.input
                    .extend([0xa5, 0x5a, 2, 0, 0x81, code, 0x81u8.wrapping_add(code)]);
            }
        }
        Ok(bytes.len())
    }
    fn flush(&mut self) -> io::Result<()> {
        panic!("unbounded flush")
    }
}

#[test]
fn ordered_probe_keeps_one_handle_and_uses_the_winning_protocol() {
    for (winner, pad, hellos) in [
        (921_600, false, 2),
        (115_200, false, 3),
        (9_600, false, 4),
        (921_600, true, 3),
    ] {
        let wire = Wire::new(winner, pad);
        let log = wire.events.clone();
        let mut session = wire.connect().unwrap();
        assert_eq!(session.info().baud_rate, winner);
        assert_eq!(
            session.info().backend,
            if pad { "pokeldn" } else { "easycon" }
        );
        {
            let events = log.lock().unwrap();
            assert_eq!(events.closed, 0);
            assert_eq!(
                events.writes.iter().filter(|(_, b)| b == HELLO).count(),
                hellos
            );
            assert_eq!(
                events.writes.iter().filter(|(_, b)| b == STATUS).count(),
                usize::from(pad)
            );
            let neutral = crate::Report::default();
            let packet = if pad {
                Pokeldn.encode_report(&neutral)
            } else {
                EasyCon.encode_report(&neutral)
            };
            assert_eq!(events.writes.last().unwrap(), &(winner, packet.unwrap()));
        }
        session.disconnect().unwrap();
        assert_eq!(log.lock().unwrap().closed, 1);
    }
}

#[test]
fn silence_is_bounded_and_errors_are_grouped_by_protocol() {
    let wire = Wire::default();
    let log = wire.events.clone();
    let Err(DeviceError::ProtocolDetectionFailed { easycon, pokeldn }) = wire.connect() else {
        panic!()
    };
    let DeviceError::ConnectionFailed { attempts } = *easycon else {
        panic!()
    };
    assert_eq!(
        attempts.iter().map(|a| a.baud_rate).collect::<Vec<_>>(),
        [921_600, 115_200, 9_600]
    );
    let DeviceError::ConnectionFailed { attempts } = *pokeldn else {
        panic!()
    };
    assert_eq!(attempts.len(), 1);
    assert_eq!(attempts[0].baud_rate, 921_600);
    let events = log.lock().unwrap();
    assert_eq!(events.closed, 1);
    let round = [
        (921_600, HELLO),
        (115_200, HELLO),
        (9_600, HELLO),
        (921_600, STATUS),
    ];
    assert_eq!(
        events
            .writes
            .iter()
            .map(|(r, b)| (*r, b.as_slice()))
            .collect::<Vec<_>>(),
        round.repeat(4)
    );
    assert_eq!(events.rates.len(), 13);
}

#[test]
fn rejected_speed_and_reset_during_boot() {
    let mut wire = Wire::new(9_600, false);
    wire.reject_fast = true;
    let log = wire.events.clone();
    let session = wire.connect().unwrap();
    assert_eq!(session.info().baud_rate, 9_600);
    assert_eq!(log.lock().unwrap().writes[0].0, 115_200);
    let mut wire = Wire::new(921_600, true);
    wire.boot = true;
    let log = wire.events.clone();
    let session = wire.connect().unwrap();
    assert_eq!(session.info().backend, "pokeldn");
    assert_eq!(
        log.lock()
            .unwrap()
            .writes
            .iter()
            .filter(|(_, b)| b == STATUS)
            .count(),
        3
    );
}

#[test]
fn cancellation_unplug_drain_and_session_errors_never_fall_through() {
    for mut wire in [
        Wire::default(),
        Wire::default(),
        Wire::default(),
        Wire::default(),
    ]
    .into_iter()
    .enumerate()
    {
        match wire.0 {
            0 => wire.1.cancel = Some(CancellationToken::new()),
            1 => wire.1.eof = true,
            2 => wire.1.blocked = true,
            _ => {
                wire.1.winner = 921_600;
                wire.1.pad = true;
                wire.1.reject_report = true;
            }
        }
        let log = wire.1.events.clone();
        let err = wire.1.connect().err().unwrap();
        let events = log.lock().unwrap();
        assert_eq!(events.closed, 1);
        match wire.0 {
            0 => assert_eq!(err, DeviceError::Cancelled),
            1 | 2 => assert!(matches!(err, DeviceError::Io { .. })),
            _ => assert!(matches!(err, DeviceError::CleanupFailed { .. })),
        }
        assert_eq!(
            events.writes.iter().filter(|(_, b)| b == HELLO).count(),
            [1, 1, 0, 3][wire.0]
        );
    }
}
