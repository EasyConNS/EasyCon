//! .NET-shaped `serve` HTTP surface (design §3.2, research-serve-http-spec.md §1,
//! serve-owner-lease-design.md).
//!
//! Fourteen `/api/*` endpoints aligned to `FlowServiceHttp.cs` (camelCase JSON,
//! 404 empty on unknown route, 500 `{error}` on unhandled exception). Decision A2:
//! the task-flow layer is **IR-only** — `/api/flow/run` accepts an IR graph (not
//! `.NET flow.json`), `/api/node/run` maps IR primitives, `/api/nodes` exposes the
//! IR primitive catalog. Device/health/options endpoints keep the .NET shape.
//!
//! This module owns the serve-specific state ([`FlowState`]): the shared
//! [`Hardware`] device manager, the OCR option holder, the app directory (the
//! .NET `BaseDirectory` analogue used for relative `flow/run` paths), and the mock
//! MCU flag. The IR run registry is added with the flow endpoints.

use std::{
    path::PathBuf,
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    },
};

use axum::{
    Json, Router,
    body::Bytes,
    extract::{Request, State},
    http::{StatusCode, header},
    middleware::{self, Next},
    response::{IntoResponse, Response},
    routing::{get, post},
};
use serde_json::{Value, json};
use time::{OffsetDateTime, format_description::well_known::Rfc3339};
use tokio::sync::RwLock;

use crate::hardware::{Hardware, Kind, Phase};
use crate::lease::{LeasePolicy, LeaseTable};
use crate::v1_runtime::{RuntimeHooks, V1Runtime};

/// OCR backends offered by the Rust serve (decision D3 drops `maa`).
pub const OCR_BACKENDS: [&str; 3] = ["none", "tesseract", "ppocr"];

/// Mutable OCR option holder, mirroring `FlowServiceState.OcrInfo`.
#[derive(Clone, Debug)]
pub struct OcrOptions {
    pub backend: String,
    pub model_dir: Option<String>,
    pub engine_created: bool,
    pub error: Option<String>,
}

impl Default for OcrOptions {
    fn default() -> Self {
        Self {
            backend: "none".into(),
            model_dir: None,
            engine_created: false,
            error: None,
        }
    }
}

impl OcrOptions {
    fn to_json(&self) -> Value {
        json!({
            "backend": self.backend,
            "modelDir": self.model_dir,
            "engineCreated": self.engine_created,
            "error": self.error,
            "options": OCR_BACKENDS,
        })
    }
}

pub(crate) struct FlowInner {
    pub(crate) hardware: Arc<Hardware>,
    pub(crate) app_dir: PathBuf,
    pub(crate) ocr: RwLock<OcrOptions>,
    /// `port:"mock"` MCU is a no-op pad that reports connected without hardware.
    pub(crate) mock_mcu: AtomicBool,
    /// IR run registry: runId → live run handle (decision A2, IR-only flow).
    pub(crate) runs:
        tokio::sync::Mutex<std::collections::HashMap<String, crate::ir_flow::RunEntry>>,
    /// Monotonic HTTP run-id counter (`run-001`, `run-002`, …).
    pub(crate) seq: std::sync::atomic::AtomicU64,
    /// In-memory owner leases (`/api/v1/leases`).
    pub(crate) leases: LeaseTable<RuntimeHooks>,
    /// Full `/api/v1` owner-scoped server state.
    pub(crate) v1: Arc<V1Runtime>,
    /// Process identity advertised by `/api/v1/health`.
    pub(crate) server_id: String,
    /// Process start timestamp in RFC 3339 form.
    pub(crate) started_at: String,
}

/// Serve-specific state shared by all `/api/*` handlers.
#[derive(Clone)]
pub struct FlowState {
    pub(crate) inner: Arc<FlowInner>,
}

impl FlowState {
    pub fn new(hardware: Arc<Hardware>, app_dir: PathBuf) -> Self {
        Self::with_lease_policy(hardware, app_dir, LeasePolicy::default())
    }

    /// Build serve state with a custom owner-lease policy (`serve --owner-ttl`).
    pub fn with_lease_policy(
        hardware: Arc<Hardware>,
        app_dir: PathBuf,
        policy: LeasePolicy,
    ) -> Self {
        let runtime = Arc::new(V1Runtime::new(app_dir.clone()));
        let leases = LeaseTable::with_policy(policy, RuntimeHooks::new(&runtime));
        runtime.attach_leases(leases.clone());
        let server_id = runtime.server_id().to_owned();
        let started_at = runtime.started_at_rfc3339();
        Self {
            inner: Arc::new(FlowInner {
                hardware,
                app_dir,
                ocr: RwLock::new(OcrOptions::default()),
                mock_mcu: AtomicBool::new(false),
                runs: tokio::sync::Mutex::new(std::collections::HashMap::new()),
                seq: std::sync::atomic::AtomicU64::new(0),
                leases,
                v1: runtime,
                server_id,
                started_at,
            }),
        }
    }

    pub fn hardware(&self) -> &Arc<Hardware> {
        &self.inner.hardware
    }

    pub fn app_dir(&self) -> &PathBuf {
        &self.inner.app_dir
    }

    /// Owner-lease table shared by the `/api/v1` handlers and the sweep task.
    pub fn leases(&self) -> &LeaseTable<RuntimeHooks> {
        &self.inner.leases
    }

    /// Full owner-scoped `/api/v1` runtime.
    pub fn v1(&self) -> &Arc<V1Runtime> {
        &self.inner.v1
    }
}

/// Build the .NET-shaped serve router. `authority` is the bound `127.0.0.1:port`
/// used by the loopback same-origin guard (reused from the console host).
pub fn serve_router(state: FlowState, authority: String) -> Router {
    Router::new()
        .route("/", get(root_page))
        .merge(crate::v1::router())
        .route("/api/health", get(health))
        .route("/api/options", get(get_options).post(post_options))
        .route("/api/device/video", get(video_info))
        .route("/api/device/video/connect", post(video_connect))
        .route("/api/device/video/disconnect", post(video_disconnect))
        .route("/api/device/mcu", get(mcu_info))
        .route("/api/device/mcu/connect", post(mcu_connect))
        .route("/api/device/mcu/disconnect", post(mcu_disconnect))
        .route("/api/nodes", get(crate::ir_flow::nodes))
        .route("/api/flow/run", post(crate::ir_flow::flow_run))
        .route("/api/flow/stop", post(crate::ir_flow::flow_stop))
        .route("/api/flow/status", get(crate::ir_flow::flow_status))
        .route("/api/node/run", post(crate::ir_flow::node_run))
        .route("/api/webrtc/offer", post(webrtc_offer))
        .route("/api/webrtc/player", get(webrtc_player))
        .route("/api/webrtc/player.js", get(webrtc_player_js))
        .fallback(unknown_route)
        .layer(middleware::from_fn_with_state(authority, local_only))
        .with_state(state)
}

/// `GET /` status page, verbatim from .NET `ApiHost.RootPageHtml` (`text/html; charset=utf-8`).
const ROOT_PAGE_HTML: &str = concat!(
    "<!DOCTYPE html>\n",
    "<html lang=\"zh-CN\">\n",
    "<head>\n",
    "  <meta charset=\"utf-8\">\n",
    "  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n",
    "  <title>伊机控</title>\n",
    "  <style>\n",
    "    body { margin: 0; min-height: 100vh; display: grid; place-items: center; background: #0f172a; color: #e2e8f0; font-family: system-ui, -apple-system, \"Segoe UI\", sans-serif; }\n",
    "    main { text-align: center; padding: 32px; }\n",
    "    h1 { margin: 0 0 12px; font-size: 28px; font-weight: 600; }\n",
    "    p { margin: 0; color: #94a3b8; }\n",
    "  </style>\n",
    "</head>\n",
    "<body>\n",
    "  <main>\n",
    "    <h1>伊机控运行中</h1>\n",
    "    <p>EasyCon 后台服务正在运行。</p>\n",
    "  </main>\n",
    "</body>\n",
    "</html>\n",
);

async fn root_page() -> Response {
    (
        StatusCode::OK,
        [(header::CONTENT_TYPE, "text/html; charset=utf-8")],
        ROOT_PAGE_HTML,
    )
        .into_response()
}

/// Unknown route: `/api/v1/*` authenticates first (401 without a valid bearer, like
/// .NET), then reports the .NET error envelope (`未知路由: {method} {path}`); the
/// legacy `/api/*` extensions keep the old empty-body 404 (`FlowServiceHttp.cs:240`).
async fn unknown_route(request: Request) -> Response {
    let path = request.uri().path();
    if path.starts_with("/api/v1") {
        if !crate::v1_api::bearer_authorized(request.headers()) {
            return crate::v1_api::unauthorized_response();
        }
        let method = request.method();
        return crate::v1_runtime::V1Error::not_found(
            "invalid-request",
            format!("未知路由: {method} {path}"),
        )
        .into_response();
    }
    StatusCode::NOT_FOUND.into_response()
}

/// Loopback same-origin guard + hardening headers, shared with the console host.
async fn local_only(State(authority): State<String>, request: Request, next: Next) -> Response {
    if !crate::allowed(request.headers(), &authority) {
        return (
            StatusCode::FORBIDDEN,
            Json(json!({ "error": "仅接受本地控制台的同源请求" })),
        )
            .into_response();
    }
    let mut response = next.run(request).await;
    let headers = response.headers_mut();
    headers.insert(header::CACHE_CONTROL, "no-store".parse().unwrap());
    headers.insert(header::X_CONTENT_TYPE_OPTIONS, "nosniff".parse().unwrap());
    headers.insert(
        header::CONTENT_SECURITY_POLICY,
        "default-src 'self'; img-src 'self' blob: data:; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'"
            .parse()
            .unwrap(),
    );
    response
}

/// Unhandled exception → 500 `{error}` (`FlowServiceHttp.cs:72-75`).
pub(crate) fn internal(message: impl std::fmt::Display) -> Response {
    (
        StatusCode::INTERNAL_SERVER_ERROR,
        Json(json!({ "error": message.to_string() })),
    )
        .into_response()
}

/// Bad request → 400 `{error}` (the .NET `BadRequest` shape).
pub(crate) fn invalid(message: impl std::fmt::Display) -> Response {
    (
        StatusCode::BAD_REQUEST,
        Json(json!({ "error": message.to_string() })),
    )
        .into_response()
}

/// Parse a request body the .NET way: empty/whitespace → `{}`, invalid JSON → 500.
pub(crate) fn parse_body(bytes: &Bytes) -> Result<Value, Response> {
    let text = String::from_utf8_lossy(bytes);
    if text.trim().is_empty() {
        return Ok(json!({}));
    }
    serde_json::from_str(&text).map_err(|e| internal(e))
}

/// `GetInt`: only a JSON number convertible to i32, else the default.
pub(crate) fn get_int(body: &Value, key: &str, default: i64) -> i64 {
    body.get(key).and_then(Value::as_i64).unwrap_or(default)
}

/// `GetString`: only a JSON string, else null.
pub(crate) fn get_str<'a>(body: &'a Value, key: &str) -> Option<&'a str> {
    body.get(key).and_then(Value::as_str)
}

// ---- #1 GET /api/health ----------------------------------------------------

async fn health() -> Json<Value> {
    Json(json!({ "ok": true, "service": "easycon-flow" }))
}

// ---- #13/#14 GET/POST /api/options -----------------------------------------

async fn get_options(State(state): State<FlowState>) -> Json<Value> {
    let ocr = state.inner.ocr.read().await;
    Json(json!({
        "appDir": state.inner.app_dir.to_string_lossy(),
        "ocr": ocr.to_json(),
    }))
}

async fn post_options(State(state): State<FlowState>, bytes: Bytes) -> Response {
    let body = match parse_body(&bytes) {
        Ok(body) => body,
        Err(response) => return response,
    };
    let Some(backend) = get_str(&body, "ocrBackend") else {
        return (
            StatusCode::BAD_REQUEST,
            Json(json!({ "error": "需要 ocrBackend 字段" })),
        )
            .into_response();
    };
    let backend = backend.trim().to_ascii_lowercase();
    let model_dir = get_str(&body, "ocrModelDir").map(str::to_owned);
    if !OCR_BACKENDS.contains(&backend.as_str()) {
        return (
            StatusCode::BAD_REQUEST,
            Json(json!({ "ok": false, "error": format!("未知 OCR 后端: {backend}（可选 none | tesseract | ppocr）") })),
        )
            .into_response();
    }
    if backend == "ppocr" && model_dir.as_deref().unwrap_or("").is_empty() {
        return (
            StatusCode::BAD_REQUEST,
            Json(json!({ "ok": false, "error": "ppocr 后端需要 modelDir（PP-OCR ONNX 模型与字典目录）" })),
        )
            .into_response();
    }
    // Engine creation is lazy (borrowed by runs/trial-runs); switching the
    // configured backend resets the created flag. A real engine build lands with
    // the IR flow integration; here we record the configuration.
    let mut ocr = state.inner.ocr.write().await;
    ocr.backend = backend;
    ocr.model_dir = model_dir;
    ocr.engine_created = false;
    ocr.error = None;
    (
        StatusCode::OK,
        Json(json!({ "ok": true, "ocr": ocr.to_json() })),
    )
        .into_response()
}

// ---- #3 GET /api/device/video ----------------------------------------------

/// ANY backend resolution per OS (matches the `video` CLI command).
fn backend_label() -> &'static str {
    if cfg!(target_os = "windows") {
        "DSHOW"
    } else if cfg!(target_os = "macos") {
        "AVFOUNDATION"
    } else if cfg!(target_os = "linux") {
        "V4L2"
    } else {
        "CCAP"
    }
}

fn video_sources() -> Result<Vec<Value>, String> {
    let devices = easycon_sense::video::devices().map_err(|e| e.to_string())?;
    let backend = backend_label();
    Ok(devices
        .iter()
        .enumerate()
        .map(|(index, device)| {
            json!({
                "index": index,
                "name": device.name,
                "id": device.id,
                "backend": backend,
                // ccap name ids are not stable hardware identities (design §3.5).
                "temporary": true,
            })
        })
        .collect())
}

async fn video_info(State(state): State<FlowState>) -> Json<Value> {
    let connected = matches!(
        state.inner.hardware.state.read().await.video.phase,
        Phase::Connected
    );
    // Enumeration failure still returns 200 with the error message (spec #3).
    let (sources, error) = match tokio::task::spawn_blocking(video_sources).await {
        Ok(Ok(sources)) => (sources, None),
        Ok(Err(message)) => (Vec::new(), Some(message)),
        Err(join) => (Vec::new(), Some(join.to_string())),
    };
    Json(json!({ "connected": connected, "sources": sources, "error": error }))
}

// ---- #4 POST /api/device/video/connect -------------------------------------

async fn video_connect(State(state): State<FlowState>, bytes: Bytes) -> Response {
    let body = match parse_body(&bytes) {
        Ok(body) => body,
        Err(response) => return response,
    };
    let index = get_int(&body, "index", -1);
    let _api = get_int(&body, "api", 0);
    let fail = || {
        (
            StatusCode::BAD_REQUEST,
            Json(json!({ "ok": false, "error": format!("视频源打开失败: [{index}]") })),
        )
            .into_response()
    };
    // Resolve the enumeration index to a ccap device id.
    let devices = match tokio::task::spawn_blocking(easycon_sense::video::devices).await {
        Ok(Ok(devices)) => devices,
        _ => return fail(),
    };
    let Some(device) = usize::try_from(index).ok().and_then(|i| devices.get(i)) else {
        return fail();
    };
    let id = device.id.clone();
    let hardware = state.inner.hardware.clone();
    match tokio::spawn(async move { hardware.connect(Kind::Video, id).await }).await {
        Ok(Ok(())) => (StatusCode::OK, Json(json!({ "ok": true }))).into_response(),
        _ => fail(),
    }
}

// ---- #5 POST /api/device/video/disconnect ----------------------------------

async fn video_disconnect(State(state): State<FlowState>) -> Response {
    let hardware = state.inner.hardware.clone();
    match tokio::spawn(async move { hardware.disconnect(Kind::Video).await }).await {
        Ok(Ok(())) => (StatusCode::OK, Json(json!({ "ok": true }))).into_response(),
        Ok(Err(message)) => internal(message),
        Err(join) => internal(join),
    }
}

// ---- #6 GET /api/device/mcu ------------------------------------------------

async fn mcu_info(State(state): State<FlowState>) -> Json<Value> {
    let mock = state.inner.mock_mcu.load(Ordering::SeqCst);
    let connected = mock
        || matches!(
            state.inner.hardware.state.read().await.gamepad.phase,
            Phase::Connected
        );
    let ports = tokio::task::spawn_blocking(|| {
        easycon_device::ports()
            .map(|ports| ports.into_iter().map(|p| p.name).collect::<Vec<_>>())
            .unwrap_or_default()
    })
    .await
    .unwrap_or_default();
    Json(json!({ "connected": connected, "ports": ports }))
}

// ---- #7 POST /api/device/mcu/connect ---------------------------------------

async fn mcu_connect(State(state): State<FlowState>, bytes: Bytes) -> Response {
    let body = match parse_body(&bytes) {
        Ok(body) => body,
        Err(response) => return response,
    };
    let port = get_str(&body, "port").unwrap_or("mock").to_owned();
    if port.eq_ignore_ascii_case("mock") {
        state.inner.mock_mcu.store(true, Ordering::SeqCst);
        return (StatusCode::OK, Json(json!({ "ok": true }))).into_response();
    }
    let hardware = state.inner.hardware.clone();
    let id = port.clone();
    match tokio::spawn(async move { hardware.connect(Kind::Gamepad, id).await }).await {
        Ok(Ok(())) => (StatusCode::OK, Json(json!({ "ok": true }))).into_response(),
        Ok(Err(message)) => (
            StatusCode::BAD_REQUEST,
            Json(json!({ "ok": false, "error": format!("单片机连接失败: {port}: {message}") })),
        )
            .into_response(),
        Err(join) => (
            StatusCode::BAD_REQUEST,
            Json(json!({ "ok": false, "error": format!("单片机连接失败: {port}: {join}") })),
        )
            .into_response(),
    }
}

// ---- #8 POST /api/device/mcu/disconnect ------------------------------------

async fn mcu_disconnect(State(state): State<FlowState>) -> Response {
    if state.inner.mock_mcu.swap(false, Ordering::SeqCst) {
        return (StatusCode::OK, Json(json!({ "ok": true }))).into_response();
    }
    let hardware = state.inner.hardware.clone();
    match tokio::spawn(async move { hardware.disconnect(Kind::Gamepad).await }).await {
        Ok(Ok(())) => (StatusCode::OK, Json(json!({ "ok": true }))).into_response(),
        Ok(Err(message)) => internal(message),
        Err(join) => internal(join),
    }
}

// ---- WebRTC preview (decision H1, Rust extension over the .NET surface) -----

/// `POST /api/webrtc/offer` — raw SDP offer body → raw SDP answer. Shares the
/// hardware-generic negotiation with the browser host (`crate::webrtc`).
async fn webrtc_offer(State(state): State<FlowState>, bytes: Bytes) -> Response {
    let sdp = match String::from_utf8(bytes.to_vec()) {
        Ok(sdp) => sdp,
        Err(_) => return invalid("offer 必须是 UTF-8 SDP 文本"),
    };
    match crate::webrtc::negotiate(state.hardware(), &sdp).await {
        Ok(answer) => ([(header::CONTENT_TYPE, "application/sdp")], answer).into_response(),
        Err((code, message)) => (code, Json(json!({ "error": message }))).into_response(),
    }
}

async fn webrtc_player() -> Response {
    crate::webrtc::player().await.into_response()
}

async fn webrtc_player_js() -> Response {
    crate::webrtc::player_js().await.into_response()
}

#[cfg(test)]
mod tests {
    use super::*;
    use axum::{body::Body, http::Request};
    use tower::ServiceExt;

    fn app() -> Router {
        serve_router(
            FlowState::new(Hardware::new(), PathBuf::from("/tmp/app")),
            "127.0.0.1:19391".into(),
        )
    }

    fn get(uri: &str) -> Request<Body> {
        Request::builder()
            .uri(uri)
            .header("host", "127.0.0.1:19391")
            .body(Body::empty())
            .unwrap()
    }

    fn post(uri: &str, body: &str) -> Request<Body> {
        Request::builder()
            .method("POST")
            .uri(uri)
            .header("host", "127.0.0.1:19391")
            .header("content-type", "application/json")
            .body(Body::from(body.to_owned()))
            .unwrap()
    }

    async fn json_of(response: Response) -> Value {
        let bytes = axum::body::to_bytes(response.into_body(), 1024 * 1024)
            .await
            .unwrap();
        serde_json::from_slice(&bytes).unwrap()
    }

    #[tokio::test]
    async fn health_matches_dotnet_shape() {
        let response = app().oneshot(get("/api/health")).await.unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        assert_eq!(response.headers()[header::CACHE_CONTROL], "no-store");
        let json = json_of(response).await;
        assert_eq!(json, json!({ "ok": true, "service": "easycon-flow" }));
    }

    #[tokio::test]
    async fn unknown_route_is_404_empty() {
        let response = app().oneshot(get("/api/nope")).await.unwrap();
        assert_eq!(response.status(), StatusCode::NOT_FOUND);
        let bytes = axum::body::to_bytes(response.into_body(), 1024)
            .await
            .unwrap();
        assert!(bytes.is_empty());
    }

    #[tokio::test]
    async fn root_page_serves_dotnet_status_html() {
        let response = app().oneshot(get("/")).await.unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        assert_eq!(
            response.headers()[header::CONTENT_TYPE],
            "text/html; charset=utf-8"
        );
        let bytes = axum::body::to_bytes(response.into_body(), 64 * 1024)
            .await
            .unwrap();
        let html = String::from_utf8(bytes.to_vec()).unwrap();
        assert!(html.contains("<h1>伊机控运行中</h1>"));
        assert!(html.contains("EasyCon 后台服务正在运行。"));
        assert!(html.starts_with("<!DOCTYPE html>"));
    }

    #[tokio::test]
    async fn unknown_v1_route_uses_dotnet_envelope() {
        let request = Request::builder()
            .uri("/api/v1/nope")
            .header("host", "127.0.0.1:19391")
            .header(
                "authorization",
                format!("Bearer {}", crate::v1_api::API_TOKEN),
            )
            .body(Body::empty())
            .unwrap();
        let response = app().oneshot(request).await.unwrap();
        assert_eq!(response.status(), StatusCode::NOT_FOUND);
        let json = json_of(response).await;
        assert_eq!(json["error"]["code"], "invalid-request");
        assert_eq!(json["error"]["message"], "未知路由: GET /api/v1/nope");
    }

    #[tokio::test]
    async fn unknown_v1_route_requires_bearer_first() {
        let response = app().oneshot(get("/api/v1/nope")).await.unwrap();
        assert_eq!(response.status(), StatusCode::UNAUTHORIZED);
        assert_eq!(json_of(response).await["error"]["code"], "unauthorized");
    }

    #[tokio::test]
    async fn foreign_origin_is_forbidden() {
        let response = app()
            .oneshot(
                Request::builder()
                    .uri("/api/health")
                    .header("host", "evil.example:19391")
                    .header("origin", "http://evil.example:19391")
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::FORBIDDEN);
    }

    #[tokio::test]
    async fn options_defaults_and_backend_switch() {
        let json = json_of(app().oneshot(get("/api/options")).await.unwrap()).await;
        assert_eq!(json["appDir"], "/tmp/app");
        assert_eq!(json["ocr"]["backend"], "none");
        assert_eq!(
            json["ocr"]["options"],
            json!(["none", "tesseract", "ppocr"])
        );
        assert_eq!(json["ocr"]["engineCreated"], false);

        // Missing ocrBackend → 400.
        let response = app().oneshot(post("/api/options", "{}")).await.unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        assert_eq!(json_of(response).await["error"], "需要 ocrBackend 字段");

        // Unknown backend (maa dropped) → 400 ok:false.
        let response = app()
            .oneshot(post("/api/options", r#"{"ocrBackend":"maa"}"#))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        let json = json_of(response).await;
        assert_eq!(json["ok"], false);
        assert!(
            json["error"]
                .as_str()
                .unwrap()
                .contains("未知 OCR 后端: maa")
        );

        // ppocr without modelDir → 400.
        let response = app()
            .oneshot(post("/api/options", r#"{"ocrBackend":"ppocr"}"#))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        assert!(
            json_of(response).await["error"]
                .as_str()
                .unwrap()
                .contains("ppocr 后端需要 modelDir")
        );

        // Valid switch (trim+lower) → 200 ok:true.
        let response = app()
            .oneshot(post(
                "/api/options",
                r#"{"ocrBackend":" Tesseract ","ocrModelDir":"/m"}"#,
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        let json = json_of(response).await;
        assert_eq!(json["ok"], true);
        assert_eq!(json["ocr"]["backend"], "tesseract");
        assert_eq!(json["ocr"]["modelDir"], "/m");
    }

    #[tokio::test]
    async fn mcu_mock_connect_reports_connected_and_disconnects() {
        let state = FlowState::new(Hardware::new(), PathBuf::from("/tmp/app"));
        let app = serve_router(state.clone(), "127.0.0.1:19391".into());
        let json = json_of(app.clone().oneshot(get("/api/device/mcu")).await.unwrap()).await;
        assert_eq!(json["connected"], false);

        let response = app
            .clone()
            .oneshot(post("/api/device/mcu/connect", r#"{"port":"MOCK"}"#))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        assert_eq!(json_of(response).await["ok"], true);
        let json = json_of(app.clone().oneshot(get("/api/device/mcu")).await.unwrap()).await;
        assert_eq!(json["connected"], true);

        let response = app
            .clone()
            .oneshot(post("/api/device/mcu/disconnect", "{}"))
            .await
            .unwrap();
        assert_eq!(json_of(response).await["ok"], true);
        let json = json_of(app.oneshot(get("/api/device/mcu")).await.unwrap()).await;
        assert_eq!(json["connected"], false);
    }

    #[tokio::test]
    async fn video_info_starts_disconnected() {
        let json = json_of(app().oneshot(get("/api/device/video")).await.unwrap()).await;
        assert_eq!(json["connected"], false);
        assert!(json["sources"].is_array());
    }

    #[tokio::test]
    async fn video_connect_bad_index_is_400() {
        let response = app()
            .oneshot(post("/api/device/video/connect", r#"{"index":9999}"#))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        let json = json_of(response).await;
        assert_eq!(json["ok"], false);
        assert_eq!(json["error"], "视频源打开失败: [9999]");
    }

    #[tokio::test]
    async fn empty_body_is_treated_as_object() {
        // mcu connect with empty body defaults port to "mock".
        let response = app()
            .oneshot(post("/api/device/mcu/connect", ""))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        assert_eq!(json_of(response).await["ok"], true);
    }
}
