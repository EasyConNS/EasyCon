//! PC vision capability port.
//!
//! The TreeWalk interpreter calls these methods for the basic vision functions
//! (`FRAME`/`ROI`/`@label`/`OCR`/`OCR_INIT`/`OCR_CONF`); the host assembler
//! injects a concrete backing. This mirrors the .NET capability ports
//! `ICaptureSource` / `IVisionService` / `IOcrService` collapsed onto the basic
//! vision surface — the runtime knows the capability, not the integration.
//!
//! The image currency is a base64-encoded PNG string (as in .NET
//! `ImageRef.FromBase64` / `CropToBase64`). A `None` return means the capability
//! is not assembled; the interpreter then yields the .NET-style
//! `"ERR!!… NOT SUPPORT"` fallback rather than mis-executing.
//!
//! Vision is MCU-unavailable (see `caps.rs`): it never lowers to bytecode.

/// Capability port backing the basic ECS vision functions.
///
/// Implementations live outside this crate (e.g. an `easycon-sense` bridge over
/// the capture / template-match / OCR primitives). Tests inject a mock.
pub trait VisionPort {
    /// `FRAME(x, y, w, h)`: capture a screen region as base64 PNG. Non-positive
    /// width or height means the full frame (`.NET` `FRAME()` passes `-1`).
    /// `None` when no capture source is assembled.
    fn frame(&mut self, x: i32, y: i32, w: i32, h: i32) -> Option<String>;

    /// `ROI(img, x, y, w, h)`: crop a base64 PNG to a region, returning base64
    /// PNG. `None` when vision is unavailable or the crop is invalid.
    fn crop(&mut self, image: &str, x: i32, y: i32, w: i32, h: i32) -> Option<String>;

    /// `@label`: match a named `imglabel/` template against the current frame,
    /// returning a confidence in `0..=100`. `None` when unavailable.
    fn match_label(&mut self, label: &str) -> Option<i32>;

    /// `OCR(x, y, w, h, lang)`: recognize text in a region of the current frame.
    /// `None` when OCR is unavailable.
    fn ocr(&mut self, x: i32, y: i32, w: i32, h: i32, lang: &str) -> Option<String>;

    /// `OCR_INIT(lang)`: pre-initialize an engine for `lang`; true on success.
    fn ocr_init(&mut self, lang: &str) -> bool;

    /// `OCR_CONF()`: confidence (`0..=100`) of the most recent `OCR`.
    fn ocr_confidence(&self) -> i32;
}
