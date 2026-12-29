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

/// Resolves `@label` names to a template image plus its legacy search
/// mode/region. The run workbench supplies a catalog over the script and
/// application `ImgLabel` directories (native `*.il`, first source wins).
pub trait LabelTemplates {
    fn template(&self, name: &str) -> Option<(Image, MatchConfig)>;
}

/// A directory of raw `<name>.png` templates matched with default settings.
/// Kept for offline/file-backed use; production uses native `*.il` catalogs.
pub struct PngLabelDir(pub PathBuf);

impl LabelTemplates for PngLabelDir {
    fn template(&self, name: &str) -> Option<(Image, MatchConfig)> {
        let image = load_image_file(&self.0.join(format!("{name}.png")))?;
        Some((image, MatchConfig::default()))
    }
}

/// Live capture-card frame source: the latest decoded frame from a video reader.
/// The blocking ECS interpreter pulls frames synchronously through this bridge.
pub struct CaptureFrameProvider {
    reader: crate::video::VideoReader,
}

impl CaptureFrameProvider {
    pub fn new(reader: crate::video::VideoReader) -> Self {
        Self { reader }
    }
}

impl FrameProvider for CaptureFrameProvider {
    fn full_frame(&self) -> Option<Image> {
        let frame = self.reader.latest()?;
        Image::new(frame.format.width, frame.format.height, frame.rgb.to_vec()).ok()
    }
}

/// Resolves `@label` names across ordered `ImgLabel` directories, first source
/// wins (Ordinal-sorted `.il` files). Mirrors the .NET run label scan: script
/// directory then application directory; a shadowed duplicate is recorded for
/// the `同名标签由更早来源胜出` warning line.
pub struct LabelCatalog {
    /// name -> winning `.il` path (first source wins).
    entries: std::collections::BTreeMap<String, PathBuf>,
    /// Shadowed duplicates: (name, losing path).
    pub shadows: Vec<(String, PathBuf)>,
    /// Total `.il` files seen across all directories.
    pub total_files: usize,
}

impl LabelCatalog {
    pub fn scan(dirs: &[PathBuf]) -> Self {
        Self::from_dirs(dirs, false)
    }

    /// Like [`scan`](Self::scan) but walks each directory recursively, including
    /// subdirectories (the `labels convert --recursive` inventory mode).
    pub fn scan_recursive(dirs: &[PathBuf]) -> Self {
        Self::from_dirs(dirs, true)
    }

    fn from_dirs(dirs: &[PathBuf], recursive: bool) -> Self {
        let mut entries = std::collections::BTreeMap::new();
        let mut shadows = Vec::new();
        let mut total_files = 0usize;
        for dir in dirs {
            let mut paths = collect_il_files(dir, recursive);
            paths.sort();
            for path in paths {
                total_files += 1;
                let Some(name) = path
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .filter(|s| !s.is_empty())
                    .map(str::to_owned)
                else {
                    continue;
                };
                if entries.contains_key(&name) {
                    shadows.push((name, path));
                } else {
                    entries.insert(name, path);
                }
            }
        }
        Self {
            entries,
            shadows,
            total_files,
        }
    }

    /// Number of distinct labels selected (first source wins).
    pub fn selected_count(&self) -> usize {
        self.entries.len()
    }

    /// name -> winning `.il` path (first source wins), for inventory/validation.
    pub fn entries(&self) -> &std::collections::BTreeMap<String, PathBuf> {
        &self.entries
    }
}

/// Collect `.il` files under `dir` (case-insensitive extension), optionally
/// recursing into subdirectories. Order is unspecified; callers sort.
fn collect_il_files(dir: &std::path::Path, recursive: bool) -> Vec<PathBuf> {
    let Ok(read) = std::fs::read_dir(dir) else {
        return Vec::new();
    };
    let mut out = Vec::new();
    for entry in read.flatten() {
        let path = entry.path();
        if path.is_dir() {
            if recursive {
                out.extend(collect_il_files(&path, true));
            }
        } else if path.is_file()
            && path
                .extension()
                .and_then(|s| s.to_str())
                .is_some_and(|ext| ext.eq_ignore_ascii_case("il"))
        {
            out.push(path);
        }
    }
    out
}

impl LabelTemplates for LabelCatalog {
    fn template(&self, name: &str) -> Option<(Image, MatchConfig)> {
        let path = self.entries.get(name)?;
        crate::project::load_label_template_at(path).ok()
    }
}

/// ECS vision capability backed by the sense primitives.
pub struct EcsVision {
    frames: Box<dyn FrameProvider>,
    matcher: Option<Box<dyn TemplateMatcher>>,
    ocr: Option<Box<dyn OcrBackend>>,
    /// Resolves `@label` names to native templates (image + search mode/region).
    labels: Box<dyn LabelTemplates>,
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
        labels: Box<dyn LabelTemplates>,
    ) -> Self {
        Self {
            frames,
            matcher,
            ocr,
            labels,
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
        let (template, config) = self.labels.template(label)?;
        let frame = self.frames.full_frame()?;
        let token = CancellationToken::new();
        let m = matcher
            .match_template(&frame, &template, config, &token)
            .ok()?;
        // Normalized modes yield confidence in 0..=1; scale to the ECS 0..=100
        // with the .NET LegacyCli ceiling (向上取整), not banker's rounding.
        Some((m.confidence.unwrap_or(0.0) * 100.0).ceil() as i32)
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
            Box::new(PngLabelDir(PathBuf::from("imglabel"))),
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
            Box::new(PngLabelDir(PathBuf::from("imglabel"))),
        );
        assert!(v.match_label("anything").is_none());
        assert!(v.ocr(0, 0, 1, 1, "eng").is_none());
        assert!(!v.ocr_init("eng"));
        assert_eq!(v.ocr_confidence(), 0);
    }

    struct MockLabels;
    impl LabelTemplates for MockLabels {
        fn template(&self, _name: &str) -> Option<(Image, MatchConfig)> {
            Some((fixture(), MatchConfig::default()))
        }
    }

    /// A matcher returning a fractional confidence to exercise LegacyCli ceil.
    struct FractionalMatcher;
    impl TemplateMatcher for FractionalMatcher {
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
                raw_score: 0.129,
                confidence: Some(0.871),
                implementation: "mock".into(),
            })
        }
    }

    #[test]
    fn label_match_uses_legacy_ceil_and_label_config() {
        let mut v = EcsVision::new(
            Box::new(StaticFrame(fixture())),
            Some(Box::new(FractionalMatcher)),
            None,
            Box::new(MockLabels),
        );
        // 0.871 * 100 = 87.1 → ceil 88 (round would give 87).
        assert_eq!(v.match_label("anything"), Some(88));
    }
}
