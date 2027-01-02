//! Front conversion layer for template matching.
//!
//! The matching backend is generic (source image + template image + search ROI +
//! mode) and knows nothing about the legacy label format. This thin adapter is the
//! only place that understands the legacy ImgLabel `labelJson` payload: it extracts
//! the embedded template image, the search region and the search method, and hands
//! the backend a plain [`Image`] + [`MatchConfig`].

use base64::{Engine as _, engine::general_purpose::STANDARD};
use easycon_sense::vision::{Image, MatchConfig, Rect, TemplateMode};
use serde_json::Value;

/// Convert a legacy ImgLabel JSON string into a generic template image + match config.
pub fn adapt_label_json(json: &str) -> Result<(Image, MatchConfig), String> {
    let value: Value =
        serde_json::from_str(json).map_err(|error| format!("labelJson 无效: {error}"))?;
    let template = template_image(&value)?;
    let mode = search_mode(&value)?;
    let region = search_region(&value)?;
    Ok((template, MatchConfig { mode, region }))
}

fn template_image(value: &Value) -> Result<Image, String> {
    let encoded: String = value
        .get("ImgBase64")
        .and_then(Value::as_str)
        .unwrap_or_default()
        .chars()
        .filter(|c| !c.is_ascii_whitespace())
        .collect();
    if encoded.is_empty() {
        return Err("labelJson 缺少 ImgBase64 模板图像".to_owned());
    }
    let bytes = STANDARD
        .decode(&encoded)
        .map_err(|error| format!("labelJson ImgBase64 无效: {error}"))?;
    let decoded = image::load_from_memory(&bytes)
        .map_err(|error| format!("labelJson 模板图像解码失败: {error}"))?;
    let pixels = decoded.to_rgb8();
    Image::new(pixels.width(), pixels.height(), pixels.into_raw())
        .map_err(|error| format!("labelJson 模板图像无效: {error}"))
}

fn search_mode(value: &Value) -> Result<TemplateMode, String> {
    match value
        .get("searchMethod")
        .and_then(Value::as_i64)
        .unwrap_or(5)
    {
        0 => Ok(TemplateMode::SqDiff),
        1 => Ok(TemplateMode::SqDiffNormed),
        2 => Ok(TemplateMode::CCorr),
        3 => Ok(TemplateMode::CCorrNormed),
        4 => Ok(TemplateMode::CCoeff),
        5 => Ok(TemplateMode::CCoeffNormed),
        other => Err(format!(
            "labelJson searchMethod 不支持: {other}（应为 0..=5）"
        )),
    }
}

fn search_region(value: &Value) -> Result<Option<Rect>, String> {
    let x = value.get("RangeX").and_then(Value::as_i64).unwrap_or(0);
    let y = value.get("RangeY").and_then(Value::as_i64).unwrap_or(0);
    let width = value.get("RangeWidth").and_then(Value::as_i64).unwrap_or(0);
    let height = value
        .get("RangeHeight")
        .and_then(Value::as_i64)
        .unwrap_or(0);
    if [x, y, width, height] == [0; 4] {
        return Ok(None);
    }
    if x < 0 || y < 0 || width <= 0 || height <= 0 {
        return Err("labelJson 搜索区域必须为非负且非空".to_owned());
    }
    let rect = Rect {
        x: x as u32,
        y: y as u32,
        width: width as u32,
        height: height as u32,
    };
    if rect.x.checked_add(rect.width).is_none() || rect.y.checked_add(rect.height).is_none() {
        return Err("labelJson 搜索区域溢出".to_owned());
    }
    Ok(Some(rect))
}

#[cfg(test)]
mod tests {
    use super::*;

    const PNG_1X1: &str = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    #[test]
    fn adapts_image_mode_and_region() {
        let json = format!(
            r#"{{"searchMethod":3,"ImgBase64":"{PNG_1X1}","RangeX":1,"RangeY":2,"RangeWidth":3,"RangeHeight":4}}"#
        );
        let (image, config) = adapt_label_json(&json).unwrap();
        assert_eq!((image.width(), image.height()), (1, 1));
        assert_eq!(config.mode, TemplateMode::CCorrNormed);
        assert_eq!(
            config.region,
            Some(Rect {
                x: 1,
                y: 2,
                width: 3,
                height: 4
            })
        );
    }

    #[test]
    fn zero_region_means_full_frame_and_default_mode() {
        let json = format!(r#"{{"ImgBase64":"{PNG_1X1}"}}"#);
        let (_, config) = adapt_label_json(&json).unwrap();
        assert_eq!(config.mode, TemplateMode::CCoeffNormed);
        assert_eq!(config.region, None);
    }

    #[test]
    fn rejects_bad_json_missing_image_and_bad_method() {
        assert!(
            adapt_label_json("not-json")
                .unwrap_err()
                .contains("labelJson 无效")
        );
        assert!(adapt_label_json("{}").unwrap_err().contains("ImgBase64"));
        let json = format!(r#"{{"searchMethod":9,"ImgBase64":"{PNG_1X1}"}}"#);
        assert!(
            adapt_label_json(&json)
                .unwrap_err()
                .contains("searchMethod")
        );
    }
}
