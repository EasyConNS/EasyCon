//! Basic-vision wiring tests: the interpreter dispatches FRAME/ROI/@label/OCR/
//! OCR_INIT/OCR_CONF to the host `VisionPort`, with .NET-style fallbacks when no
//! port is assembled. A mock port stands in for the `easycon-sense` bridge so the
//! wiring is verified offline (no native OpenCV/Tesseract).

use crate::host::Host;
use crate::interp::Interp;
use crate::value::Value;
use crate::vision::VisionPort;
use crate::{RunOutput, compile_mcu};

/// Records the calls it receives and returns deterministic sentinel values.
struct MockVision {
    last_conf: i32,
}

impl MockVision {
    fn new() -> Self {
        Self { last_conf: 0 }
    }
}

impl VisionPort for MockVision {
    fn frame(&mut self, x: i32, y: i32, w: i32, h: i32) -> Option<String> {
        Some(format!("FRAME:{x},{y},{w},{h}"))
    }
    fn crop(&mut self, image: &str, x: i32, y: i32, w: i32, h: i32) -> Option<String> {
        Some(format!("ROI:{image}:{x},{y},{w},{h}"))
    }
    fn match_label(&mut self, label: &str) -> Option<i32> {
        Some(if label == "hit" { 87 } else { 0 })
    }
    fn ocr(&mut self, x: i32, y: i32, w: i32, h: i32, lang: &str) -> Option<String> {
        self.last_conf = 92;
        Some(format!("OCR:{x},{y},{w},{h}:{lang}"))
    }
    fn ocr_init(&mut self, lang: &str) -> bool {
        lang == "chi_sim" || lang == "eng"
    }
    fn ocr_confidence(&self) -> i32 {
        self.last_conf
    }
}

fn run_with(src: &str, vision: Option<Box<dyn VisionPort>>) -> RunOutput {
    let parsed = easycon_ecs::parse(src);
    assert!(!parsed.has_errors(), "{}", parsed.render_diagnostics());
    let mut host = Host::new();
    host.vision = vision;
    let mut interp = Interp::new(&mut host);
    let error = interp.exec_unit(&parsed.unit.statements).err();
    RunOutput {
        stdout: host.stdout.clone(),
        alerts: host.alerts.clone(),
        events: host.grouped_events(),
        error,
    }
}

fn mock(src: &str) -> RunOutput {
    run_with(src, Some(Box::new(MockVision::new())))
}

fn stdout(src: &str, vision: Option<Box<dyn VisionPort>>) -> Vec<String> {
    let out = run_with(src, vision);
    assert_eq!(out.error, None, "source:\n{src}\nerror: {:?}", out.error);
    out.stdout
}

#[test]
fn frame_no_port_falls_back() {
    assert_eq!(
        stdout("$f = FRAME()\nPRINT $f", None),
        vec!["ERR!!FRAME NOT SUPPORT"]
    );
}

#[test]
fn frame_full_and_region() {
    assert_eq!(
        mock("$f = FRAME()\nPRINT $f").stdout,
        vec!["FRAME:-1,-1,-1,-1"]
    );
    assert_eq!(
        mock("$f = FRAME(1,2,3,4)\nPRINT $f").stdout,
        vec!["FRAME:1,2,3,4"]
    );
}

#[test]
fn roi_crops_via_port() {
    assert_eq!(
        mock("$r = ROI(\"img\",1,2,3,4)\nPRINT $r").stdout,
        vec!["ROI:img:1,2,3,4"]
    );
    assert_eq!(
        stdout("$r = ROI(\"img\",1,2,3,4)\nPRINT $r", None),
        vec!["ERR!!ROI NOT SUPPORT"]
    );
}

#[test]
fn ocr_default_lang_and_confidence() {
    let out = mock("$o = OCR(0,0,10,10)\nPRINT $o\n$c = OCR_CONF()\nPRINT $c");
    assert_eq!(out.error, None);
    assert_eq!(out.stdout, vec!["OCR:0,0,10,10:chi_sim", "92"]);
}

#[test]
fn ocr_explicit_lang() {
    assert_eq!(
        mock("$o = OCR(1,2,3,4,\"eng\")\nPRINT $o").stdout,
        vec!["OCR:1,2,3,4:eng"]
    );
}

#[test]
fn ocr_no_port_falls_back() {
    assert_eq!(
        stdout(
            "$o = OCR(0,0,10,10)\nPRINT $o\n$c = OCR_CONF()\nPRINT $c",
            None
        ),
        vec!["ERR!!OCR NOT SUPPORT", "0"]
    );
}

#[test]
fn ocr_init_reports_engine_availability() {
    assert_eq!(
        mock("$b = OCR_INIT(\"eng\")\nPRINT $b").stdout,
        vec!["true"]
    );
    assert_eq!(
        mock("$b = OCR_INIT(\"xxx\")\nPRINT $b").stdout,
        vec!["false"]
    );
    assert_eq!(
        stdout("$b = OCR_INIT(\"eng\")\nPRINT $b", None),
        vec!["false"]
    );
}

#[test]
fn image_label_returns_confidence() {
    assert_eq!(mock("$m = @hit\nPRINT $m").stdout, vec!["87"]);
    assert_eq!(mock("$m = @miss\nPRINT $m").stdout, vec!["0"]);
}

#[test]
fn image_label_no_port_errors() {
    let out = run_with("$m = @hit", None);
    assert_eq!(out.error.as_deref(), Some("图像标签匹配器未初始化"));
}

#[test]
fn mcu_rejects_basic_vision() {
    for src in [
        "$f = FRAME()",
        "$r = ROI(\"i\",0,0,1,1)",
        "$o = OCR(0,0,1,1)",
        "$b = OCR_INIT(\"eng\")",
        "$c = OCR_CONF()",
        "$m = @hit",
    ] {
        assert!(compile_mcu(src).is_err(), "expected MCU reject: {src}");
    }
}

#[test]
fn vision_port_is_object_safe() {
    // The host stores the port as a trait object; ensure that compiles and a
    // boxed mock can be installed and read back through the public field.
    let mut host = Host::new();
    host.vision = Some(Box::new(MockVision::new()));
    assert!(host.vision.is_some());
    let v = host.vision.as_mut().unwrap();
    assert_eq!(v.match_label("hit"), Some(87));
    let _: Value = Value::Int(v.ocr_confidence());
}
