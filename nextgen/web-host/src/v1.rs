//! `/api/v1` owner-lease surface.
//!
//! The route implementation lives in [`crate::v1_api`]; this module keeps the
//! public token constant and router entry point used by the serve host.

use crate::lease::OWNER_HEADER;
use axum::{Router, http::StatusCode, http::header, response::Response};

use crate::flow::FlowState;

/// Temporary fixed bearer token, matching `ApiAuth.DefaultToken` in the .NET
/// host. It is for local integration only and is not a security boundary.
pub const API_TOKEN: &str = "easycon-token-test";

/// `/api/v1` routes; every route behind this router requires a bearer token.
pub fn router() -> Router<FlowState> {
    crate::v1_api::router()
}

#[cfg(test)]
mod tests {
    use std::path::PathBuf;
    use std::time::Duration;

    use axum::{
        body::Body,
        http::{Method, Request},
    };
    use serde_json::Value;
    use tower::ServiceExt;

    use super::*;
    use crate::{
        flow::{FlowState, serve_router},
        hardware::Hardware,
        lease::LeasePolicy,
    };

    const AUTHORITY: &str = "127.0.0.1:19391";

    fn state_with_ttl(ttl: Duration) -> FlowState {
        FlowState::with_lease_policy(
            Hardware::new(),
            PathBuf::from("/tmp/app"),
            LeasePolicy::new(ttl),
        )
    }

    fn app(state: FlowState) -> Router {
        serve_router(state, AUTHORITY.into())
    }

    fn request(method: Method, uri: &str, body: &str) -> Request<Body> {
        Request::builder()
            .method(method)
            .uri(uri)
            .header("host", AUTHORITY)
            .header("authorization", format!("Bearer {API_TOKEN}"))
            .header("content-type", "application/json")
            .body(Body::from(body.to_owned()))
            .unwrap()
    }

    async fn json_of(response: Response) -> Value {
        let bytes = axum::body::to_bytes(response.into_body(), usize::MAX)
            .await
            .unwrap();
        serde_json::from_slice(&bytes).unwrap_or(Value::Null)
    }

    #[tokio::test]
    async fn v1_requires_a_bearer_token() {
        let app = app(state_with_ttl(Duration::from_secs(60)));
        let response = app
            .clone()
            .oneshot(
                Request::builder()
                    .uri("/api/v1/health")
                    .header("host", AUTHORITY)
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::UNAUTHORIZED);
        assert_eq!(
            response
                .headers()
                .get(header::WWW_AUTHENTICATE)
                .and_then(|v| v.to_str().ok()),
            Some("Bearer")
        );
        assert_eq!(json_of(response).await["error"]["code"], "unauthorized");

        let response = app
            .oneshot(
                Request::builder()
                    .uri("/api/v1/leases")
                    .header("host", AUTHORITY)
                    .header("authorization", "Bearer wrong")
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::UNAUTHORIZED);
    }

    #[tokio::test]
    async fn health_advertises_owner_support() {
        let response = app(state_with_ttl(Duration::from_secs(60)))
            .oneshot(request(Method::GET, "/api/v1/health", ""))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        let json = json_of(response).await;
        assert_eq!(json["ok"], true);
        assert_eq!(json["service"], "easycon");
        assert_eq!(json["apiVersion"], 1);
        assert_eq!(json["supportsOwner"], true);
        assert_eq!(json["serviceVersion"], crate::PRODUCT_VERSION);
        assert_eq!(json["serverId"].as_str().unwrap().len(), 32);
        assert!(json["startedAt"].as_str().unwrap().ends_with('Z'));
    }

    #[tokio::test]
    async fn oversized_body_is_413_envelope() {
        let response = app(state_with_ttl(Duration::from_secs(60)))
            .oneshot(
                Request::builder()
                    .method(Method::POST)
                    .uri("/api/v1/eval")
                    .header("host", AUTHORITY)
                    .header("authorization", format!("Bearer {API_TOKEN}"))
                    .header("content-type", "application/json")
                    .header("content-length", "5242880")
                    .body(Body::from("{\"code\":\"PRINT 1\"}"))
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::PAYLOAD_TOO_LARGE);
        let json = json_of(response).await;
        assert_eq!(json["error"]["code"], "invalid-request");
        assert_eq!(json["error"]["message"], "请求体过大");
    }

    #[tokio::test]
    async fn chunked_oversized_body_is_413_envelope() {
        // No Content-Length: the buffered cap must still bound a chunked body.
        let big = "x".repeat(5 * 1024 * 1024);
        let request = Request::builder()
            .method(Method::POST)
            .uri("/api/v1/eval")
            .header("host", AUTHORITY)
            .header("authorization", format!("Bearer {API_TOKEN}"))
            .header("content-type", "application/json")
            .body(Body::from(big))
            .unwrap();
        let response = app(state_with_ttl(Duration::from_secs(60)))
            .oneshot(request)
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::PAYLOAD_TOO_LARGE);
        let json = json_of(response).await;
        assert_eq!(json["error"]["code"], "invalid-request");
        assert_eq!(json["error"]["message"], "请求体过大");
    }

    #[tokio::test]
    async fn eval_runs_fragment_and_returns_print_output() {
        let response = app(state_with_ttl(Duration::from_secs(60)))
            .oneshot(request(
                Method::POST,
                "/api/v1/eval",
                r#"{"code":"PRINT 123\nPRINT 456"}"#,
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        let json = json_of(response).await;
        assert_eq!(json["ok"], true);
        assert_eq!(json["text"], "123\n456");
    }

    #[tokio::test]
    async fn eval_preserves_print_alert_order() {
        let response = app(state_with_ttl(Duration::from_secs(60)))
            .oneshot(request(
                Method::POST,
                "/api/v1/eval",
                r#"{"code":"PRINT a\nALERT b\nPRINT c"}"#,
            ))
            .await
            .unwrap();
        let json = json_of(response).await;
        assert_eq!(json["ok"], true);
        assert_eq!(json["text"], "a\n[ALERT] b\nc");
    }

    #[tokio::test]
    async fn eval_empty_code_is_400() {
        let response = app(state_with_ttl(Duration::from_secs(60)))
            .oneshot(request(Method::POST, "/api/v1/eval", r#"{"code":"  "}"#))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        assert_eq!(json_of(response).await["error"]["message"], "缺少 code");
    }

    #[tokio::test]
    async fn eval_compile_error_is_reported() {
        let response = app(state_with_ttl(Duration::from_secs(60)))
            .oneshot(request(
                Method::POST,
                "/api/v1/eval",
                "{\"code\":\"IF 1\\nPRINT 2\"}",
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        let json = json_of(response).await;
        assert_eq!(json["ok"], false);
        assert!(json["text"].as_str().unwrap().contains("片段编译失败"));
    }

    #[tokio::test]
    async fn eval_without_print_reports_placeholder() {
        let response = app(state_with_ttl(Duration::from_secs(60)))
            .oneshot(request(
                Method::POST,
                "/api/v1/eval",
                r#"{"code":"WAIT 1"}"#,
            ))
            .await
            .unwrap();
        let json = json_of(response).await;
        assert_eq!(json["ok"], true);
        assert_eq!(json["text"], "(无 PRINT 输出)");
    }

    const PNG_1X1: &str = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    #[tokio::test]
    async fn template_match_requires_label_json() {
        let response = app(state_with_ttl(Duration::from_secs(60)))
            .oneshot(request(
                Method::POST,
                "/api/v1/recognize",
                r#"{"type":"template-match"}"#,
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        assert_eq!(
            json_of(response).await["error"]["message"],
            "template-match 需要 labelJson"
        );
    }

    #[tokio::test]
    async fn template_match_rejects_invalid_label_json() {
        let response = app(state_with_ttl(Duration::from_secs(60)))
            .oneshot(request(
                Method::POST,
                "/api/v1/recognize",
                r#"{"type":"template-match","labelJson":"not-json"}"#,
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        assert!(
            json_of(response).await["error"]["message"]
                .as_str()
                .unwrap()
                .contains("labelJson 无效")
        );
    }

    #[tokio::test]
    async fn template_match_valid_label_matches_or_degrades() {
        let label = format!(
            r#"{{"searchMethod":5,"ImgBase64":"{PNG_1X1}","RangeX":0,"RangeY":0,"RangeWidth":0,"RangeHeight":0}}"#
        );
        let body = format!(
            r#"{{"type":"template-match","imageBase64":"{PNG_1X1}","labelJson":{}}}"#,
            serde_json::to_string(&label).unwrap()
        );
        let response = app(state_with_ttl(Duration::from_secs(60)))
            .oneshot(request(Method::POST, "/api/v1/recognize", &body))
            .await
            .unwrap();
        let status = response.status();
        let json = json_of(response).await;
        if status == StatusCode::OK {
            assert_eq!(json["type"], "template-match");
            assert!(json["box"].is_array());
            assert!(json["match"].is_number());
        } else {
            assert_eq!(status, StatusCode::UNPROCESSABLE_ENTITY);
            assert_eq!(json["error"]["code"], "capability-missing");
        }
    }

    #[tokio::test]
    async fn ocr_recognizes_or_degrades() {
        let body = format!(r#"{{"type":"ocr","imageBase64":"{PNG_1X1}"}}"#);
        let response = app(state_with_ttl(Duration::from_secs(60)))
            .oneshot(request(Method::POST, "/api/v1/recognize", &body))
            .await
            .unwrap();
        let status = response.status();
        let json = json_of(response).await;
        if status == StatusCode::OK {
            assert_eq!(json["type"], "ocr");
            assert!(json["text"].is_string());
        } else {
            assert_eq!(status, StatusCode::UNPROCESSABLE_ENTITY);
            assert_eq!(json["error"]["code"], "capability-missing");
        }
    }

    /// Real-model verification (run with `--ignored` and the native env set).
    /// OCR needs EASYCON_TESSERACT_LIBRARY + EASYCON_TESSDATA (trusted eng.traineddata);
    /// template-match needs EASYCON_OPENCV_DIR holding the ABI-v1 bridge.
    mod real_vision {
        use super::*;
        use base64::{Engine as _, engine::general_purpose::STANDARD};
        use serde_json::json;

        fn png_base64(img: &image::RgbImage) -> String {
            let mut buf = std::io::Cursor::new(Vec::new());
            img.write_to(&mut buf, image::ImageFormat::Png).unwrap();
            STANDARD.encode(buf.into_inner())
        }

        #[tokio::test]
        #[ignore = "requires EASYCON_TESSERACT_LIBRARY + EASYCON_TESSDATA (real model)"]
        async fn real_ocr_recognizes_text() {
            if crate::native::tesseract_paths().is_err() {
                return;
            }
            // A generated image (EASYCON_TEST_OCR_IMAGE + EASYCON_TEST_OCR_TEXT) or
            // the committed hello.png fixture (recognizes to "HELLO123").
            let (bytes, expected) = match std::env::var_os("EASYCON_TEST_OCR_IMAGE") {
                Some(path) => (
                    std::fs::read(path).unwrap(),
                    std::env::var("EASYCON_TEST_OCR_TEXT").unwrap_or_default(),
                ),
                None => (
                    include_bytes!("../../tests/fixtures/hello.png").to_vec(),
                    "HELLO123".to_owned(),
                ),
            };
            let body = format!(
                r#"{{"type":"ocr","imageBase64":"{}"}}"#,
                STANDARD.encode(&bytes)
            );
            let response = app(state_with_ttl(Duration::from_secs(60)))
                .oneshot(request(Method::POST, "/api/v1/recognize", &body))
                .await
                .unwrap();
            assert_eq!(response.status(), StatusCode::OK);
            let json = json_of(response).await;
            assert_eq!(json["type"], "ocr");
            let text: String = json["text"].as_str().unwrap().split_whitespace().collect();
            if expected.is_empty() {
                assert!(!text.is_empty());
            } else {
                assert_eq!(text, expected.split_whitespace().collect::<String>());
            }
        }

        #[tokio::test]
        #[ignore = "requires EASYCON_OPENCV_DIR with the ABI-v1 bridge"]
        async fn real_template_match_locates_embedded_template() {
            if std::env::var_os("EASYCON_OPENCV_DIR").is_none() {
                return;
            }
            // Generate a distinctive 30x30 template and paste it into a 160x120
            // white scene at (50, 40); the matcher must recover that exact box.
            let mut template = image::RgbImage::new(30, 30);
            for (x, y, pixel) in template.enumerate_pixels_mut() {
                *pixel = image::Rgb([((x * 8) % 256) as u8, ((y * 8) % 256) as u8, 128]);
            }
            let mut scene = image::RgbImage::from_pixel(160, 120, image::Rgb([255, 255, 255]));
            image::imageops::overlay(&mut scene, &template, 50, 40);
            let label = format!(
                r#"{{"searchMethod":5,"ImgBase64":"{}"}}"#,
                png_base64(&template)
            );
            let body = format!(
                r#"{{"type":"template-match","imageBase64":"{}","includeRoiPng":true,"labelJson":{}}}"#,
                png_base64(&scene),
                serde_json::to_string(&label).unwrap()
            );
            let response = app(state_with_ttl(Duration::from_secs(60)))
                .oneshot(request(Method::POST, "/api/v1/recognize", &body))
                .await
                .unwrap();
            assert_eq!(response.status(), StatusCode::OK);
            let json = json_of(response).await;
            assert_eq!(json["type"], "template-match");
            assert_eq!(json["box"], json!([50, 40, 30, 30]));
            assert!(json["match"].as_f64().unwrap() > 0.9);
            assert!(json["roiPng"].as_str().is_some_and(|s| !s.is_empty()));
        }
    }

    #[tokio::test]
    async fn leases_acquire_reuse_list_and_release() {
        let app = app(state_with_ttl(Duration::from_secs(60)));

        // Empty body is the same as {} and creates a fresh owner.
        let response = app
            .clone()
            .oneshot(request(Method::POST, "/api/v1/leases", ""))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        let lease = json_of(response).await;
        let owner = lease["ownerId"].as_str().unwrap().to_owned();
        assert!(owner.starts_with("easycon-owner-"));
        assert_eq!(owner.len(), "easycon-owner-".len() + 32);
        assert_eq!(lease["ttlMs"], 60_000);
        assert!(lease.get("heldDevices").is_none());
        assert!(lease.get("heldPadSessions").is_none());

        // reuse renews the same owner without creating another lease.
        let response = app
            .clone()
            .oneshot(request(
                Method::POST,
                "/api/v1/leases",
                &format!("{{\"reuse\":\"{owner}\"}}"),
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        let renewed = json_of(response).await;
        assert_eq!(renewed["ownerId"], owner);
        assert_eq!(renewed["createdAt"], lease["createdAt"]);

        let response = app
            .clone()
            .oneshot(request(Method::GET, "/api/v1/leases", ""))
            .await
            .unwrap();
        let list = json_of(response).await;
        assert_eq!(list["active"].as_array().unwrap().len(), 1);
        assert_eq!(list["active"][0]["ownerId"], owner);

        // Owner-scoped endpoints reject a missing or unknown owner.
        let response = app
            .clone()
            .oneshot(request(Method::DELETE, "/api/v1/leases/current", ""))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::CONFLICT);
        assert_eq!(json_of(response).await["error"]["code"], "owner-missing");

        let response = app
            .clone()
            .oneshot(
                Request::builder()
                    .method(Method::DELETE)
                    .uri("/api/v1/leases/current")
                    .header("host", AUTHORITY)
                    .header("authorization", format!("Bearer {API_TOKEN}"))
                    .header(OWNER_HEADER, "easycon-owner-unknown")
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::CONFLICT);
        assert_eq!(json_of(response).await["error"]["code"], "owner-expired");

        let response = app
            .clone()
            .oneshot(
                Request::builder()
                    .method(Method::DELETE)
                    .uri("/api/v1/leases/current")
                    .header("host", AUTHORITY)
                    .header("authorization", format!("Bearer {API_TOKEN}"))
                    .header(OWNER_HEADER, &owner)
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        assert_eq!(json_of(response).await["ok"], true);

        let response = app
            .clone()
            .oneshot(request(Method::GET, "/api/v1/leases", ""))
            .await
            .unwrap();
        assert!(
            json_of(response).await["active"]
                .as_array()
                .unwrap()
                .is_empty()
        );

        let response = app
            .oneshot(request(
                Method::POST,
                "/api/v1/leases",
                &format!("{{\"reuse\":\"{owner}\"}}"),
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::CONFLICT);
        assert_eq!(json_of(response).await["error"]["code"], "owner-expired");
    }

    #[tokio::test]
    async fn invalid_json_and_expired_leases_use_v1_errors() {
        let state = state_with_ttl(Duration::from_millis(20));
        let app = app(state);
        let response = app
            .clone()
            .oneshot(request(Method::POST, "/api/v1/leases", "{"))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        assert_eq!(json_of(response).await["error"]["code"], "invalid-request");

        let response = app
            .clone()
            .oneshot(request(Method::POST, "/api/v1/leases", "{}"))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        let owner = json_of(response).await["ownerId"]
            .as_str()
            .unwrap()
            .to_owned();

        tokio::time::sleep(Duration::from_millis(40)).await;
        let response = app
            .clone()
            .oneshot(request(Method::GET, "/api/v1/leases", ""))
            .await
            .unwrap();
        assert!(
            json_of(response).await["active"]
                .as_array()
                .unwrap()
                .is_empty()
        );

        let response = app
            .oneshot(request(
                Method::POST,
                "/api/v1/leases",
                &format!("{{\"reuse\":\"{owner}\"}}"),
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::CONFLICT);
        assert_eq!(json_of(response).await["error"]["code"], "owner-expired");
    }

    #[tokio::test]
    async fn closing_servers_reject_new_leases() {
        let state = state_with_ttl(Duration::from_secs(60));
        let app = app(state.clone());
        assert!(state.leases().try_begin_shutdown());
        let response = app
            .oneshot(request(Method::POST, "/api/v1/leases", "{}"))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::SERVICE_UNAVAILABLE);
        assert_eq!(json_of(response).await["error"]["code"], "not-connected");
    }

    async fn acquire_owner(app: &Router) -> String {
        let response = app
            .clone()
            .oneshot(request(Method::POST, "/api/v1/leases", ""))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        json_of(response).await["ownerId"]
            .as_str()
            .unwrap()
            .to_owned()
    }

    fn owner_request(method: Method, uri: &str, owner: &str, body: &str) -> Request<Body> {
        Request::builder()
            .method(method)
            .uri(uri)
            .header("host", AUTHORITY)
            .header("authorization", format!("Bearer {API_TOKEN}"))
            .header("content-type", "application/json")
            .header(OWNER_HEADER, owner)
            .body(Body::from(body.to_owned()))
            .unwrap()
    }

    #[tokio::test]
    async fn owner_scoped_mcu_options_pad_and_runs_surface() {
        let app = app(state_with_ttl(Duration::from_secs(60)));
        let owner = acquire_owner(&app).await;

        let response = app
            .clone()
            .oneshot(owner_request(
                Method::POST,
                "/api/v1/devices/mcu/connect",
                &owner,
                r#"{"endpoint":"mock"}"#,
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        assert_eq!(json_of(response).await["mcu"]["connected"], true);

        let response = app
            .clone()
            .oneshot(owner_request(Method::GET, "/api/v1/snapshot", &owner, ""))
            .await
            .unwrap();
        let snapshot = json_of(response).await;
        assert_eq!(snapshot["mcu"]["connected"], true);
        assert_eq!(snapshot["capture"]["connected"], false);
        assert_eq!(snapshot["server"]["apiVersion"], 1);

        let response = app
            .clone()
            .oneshot(owner_request(
                Method::POST,
                "/api/v1/pad/current",
                &owner,
                "",
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        let pad = json_of(response).await;
        assert_eq!(pad["sessionId"].as_str().unwrap().len(), 32);
        assert_eq!(pad["wsUrl"], "/api/v1/pad/current/ws");

        let response = app
            .clone()
            .oneshot(owner_request(
                Method::GET,
                "/api/v1/runs/current",
                &owner,
                "",
            ))
            .await
            .unwrap();
        assert_eq!(json_of(response).await["state"], "idle");

        let response = app
            .clone()
            .oneshot(request(Method::PATCH, "/api/v1/options", r#"{"bogus":1}"#))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        assert_eq!(json_of(response).await["error"]["code"], "invalid-request");

        let response = app
            .clone()
            .oneshot(request(
                Method::PATCH,
                "/api/v1/options",
                r#"{"ocrProfile":"profiles/demo.json"}"#,
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        assert_eq!(json_of(response).await["ocrProfile"], "profiles/demo.json");

        let response = app
            .clone()
            .oneshot(request(Method::POST, "/api/v1/eval", r#"{"code":"1+1"}"#))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        assert_eq!(json_of(response).await["ok"], false);

        let response = app
            .clone()
            .oneshot(owner_request(
                Method::POST,
                "/api/v1/devices/mcu/disconnect",
                &owner,
                "",
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        assert_eq!(json_of(response).await["mcu"]["connected"], false);
    }

    #[tokio::test]
    async fn recognize_crop_uses_uploaded_image_and_validates_roi() {
        use base64::{Engine as _, engine::general_purpose::STANDARD};
        use image::{DynamicImage, ImageFormat, Rgb, RgbImage};

        let source = RgbImage::from_fn(4, 4, |_, _| Rgb([255, 0, 0]));
        let mut png = Vec::new();
        DynamicImage::ImageRgb8(source)
            .write_to(&mut std::io::Cursor::new(&mut png), ImageFormat::Png)
            .unwrap();
        let body = serde_json::json!({
            "type": "crop",
            "imageBase64": STANDARD.encode(&png),
            "roi": { "x": 1, "y": 1, "width": 2, "height": 2 },
        })
        .to_string();

        let response = app(state_with_ttl(Duration::from_secs(60)))
            .oneshot(request(Method::POST, "/api/v1/recognize", &body))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        let result = json_of(response).await;
        assert_eq!(result["type"], "crop");
        assert_eq!(result["box"], serde_json::json!([1, 1, 2, 2]));
        assert!(
            result["roiPng"]
                .as_str()
                .is_some_and(|value| !value.is_empty())
        );
        assert!(result.get("frameId").is_none());

        let response = app_with_body(r#"{"type":"crop"}"#)
            .oneshot(request(
                Method::POST,
                "/api/v1/recognize",
                r#"{"type":"crop"}"#,
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        let _ = response;
    }

    fn app_with_body(_body: &str) -> Router {
        app(state_with_ttl(Duration::from_secs(60)))
    }

    #[tokio::test]
    async fn events_and_websocket_preconditions_follow_owner_rules() {
        let app = app(state_with_ttl(Duration::from_secs(60)));
        let owner = acquire_owner(&app).await;

        let response = app
            .clone()
            .oneshot(request(Method::GET, "/api/v1/events", ""))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::CONFLICT);
        assert_eq!(json_of(response).await["error"]["code"], "owner-missing");

        let response = app
            .clone()
            .oneshot(owner_request(Method::GET, "/api/v1/events", &owner, ""))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        assert!(
            response
                .headers()
                .get(axum::http::header::CONTENT_TYPE)
                .and_then(|value| value.to_str().ok())
                .is_some_and(|value| value.starts_with("text/event-stream"))
        );
        drop(response);

        let response = app
            .clone()
            .oneshot(owner_request(
                Method::GET,
                "/api/v1/pad/current/ws",
                &owner,
                "",
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::NOT_FOUND);
        assert_eq!(
            json_of(response).await["error"]["code"],
            "session-not-found"
        );

        let response = app
            .clone()
            .oneshot(owner_request(
                Method::GET,
                "/api/v1/capture/stream",
                &owner,
                "",
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::CONFLICT);
        assert_eq!(json_of(response).await["error"]["code"], "not-connected");

        let response = app
            .clone()
            .oneshot(request(Method::GET, "/api/v1/audio/stream", ""))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        assert_eq!(json_of(response).await["ok"], true);
    }
}
