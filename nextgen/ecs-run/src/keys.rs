//! Key codes and stick geometry, ported from `src/EasyCon.Script/NSKeys.cs`
//! and `ICGamePad.cs` (`GamePadKey`). Names are matched case-insensitively.

/// `GamePadKey` numeric code for a canonical key name, or `None`.
pub fn key_code(name: &str) -> Option<u32> {
    Some(match name.to_ascii_uppercase().as_str() {
        "A" => 3,
        "B" => 2,
        "X" => 4,
        "Y" => 1,
        "L" => 5,
        "R" => 6,
        "ZL" => 7,
        "ZR" => 8,
        "PLUS" => 10,
        "MINUS" => 9,
        "LCLICK" => 11,
        "RCLICK" => 12,
        "HOME" => 13,
        "CAPTURE" => 14,
        "LEFT" => 22,
        "RIGHT" => 18,
        "UP" => 16,
        "DOWN" => 20,
        "DOWNLEFT" => 21,
        "DOWNRIGHT" => 19,
        "UPLEFT" => 23,
        "UPRIGHT" => 17,
        "LS" => 32,
        "RS" => 33,
        _ => return None,
    })
}

/// Stick index for the event log: `LS` -> 0, `RS` -> 1.
pub fn stick_index(stick: &str) -> Option<u32> {
    match stick.to_ascii_uppercase().as_str() {
        "LS" => Some(0),
        "RS" => Some(1),
        _ => None,
    }
}

/// Canonical key name for a `GamePadKey` numeric code (reverse of [`key_code`]).
/// Used by the mock console backend to render `[MOCK] Button {name} …`.
pub fn key_name(code: u32) -> Option<&'static str> {
    Some(match code {
        3 => "A",
        2 => "B",
        4 => "X",
        1 => "Y",
        5 => "L",
        6 => "R",
        7 => "ZL",
        8 => "ZR",
        10 => "PLUS",
        9 => "MINUS",
        11 => "LCLICK",
        12 => "RCLICK",
        13 => "HOME",
        14 => "CAPTURE",
        22 => "LEFT",
        18 => "RIGHT",
        16 => "UP",
        20 => "DOWN",
        21 => "DOWNLEFT",
        19 => "DOWNRIGHT",
        23 => "UPLEFT",
        17 => "UPRIGHT",
        32 => "LS",
        33 => "RS",
        _ => return None,
    })
}

/// Stick name for the event log index: 0 -> `LS`, 1 -> `RS`.
pub fn stick_name(index: u32) -> Option<&'static str> {
    match index {
        0 => Some("LS"),
        1 => Some("RS"),
        _ => None,
    }
}

/// Direction word or numeric angle -> degrees (`NSKeys.CheckDirection`).
pub fn direction_degree(direction: &str) -> Option<f64> {
    if let Ok(n) = direction.parse::<i64>() {
        return if n >= 0 { Some(n as f64) } else { None };
    }
    Some(match direction.to_ascii_uppercase().as_str() {
        "UP" => 90.0,
        "DOWN" => 270.0,
        "LEFT" => 180.0,
        "RIGHT" => 0.0,
        "UPLEFT" => 135.0,
        "UPRIGHT" => 45.0,
        "DOWNLEFT" => 225.0,
        "DOWNRIGHT" => 315.0,
        "RESET" => -1.0,
        _ => return None,
    })
}

/// Degrees + amplitude -> stick `(x, y)` bytes (`NSKeys.GetXYFromDegree`).
pub fn degree_to_xy(rdegree: f64, amplitude: f64) -> (u8, u8) {
    const CENTER: f64 = 128.0;
    if rdegree == -1.0 {
        return (128, 128);
    }
    let amplitude = amplitude.clamp(0.0, 1.0);
    let radian = rdegree * std::f64::consts::PI / 180.0;
    // shortcut: C# Math.Round(...,4) is banker's rounding; f64::round is
    // half-away-from-zero. Only matters at exact .00005 midpoints — upgrade
    // when a corpus direction hits one.
    let round4 = |v: f64| (v * 10000.0).round() / 10000.0;
    let dy = round4((radian.tan() * radian.cos().signum()).clamp(-1.0, 1.0));
    let dx = if radian == 0.0 {
        1.0
    } else {
        round4((1.0 / radian.tan() * radian.sin().signum()).clamp(-1.0, 1.0))
    };
    let dx = dx * amplitude;
    let dy = dy * amplitude;
    let x = ((dx + 1.0) * CENTER).clamp(0.0, 255.0) as u8;
    let y = ((-dy + 1.0) * CENTER).clamp(0.0, 255.0) as u8;
    (x, y)
}
