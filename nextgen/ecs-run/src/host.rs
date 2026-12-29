//! Recording host: captures `PRINT` lines and pad/wait events in the golden
//! mock format used by `test/EasyCon.Tests/Support/EcsTestHost.cs`.
//!
//! Event group order is fixed: KEY -> KEYST -> STICK -> STICKC -> WAIT ->
//! AMIIBO -> BEEP (within a group, chronological order is preserved).

use std::collections::hash_map::RandomState;
use std::hash::{BuildHasher, Hasher};
use std::time::{Instant, SystemTime, UNIX_EPOCH};

/// Event group tags in storage order.
const GROUPS: [&str; 7] = ["KEY", "KEYST", "STICK", "STICKC", "WAIT", "AMIIBO", "BEEP"];

/// Optional live effect backend injected by the host assembler (workbench).
///
/// The recording [`Host`] always captures events/`PRINT`/`ALERT` for the golden
/// mock contract; when an effects backend is present each call is *also*
/// forwarded here to drive real hardware / wall-clock time / the console. With
/// `None` (the default, used by every differential test) behavior is unchanged:
/// record-only, no device I/O and no real sleep.
pub trait HostEffects: Send {
    /// `WAIT n`: live sleeps `ms` milliseconds; mock records only.
    fn wait(&mut self, ms: i32);
    /// `ClickButtons`: live presses, holds `duration` ms, releases.
    fn key(&mut self, code: u32, duration: i32);
    /// `PressButtons` / `ReleaseButtons` (hold).
    fn key_state(&mut self, code: u32, down: bool);
    /// `SetStick`: hold a stick position.
    fn stick_set(&mut self, stick: u32, x: u8, y: u8);
    /// `ClickStick`: hold a stick position for `duration` ms, then center.
    fn stick_click(&mut self, stick: u32, x: u8, y: u8, duration: i32);
    /// `AMIIBO n`.
    fn amiibo(&mut self, index: u32);
    /// `PRINT` line: live writes to the console as it executes.
    fn print(&mut self, line: String);
    /// `ALERT` message: live writes to the console as it executes.
    fn alert(&mut self, message: String);
}

/// A recording execution host.
pub struct Host {
    /// `PRINT` output lines.
    pub stdout: Vec<String>,
    /// `ALERT` messages (recorded, not forwarded).
    pub alerts: Vec<String>,
    events: Vec<(&'static str, String)>,
    /// PRNG state for `RAND` (splitmix64), seeded from system entropy.
    random_state: u64,
    /// Script start instant; `TIME`/`__TIME__` report elapsed milliseconds.
    start: Instant,
    /// Vision capability backing `FRAME`/`ROI`/`@label`/`OCR`/`OCR_INIT`/`OCR_CONF`.
    /// `None` until the host assembler injects a concrete port; vision calls then
    /// yield the .NET-style `"ERR!!… NOT SUPPORT"` fallback (or error for `@label`).
    pub vision: Option<Box<dyn crate::vision::VisionPort>>,
    /// Live effect backend (device / time / console). `None` = record-only mock.
    pub effects: Option<Box<dyn HostEffects>>,
}

impl Host {
    /// Creates an empty host, seeding the RNG from system entropy and starting
    /// the execution clock.
    pub fn new() -> Self {
        Self {
            stdout: Vec::new(),
            alerts: Vec::new(),
            events: Vec::new(),
            random_state: entropy_seed(),
            start: Instant::now(),
            vision: None,
            effects: None,
        }
    }

    /// Creates a host with a live effect backend (device / time / console).
    /// Events are still recorded so the `events` contract holds.
    pub fn with_effects(effects: Box<dyn HostEffects>) -> Self {
        let mut host = Self::new();
        host.effects = Some(effects);
        host
    }

    /// `RAND(max)` for `max > 0`: a random integer in `[0, max)`. The sequence is
    /// not aligned with the MCU path — the contract is the range, not a specific
    /// sequence. (`max == 0` and `max < 0` are handled by the caller.)
    pub fn random(&mut self, max: u32) -> i32 {
        // splitmix64: a small, fast, well-distributed PRNG (no external crate).
        self.random_state = self.random_state.wrapping_add(0x9E37_79B9_7F4A_7C15);
        let mut z = self.random_state;
        z = (z ^ (z >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
        z ^= z >> 31;
        (z % u64::from(max)) as i32
    }

    /// `TIME()` / `__TIME__`: milliseconds elapsed since this host started.
    pub fn time(&self) -> i32 {
        self.start.elapsed().as_millis() as i32
    }

    /// `ClickButtons`: press and release after `duration` ms.
    pub fn key(&mut self, code: u32, duration: i32) {
        self.events.push(("KEY", format!("KEY {code} {duration}")));
        if let Some(effects) = self.effects.as_mut() {
            effects.key(code, duration);
        }
    }

    /// `PressButtons` / `ReleaseButtons`.
    pub fn key_state(&mut self, code: u32, down: bool) {
        let state = u8::from(down);
        self.events.push(("KEYST", format!("KEYST {code} {state}")));
        if let Some(effects) = self.effects.as_mut() {
            effects.key_state(code, down);
        }
    }

    /// `SetStick`: hold a stick position.
    pub fn stick_set(&mut self, stick: u32, x: u8, y: u8) {
        self.events
            .push(("STICK", format!("STICK {stick} {x} {y}")));
        if let Some(effects) = self.effects.as_mut() {
            effects.stick_set(stick, x, y);
        }
    }

    /// `ClickStick`: hold a stick position for `duration` ms.
    pub fn stick_click(&mut self, stick: u32, x: u8, y: u8, duration: i32) {
        self.events
            .push(("STICKC", format!("STICKC {stick} {x} {y} {duration}")));
        if let Some(effects) = self.effects.as_mut() {
            effects.stick_click(stick, x, y, duration);
        }
    }

    /// `WAIT n`.
    pub fn wait(&mut self, ms: i32) {
        self.events.push(("WAIT", format!("WAIT {ms}")));
        if let Some(effects) = self.effects.as_mut() {
            effects.wait(ms);
        }
    }

    /// `AMIIBO n`.
    pub fn amiibo(&mut self, index: u32) {
        self.events.push(("AMIIBO", format!("AMIIBO {index}")));
        if let Some(effects) = self.effects.as_mut() {
            effects.amiibo(index);
        }
    }

    /// `BEEP f d`: records the event and triggers the platform sound (Windows
    /// Win32 `Beep`; silent on other platforms).
    pub fn beep(&mut self, freq: i32, duration: i32) {
        crate::platform::system_beep(freq.max(0) as u32, duration.max(0) as u32);
        self.events
            .push(("BEEP", format!("BEEP {freq} {duration}")));
    }

    /// `PRINT` line.
    pub fn print(&mut self, line: String) {
        if let Some(effects) = self.effects.as_mut() {
            effects.print(line.clone());
        }
        self.stdout.push(line);
    }

    /// `ALERT` message.
    pub fn alert(&mut self, message: String) {
        if let Some(effects) = self.effects.as_mut() {
            effects.alert(message.clone());
        }
        self.alerts.push(message);
    }

    /// All events flattened in group order (matches `.events` storage order).
    pub fn grouped_events(&self) -> Vec<String> {
        let mut out = Vec::new();
        for group in GROUPS {
            for (tag, line) in &self.events {
                if *tag == group {
                    out.push(line.clone());
                }
            }
        }
        out
    }
}

impl Default for Host {
    fn default() -> Self {
        Self::new()
    }
}

// ── stdlib native holes (PC-only) ───────────────────────────────────────────
// Mirrors the .NET BuiltinCallable implementations so JQ/ENCODE behave the same
// on the PC interpreter. These are MCU-unavailable (see caps.rs): the MCU has
// no JSON parser / text encoder, so codegen rejects them rather than emitting.

/// JQ(json, query): a minimal `.key` / `[index]` path query over JSON.
/// Mirrors ImplJq — any parse/missing-key/bad-index failure yields "".
pub fn jq(json: &str, query: &str) -> String {
    let root: serde_json::Value = match serde_json::from_str(json) {
        Ok(v) => v,
        Err(_) => return String::new(),
    };
    let mut current = &root;
    let bytes = query.as_bytes();
    let mut i = 0;
    while i < bytes.len() {
        match bytes[i] {
            b'.' => {
                i += 1;
                let start = i;
                while i < bytes.len() && bytes[i] != b'.' && bytes[i] != b'[' {
                    i += 1;
                }
                match current.get(&query[start..i]) {
                    Some(v) => current = v,
                    None => return String::new(),
                }
            }
            b'[' => {
                i += 1;
                let start = i;
                while i < bytes.len() && bytes[i] != b']' {
                    i += 1;
                }
                if i >= bytes.len() {
                    return String::new();
                }
                let idx: usize = match query[start..i].parse() {
                    Ok(n) => n,
                    Err(_) => return String::new(),
                };
                i += 1; // skip ']'
                match current.get(idx) {
                    Some(v) => current = v,
                    None => return String::new(),
                }
            }
            _ => i += 1,
        }
    }
    match current {
        serde_json::Value::String(s) => s.clone(),
        serde_json::Value::Bool(true) => "true".to_string(),
        serde_json::Value::Bool(false) => "false".to_string(),
        serde_json::Value::Number(n) => n.to_string(),
        other => other.to_string(), // Array / Object / Null → compact JSON text
    }
}

/// ENCODE(bytes, type): decode a byte array to text. Mirrors ImplStrEncode —
/// "unicode" → UTF-16LE, anything else (incl. "utf8") → UTF-8.
pub fn encode(bytes: &[i32], fmt: &str) -> String {
    let buf: Vec<u8> = bytes.iter().map(|b| (*b & 0xFF) as u8).collect();
    match fmt {
        "unicode" => String::from_utf16le_lossy(&buf),
        _ => String::from_utf8_lossy(&buf).into_owned(),
    }
}

/// Seeds the RNG from system entropy (wall-clock nanos, hasher entropy, pid).
fn entropy_seed() -> u64 {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos() as u64)
        .unwrap_or(0);
    let hasher = RandomState::new().build_hasher().finish();
    let pid = u64::from(std::process::id());
    nanos ^ hasher ^ pid.wrapping_mul(0x2545_F491_4F6C_DD1D)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::{Arc, Mutex};

    #[derive(Clone, Default)]
    struct Recorder(Arc<Mutex<Vec<String>>>);

    impl HostEffects for Recorder {
        fn wait(&mut self, ms: i32) {
            self.0.lock().unwrap().push(format!("wait {ms}"));
        }
        fn key(&mut self, code: u32, duration: i32) {
            self.0
                .lock()
                .unwrap()
                .push(format!("key {code} {duration}"));
        }
        fn key_state(&mut self, code: u32, down: bool) {
            self.0
                .lock()
                .unwrap()
                .push(format!("key_state {code} {down}"));
        }
        fn stick_set(&mut self, stick: u32, x: u8, y: u8) {
            self.0
                .lock()
                .unwrap()
                .push(format!("stick_set {stick} {x} {y}"));
        }
        fn stick_click(&mut self, stick: u32, x: u8, y: u8, duration: i32) {
            self.0
                .lock()
                .unwrap()
                .push(format!("stick_click {stick} {x} {y} {duration}"));
        }
        fn amiibo(&mut self, index: u32) {
            self.0.lock().unwrap().push(format!("amiibo {index}"));
        }
        fn print(&mut self, line: String) {
            self.0.lock().unwrap().push(format!("print {line}"));
        }
        fn alert(&mut self, message: String) {
            self.0.lock().unwrap().push(format!("alert {message}"));
        }
    }

    #[test]
    fn mock_host_records_without_effects() {
        let mut host = Host::new();
        host.key(3, 50);
        host.wait(100);
        host.print("hi".into());
        assert!(host.effects.is_none());
        assert_eq!(host.stdout, vec!["hi"]);
        assert_eq!(host.grouped_events(), vec!["KEY 3 50", "WAIT 100"]);
    }

    #[test]
    fn live_host_forwards_and_still_records() {
        let rec = Recorder::default();
        let mut host = Host::with_effects(Box::new(rec.clone()));
        host.key(3, 50);
        host.key_state(2, true);
        host.stick_set(0, 128, 128);
        host.stick_click(1, 200, 100, 30);
        host.wait(100);
        host.amiibo(2);
        host.print("hi".into());
        host.alert("warn".into());
        assert_eq!(host.stdout, vec!["hi"]);
        assert_eq!(host.alerts, vec!["warn"]);
        assert_eq!(
            host.grouped_events(),
            vec![
                "KEY 3 50",
                "KEYST 2 1",
                "STICK 0 128 128",
                "STICKC 1 200 100 30",
                "WAIT 100",
                "AMIIBO 2"
            ]
        );
        let calls = rec.0.lock().unwrap().clone();
        assert_eq!(
            calls,
            vec![
                "key 3 50",
                "key_state 2 true",
                "stick_set 0 128 128",
                "stick_click 1 200 100 30",
                "wait 100",
                "amiibo 2",
                "print hi",
                "alert warn"
            ]
        );
    }
}
