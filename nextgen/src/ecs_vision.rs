//! Bridge from the ECS PC interpreter's vision capability port
//! ([`easycon_ecs_run::VisionPort`]) onto the `easycon-sense` vision primitives
//! (capture / template match / OCR / crop).
//!
//! This is the production backing the host assembler injects into
//! `easycon_ecs_run::Host::vision`. The interpreter knows only the capability
//! port; this module is the integration. It mirrors the .NET composition root:
//! `ICaptureSource` → [`FrameProvider`], `IVisionService` → [`TemplateMatcher`] +
//! [`Image::crop`], `IOcrService` → [`OcrBackend`].
//!
//! The frame source, matcher and OCR backend are all injectable so the bridge is
//! testable offline with a static/mock frame and mock backends (no native
//! OpenCV/Tesseract). A real host supplies a capture-card frame provider,
//! `create_template_matcher(OpenCv5)` and `create_ocr(...)`.
//!
//! NOTE: building `easycon-sense` requires the system packages listed in
//! `nextgen/README.md` (`libudev-dev` / `libasound2-dev` / `clang`+`libclang`
//! for `ccap-rs` bindgen). With those installed this module and its offline
//! tests compile and pass.

use std::path::{Path, PathBuf};

use base64::Engine;
use tokio_util::sync::CancellationToken;

use crate::vision::{Image, MatchConfig, OcrBackend, Rect, TemplateMatcher};
use easycon_ecs_run::VisionPort;

/// Supplies the current full frame for `FRAME`/`@label`/`OCR`. Injectable so a
/// file/mock source can stand in for a capture card offline.
pub trait FrameProvider {
    fn full_frame(&self) -> Option<Image>;
}

/// A fixed in-memory frame (mock / test fixture).
pub struct StaticFrame(pub Image);

impl FrameProvider for StaticFrame {
    fn full_frame(&self) -> Option<Image> {
        Some(self.0.clone())
    }
}

/// A frame loaded from a PNG file on demand (file-backed offline source).
pub struct PngFileFrame(pub PathBuf);

impl FrameProvider for PngFileFrame {
    fn full_frame(&self) -> Option<Image> {
        load_image_file(&self.0)
    }
}

/// ECS vision capability backed by the sense primitives.
pub struct EcsVision {
    frames: Box<dyn FrameProvider>,
    matcher: Option<Box<dyn TemplateMatcher>>,
    ocr: Option<Box<dyn OcrBackend>>,
    /// Directory holding `imglabel/<name>.png` templates for `@label`.
    label_dir: PathBuf,
    /// Confidence (0..=100) of the most recent `OCR`, for `OCR_CONF`.
    last_conf: i32,
}

impl EcsVision {
    /// Assembles the bridge. `matcher`/`ocr` may be `None` when that capability
    /// is not available; the corresponding functions then report unavailable.
    pub fn new(
        frames: Box<dyn FrameProvider>,
        matcher: Option<Box<dyn TemplateMatcher>>,
        ocr: Option<Box<dyn OcrBackend>>,
        label_dir: PathBuf,
    ) -> Self {
        Self {
            frames,
            matcher,
            ocr,
            label_dir,
            last_conf: 0,
        }
    }
}

impl VisionPort for EcsVision {
    fn frame(&mut self, x: i32, y: i32, w: i32, h: i32) -> Option<String> {
        let full = self.frames.full_frame()?;
        // Non-positive size means the full frame (.NET FRAME() passes -1).
        let img = if w <= 0 || h <= 0 {
            full
        } else {
            full.crop(region(x, y, w, h)?).ok()?
        };
        encode_png(&img)
    }

    fn crop(&mut self, image: &str, x: i32, y: i32, w: i32, h: i32) -> Option<String> {
        let img = decode_png(image)?;
        let cropped = img.crop(region(x, y, w, h)?).ok()?;
        encode_png(&cropped)
    }

    fn match_label(&mut self, label: &str) -> Option<i32> {
        let matcher = self.matcher.as_mut()?;
        let template = load_image_file(&self.label_dir.join(format!("{label}.png")))?;
        let frame = self.frames.full_frame()?;
        let token = CancellationToken::new();
        let m = matcher
            .match_template(&frame, &template, MatchConfig::default(), &token)
            .ok()?;
        // Normalized modes yield confidence in 0..=1; scale to the ECS 0..=100.
        Some((m.confidence.unwrap_or(0.0) * 100.0).round() as i32)
    }

    fn ocr(&mut self, x: i32, y: i32, w: i32, h: i32, _lang: &str) -> Option<String> {
        let ocr = self.ocr.as_mut()?;
        let frame = self.frames.full_frame()?;
        let region = if w > 0 && h > 0 {
            region(x, y, w, h)
        } else {
            None
        };
        let token = CancellationToken::new();
        let result = ocr.recognize(&frame, region, &token).ok()?;
        self.last_conf = result
            .confidence()
            .map(|c| (c * 100.0).round() as i32)
            .unwrap_or(0);
        Some(result.text)
    }

    fn ocr_init(&mut self, _lang: &str) -> bool {
        // The backend is assembled with its language by the host; init reports
        // availability. Per-language engine management is the assembler's concern.
        self.ocr.is_some()
    }

    fn ocr_confidence(&self) -> i32 {
        self.last_conf
    }
}

/// Builds a non-empty ROI rect from signed ECS coordinates, rejecting negatives.
fn region(x: i32, y: i32, w: i32, h: i32) -> Option<Rect> {
    if x < 0 || y < 0 || w <= 0 || h <= 0 {
        return None;
    }
    Some(Rect {
        x: x as u32,
        y: y as u32,
        width: w as u32,
        height: h as u32,
    })
}

/// Encodes an RGB8 image as a base64 PNG string (the ECS image currency).
fn encode_png(img: &Image) -> Option<String> {
    let rgb = image::RgbImage::from_raw(img.width(), img.height(), img.rgb().to_vec())?;
    let mut buf = Vec::new();
    image::DynamicImage::ImageRgb8(rgb)
        .write_to(&mut std::io::Cursor::new(&mut buf), image::ImageFormat::Png)
        .ok()?;
    Some(base64::engine::general_purpose::STANDARD.encode(buf))
}

/// Decodes a base64 PNG string into an RGB8 image.
fn decode_png(b64: &str) -> Option<Image> {
    let bytes = base64::engine::general_purpose::STANDARD.decode(b64).ok()?;
    image_from_bytes(&bytes)
}

/// Loads a raw PNG file into an RGB8 image.
fn load_image_file(path: &Path) -> Option<Image> {
    let bytes = std::fs::read(path).ok()?;
    image_from_bytes(&bytes)
}

fn image_from_bytes(bytes: &[u8]) -> Option<Image> {
    let rgb = image::load_from_memory(bytes).ok()?.to_rgb8();
    let (w, h) = rgb.dimensions();
    Image::new(w, h, rgb.into_raw()).ok()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::vision::{
        MatchConfig, OcrBackendKind, OcrBox, OcrResult, Point, TemplateBackendKind, TemplateMatch,
    };

    /// A 2x2 RGB8 fixture frame.
    fn fixture() -> Image {
        Image::new(2, 2, vec![0u8; 2 * 2 * 3]).unwrap()
    }

    struct MockMatcher;
    impl TemplateMatcher for MockMatcher {
        fn kind(&self) -> TemplateBackendKind {
            TemplateBackendKind::OpenCv5
        }
        fn match_template(
            &mut self,
            _image: &Image,
            _template: &Image,
            _config: MatchConfig,
            _token: &CancellationToken,
        ) -> crate::vision::Result<TemplateMatch> {
            Ok(TemplateMatch {
                source: None,
                search: Rect {
                    x: 0,
                    y: 0,
                    width: 2,
                    height: 2,
                },
                bounds: Rect {
                    x: 0,
                    y: 0,
                    width: 1,
                    height: 1,
                },
                mode: crate::vision::TemplateMode::SqDiffNormed,
                raw_score: 0.13,
                confidence: Some(0.87),
                implementation: "mock".into(),
            })
        }
    }

    struct MockOcr;
    impl OcrBackend for MockOcr {
        fn kind(&self) -> OcrBackendKind {
            OcrBackendKind::Tesseract
        }
        fn recognize(
            &mut self,
            _image: &Image,
            _region: Option<Rect>,
            _token: &CancellationToken,
        ) -> crate::vision::Result<OcrResult> {
            Ok(OcrResult {
                source: None,
                region: Rect {
                    x: 0,
                    y: 0,
                    width: 2,
                    height: 2,
                },
                kind: OcrBackendKind::Tesseract,
                text: "hello".into(),
                boxes: vec![OcrBox {
                    text: "hello".into(),
                    confidence: Some(0.92),
                    polygon: [Point { x: 0.0, y: 0.0 }; 4],
                }],
                profile: "mock".into(),
            })
        }
    }

    fn bridge() -> EcsVision {
        EcsVision::new(
            Box::new(StaticFrame(fixture())),
            Some(Box::new(MockMatcher)),
            Some(Box::new(MockOcr)),
            PathBuf::from("imglabel"),
        )
    }

    #[test]
    fn frame_full_and_region_round_trip() {
        let mut v = bridge();
        let full = v.frame(-1, -1, -1, -1).expect("full frame");
        let img = decode_png(&full).expect("decode");
        assert_eq!((img.width(), img.height()), (2, 2));
        let roi = v.frame(0, 0, 1, 1).expect("region");
        let cropped = decode_png(&roi).expect("decode crop");
        assert_eq!((cropped.width(), cropped.height()), (1, 1));
    }

    #[test]
    fn crop_round_trips() {
        let mut v = bridge();
        let full = v.frame(-1, -1, -1, -1).unwrap();
        let roi = v.crop(&full, 0, 0, 1, 1).expect("crop");
        let img = decode_png(&roi).unwrap();
        assert_eq!((img.width(), img.height()), (1, 1));
        assert!(v.crop(&full, -1, 0, 1, 1).is_none(), "negative origin");
    }

    #[test]
    fn ocr_text_and_confidence() {
        let mut v = bridge();
        assert_eq!(v.ocr(0, 0, 2, 2, "eng").as_deref(), Some("hello"));
        assert_eq!(v.ocr_confidence(), 92);
        assert!(v.ocr_init("eng"));
    }

    #[test]
    fn unavailable_capabilities_report_none() {
        let mut v = EcsVision::new(
            Box::new(StaticFrame(fixture())),
            None,
            None,
            PathBuf::from("imglabel"),
        );
        assert!(v.match_label("anything").is_none());
        assert!(v.ocr(0, 0, 1, 1, "eng").is_none());
        assert!(!v.ocr_init("eng"));
        assert_eq!(v.ocr_confidence(), 0);
    }
}
