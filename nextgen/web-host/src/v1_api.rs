//! Full `/api/v1` REST, SSE and WebSocket surface for the owner-lease runtime.
//!
//! The legacy `/api/*` tree stays untouched. Every route here shares the same
//! bearer guard and the owner-scoped state held in [`crate::v1_runtime`].

use std::{
    collections::{HashMap, VecDeque},
    convert::Infallible,
    time::Duration,
};

use axum::{
    Json, Router,
    body::{Body, Bytes},
    extract::{
        Path, Query, Request, State,
        ws::{Message, WebSocket, WebSocketUpgrade, rejection::WebSocketUpgradeRejection},
    },
    http::{HeaderMap, StatusCode, header},
    middleware::{self, Next},
    response::{IntoResponse, Response},
    routing::{delete, get, post},
};
use base64::{Engine as _, engine::general_purpose::STANDARD};
use futures_util::stream;
use serde::Deserialize;
use serde_json::{Value, json};
use tokio_util::sync::CancellationToken;

use crate::{
    flow::FlowState,
    lease::{AcquireError, LeaseAcquireRequest, LeaseList, OWNER_HEADER, OwnerId},
    v1_runtime::{
        AlertQqBindRequest, AlertQqVerifyRequest, AlertTestRequest, AudioRecognizeRequest,
        CaptureNormalization, DeviceCommandRequest, ScriptRunRequest, V1Error, V1Runtime,
    },
};

pub const API_TOKEN: &str = "easycon-token-test";

impl IntoResponse for V1Error {
    fn into_response(self) -> Response {
        let mut error = serde_json::Map::new();
        error.insert("code".into(), json!(self.code));
        error.insert("message".into(), json!(self.message));
        if let Some(details) = self.details {
            error.insert("details".into(), details);
        }
        (self.status, Json(json!({ "error": error }))).into_response()
    }
}

pub fn router() -> Router<FlowState> {
    Router::new()
        .route("/api/v1/health", get(health))
        .route("/api/v1/leases", get(list_leases).post(acquire_lease))
        .route("/api/v1/leases/current", delete(release_current))
        .route("/api/v1/snapshot", get(snapshot))
        .route("/api/v1/events", get(events))
        .route("/api/v1/options", get(get_options).patch(patch_options))
        .route("/api/v1/devices/mcu/ports", get(mcu_ports))
        .route("/api/v1/devices/mcu/connect", post(mcu_connect))
        .route("/api/v1/devices/mcu/disconnect", post(mcu_disconnect))
        .route("/api/v1/devices/mcu/command", post(mcu_command))
        .route("/api/v1/devices/mcu/debug", axum::routing::put(mcu_debug))
        .route("/api/v1/capture/sources", get(capture_sources))
        .route("/api/v1/capture/connect", post(capture_connect))
        .route("/api/v1/capture/disconnect", post(capture_disconnect))
        .route("/api/v1/capture/stream", get(capture_stream))
        .route("/api/v1/recognize", post(recognize))
        .route("/api/v1/eval", post(eval))
        .route("/api/v1/runs", get(list_runs).post(start_run))
        .route("/api/v1/runs/current", get(current_run))
        .route("/api/v1/runs/current/stop", post(stop_run))
        .route("/api/v1/runs/{id}", get(run_by_id))
        .route(
            "/api/v1/alerts/config",
            get(get_alerts_config).put(save_alerts_config),
        )
        .route("/api/v1/alerts/test", post(test_alert))
        .route("/api/v1/alerts/qq/verify", post(qq_verify))
        .route("/api/v1/alerts/qq/bind", post(qq_bind))
        .route("/api/v1/alerts/qq/bind/{id}", get(qq_bind_status))
        .route("/api/v1/alerts/qq/bind/{id}/cancel", post(cancel_qq_bind))
        .route("/api/v1/alerts/stream", post(create_alerts_stream))
        .route("/api/v1/alerts/stream/{id}/ws", get(alerts_stream_ws))
        .route("/api/v1/audio/devices", get(audio_devices))
        .route("/api/v1/audio/connect", post(audio_connect))
        .route("/api/v1/audio/disconnect", post(audio_disconnect))
        .route("/api/v1/audio/stream", get(audio_stream))
        .route("/api/v1/audio/recognize", post(audio_recognize))
        .route("/api/v1/audio/labels", get(audio_labels))
        .route("/api/v1/pad/current", post(pad_create).delete(pad_delete))
        .route("/api/v1/pad/current/ws", get(pad_ws))
        .route("/api/v1/shutdown", post(shutdown))
        .layer(middleware::from_fn(body_limit))
        .layer(middleware::from_fn(require_bearer))
}

/// .NET `ApiHost.MaxBodyBytes`: request bodies above 4 MiB are rejected with 413.
const MAX_BODY_BYTES: usize = 4 * 1024 * 1024;

/// Enforce the 4 MiB body cap with the .NET error envelope for both declared
/// (Content-Length) and chunked bodies: reject an oversized declaration up front,
/// then buffer up to the cap so a chunked body without a length is also bounded.
async fn body_limit(request: Request, next: Next) -> Response {
    let declared = request
        .headers()
        .get(header::CONTENT_LENGTH)
        .and_then(|value| value.to_str().ok())
        .and_then(|value| value.parse::<usize>().ok());
    if declared.is_some_and(|len| len > MAX_BODY_BYTES) {
        return api_error(
            StatusCode::PAYLOAD_TOO_LARGE,
            "invalid-request",
            "请求体过大",
        );
    }
    let (parts, body) = request.into_parts();
    let bytes = match axum::body::to_bytes(body, MAX_BODY_BYTES).await {
        Ok(bytes) => bytes,
        Err(_) => {
            return api_error(
                StatusCode::PAYLOAD_TOO_LARGE,
                "invalid-request",
                "请求体过大",
            );
        }
    };
    next.run(Request::from_parts(parts, Body::from(bytes)))
        .await
}

fn api_error(status: StatusCode, code: &'static str, message: &str) -> Response {
    V1Error::new(status, code, message.to_owned()).into_response()
}

fn owner_missing() -> Response {
    V1Error::conflict(
        "owner-missing",
        "缺少 X-EasyCon-Owner 请求头，请先获取 owner 租约",
    )
    .into_response()
}

fn owner_expired() -> Response {
    V1Error::conflict("owner-expired", "owner 租约不存在或已过期，请重新获取租约").into_response()
}

fn bearer_token(headers: &HeaderMap) -> Option<&str> {
    let value = headers.get(header::AUTHORIZATION)?.to_str().ok()?.trim();
    let (scheme, token) = value.split_once(' ')?;
    if !scheme.eq_ignore_ascii_case("Bearer") {
        return None;
    }
    let token = token.trim();
    (!token.is_empty()).then_some(token)
}

async fn require_bearer(request: Request, next: Next) -> Response {
    if !bearer_authorized(request.headers()) {
        return unauthorized_response();
    }
    next.run(request).await
}

/// Whether the request carries the valid bearer token (shared with the unknown-route
/// fallback so `/api/v1` authenticates before reporting an unknown route, like .NET).
pub(crate) fn bearer_authorized(headers: &HeaderMap) -> bool {
    bearer_token(headers) == Some(API_TOKEN)
}

pub(crate) fn unauthorized_response() -> Response {
    let mut response = api_error(
        StatusCode::UNAUTHORIZED,
        "unauthorized",
        "缺少或无效的鉴权头",
    );
    response.headers_mut().insert(
        header::WWW_AUTHENTICATE,
        header::HeaderValue::from_static("Bearer"),
    );
    response
}

fn header_owner(headers: &HeaderMap) -> Option<OwnerId> {
    let raw = headers.get(OWNER_HEADER)?.to_str().ok()?;
    OwnerId::new(raw.trim())
}

fn required_owner(state: &FlowState, headers: &HeaderMap) -> Result<OwnerId, Response> {
    let Some(owner) = header_owner(headers) else {
        return Err(owner_missing());
    };
    if !state.leases().touch(&owner) {
        return Err(owner_expired());
    }
    Ok(owner)
}

/// Optional owner for endpoints that do not require one. A present but stale
/// owner header is ignored (matching .NET `Touch` semantics).
fn optional_owner(state: &FlowState, headers: &HeaderMap) -> Option<OwnerId> {
    let owner = header_owner(headers)?;
    state.leases().touch(&owner).then_some(owner)
}

fn dummy_owner() -> OwnerId {
    OwnerId::new("easycon-server").expect("constant owner is valid")
}

fn runtime(state: &FlowState) -> &std::sync::Arc<V1Runtime> {
    state.v1()
}

fn json_body<T: serde::de::DeserializeOwned>(bytes: &Bytes) -> Result<T, V1Error> {
    if bytes.is_empty() {
        return Err(V1Error::invalid("请求 JSON 无效"));
    }
    serde_json::from_slice(bytes).map_err(|_| V1Error::invalid("请求 JSON 无效"))
}

async fn health(State(state): State<FlowState>) -> Json<Value> {
    let runtime = runtime(&state);
    Json(json!({
        "ok": true,
        "service": "easycon",
        "serviceVersion": runtime.version(),
        "apiVersion": 1,
        "serverId": runtime.server_id(),
        "startedAt": runtime.started_at_rfc3339(),
        "supportsOwner": true,
    }))
}

async fn list_leases(State(state): State<FlowState>) -> Json<LeaseList> {
    Json(LeaseList {
        active: state.leases().active(),
    })
}

async fn acquire_lease(State(state): State<FlowState>, bytes: Bytes) -> Response {
    let request = if bytes.iter().all(u8::is_ascii_whitespace) {
        LeaseAcquireRequest::default()
    } else {
        match serde_json::from_slice::<LeaseAcquireRequest>(&bytes) {
            Ok(request) => request,
            Err(_) => {
                return api_error(StatusCode::BAD_REQUEST, "invalid-request", "请求 JSON 无效");
            }
        }
    };
    match state.leases().acquire(request.reuse.as_ref()) {
        Ok(lease) => Json(lease).into_response(),
        Err(AcquireError::Closing) => api_error(
            StatusCode::SERVICE_UNAVAILABLE,
            "not-connected",
            "后台服务正在退出，请重新连接",
        ),
        Err(AcquireError::Expired) => api_error(
            StatusCode::CONFLICT,
            "owner-expired",
            "指定的 owner 租约不存在或已过期",
        ),
    }
}

async fn release_current(State(state): State<FlowState>, headers: HeaderMap) -> Response {
    let Some(owner) = header_owner(&headers) else {
        return owner_missing();
    };
    if !state.leases().is_active(&owner) {
        return owner_expired();
    }
    state.leases().release(&owner);
    Json(json!({ "ok": true })).into_response()
}

async fn snapshot(State(state): State<FlowState>, headers: HeaderMap) -> Json<Value> {
    let owner = optional_owner(&state, &headers);
    Json(runtime(&state).snapshot(owner.as_ref()))
}

fn sse_frame(kind: &str, id: Option<u64>, data: &Value) -> String {
    let payload = serde_json::to_string(data).unwrap_or_else(|_| "{}".into());
    match id {
        Some(id) => format!("event: {kind}\nid: {id}\ndata: {payload}\n\n"),
        None => format!("event: {kind}\ndata: {payload}\n\n"),
    }
}

fn event_payload(event: &crate::v1_runtime::EventMessage) -> Value {
    let mut data = event.data.clone();
    if let Some(map) = data.as_object_mut() {
        map.entry("kind").or_insert(json!(event.kind));
        map.entry("ownerId").or_insert(json!(event.owner));
        data
    } else {
        json!({ "kind": event.kind, "data": data, "ownerId": event.owner })
    }
}

async fn events(
    State(state): State<FlowState>,
    headers: HeaderMap,
    Query(query): Query<HashMap<String, String>>,
) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    let runtime = runtime(&state).clone();
    let last_id = headers
        .get("last-event-id")
        .and_then(|value| value.to_str().ok())
        .or_else(|| query.get("lastEventId").map(String::as_str))
        .and_then(|value| value.trim().parse::<u64>().ok());

    let receiver = runtime.subscribe_events();
    let mut pending = VecDeque::new();
    if let Some(last) = last_id {
        for event in runtime.replay_events(&owner, Some(last)) {
            pending.push_back(sse_frame(
                event.kind,
                Some(event.id),
                &event_payload(&event),
            ));
        }
    } else {
        pending.push_back(sse_frame(
            "state",
            None,
            &json!({
                "kind": "state",
                "snapshot": runtime.snapshot(Some(&owner)),
                "ownerId": owner,
            }),
        ));
    }

    let stream = stream::unfold(
        (receiver, pending, owner),
        |(mut receiver, mut pending, owner)| async move {
            loop {
                if let Some(frame) = pending.pop_front() {
                    return Some((
                        Ok::<_, Infallible>(Bytes::from(frame)),
                        (receiver, pending, owner),
                    ));
                }
                match receiver.recv().await {
                    Ok(event) if event.owner == owner => {
                        let frame = sse_frame(event.kind, Some(event.id), &event_payload(&event));
                        return Some((Ok(Bytes::from(frame)), (receiver, pending, owner)));
                    }
                    Ok(_) => continue,
                    Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => continue,
                    Err(tokio::sync::broadcast::error::RecvError::Closed) => return None,
                }
            }
        },
    );

    Response::builder()
        .status(StatusCode::OK)
        .header(header::CONTENT_TYPE, "text/event-stream; charset=utf-8")
        .header(header::CACHE_CONTROL, "no-cache")
        .header(header::CONNECTION, "keep-alive")
        .body(Body::from_stream(stream))
        .unwrap_or_else(|_| StatusCode::INTERNAL_SERVER_ERROR.into_response())
}

async fn get_options(State(state): State<FlowState>) -> Json<Value> {
    Json(runtime(&state).options_json())
}

async fn patch_options(State(state): State<FlowState>, bytes: Bytes) -> Response {
    let value: Value = match serde_json::from_slice(&bytes) {
        Ok(value) => value,
        Err(_) => return api_error(StatusCode::BAD_REQUEST, "invalid-request", "请求 JSON 无效"),
    };
    let Some(object) = value.as_object() else {
        return api_error(
            StatusCode::BAD_REQUEST,
            "invalid-request",
            "请求体必须是 JSON 对象",
        );
    };
    for key in object.keys() {
        if key != "ocrProfile" {
            return api_error(
                StatusCode::BAD_REQUEST,
                "invalid-request",
                &format!("未知字段: {key}"),
            );
        }
    }
    let ocr_profile = match object.get("ocrProfile") {
        None => None,
        Some(Value::Null) => Some(String::new()),
        Some(Value::String(value)) => Some(value.clone()),
        Some(_) => {
            return api_error(
                StatusCode::BAD_REQUEST,
                "invalid-request",
                "ocrProfile 必须是字符串",
            );
        }
    };
    Json(runtime(&state).patch_options(ocr_profile)).into_response()
}

async fn mcu_ports(State(state): State<FlowState>, headers: HeaderMap) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    match runtime(&state).mcu_ports(&owner) {
        Ok(ports) => Json(json!({ "ports": ports })).into_response(),
        Err(error) => error.into_response(),
    }
}

#[derive(Deserialize)]
struct ConnectMcuRequest {
    #[serde(default)]
    endpoint: String,
}

async fn mcu_connect(State(state): State<FlowState>, headers: HeaderMap, bytes: Bytes) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    let request: ConnectMcuRequest = match json_body(&bytes) {
        Ok(request) => request,
        Err(error) => return error.into_response(),
    };
    match runtime(&state).connect_mcu(&owner, &request.endpoint) {
        Ok(value) => Json(value).into_response(),
        Err(error) => error.into_response(),
    }
}

async fn mcu_disconnect(State(state): State<FlowState>, headers: HeaderMap) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    match runtime(&state).disconnect_mcu(&owner) {
        Ok(value) => Json(value).into_response(),
        Err(error) => error.into_response(),
    }
}

async fn mcu_command(State(state): State<FlowState>, headers: HeaderMap, bytes: Bytes) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    let request: DeviceCommandRequest = match json_body(&bytes) {
        Ok(request) => request,
        Err(error) => return error.into_response(),
    };
    match runtime(&state).mcu_command(&owner, request) {
        Ok(value) => Json(value).into_response(),
        Err(error) => error.into_response(),
    }
}

async fn mcu_debug(State(state): State<FlowState>, headers: HeaderMap, bytes: Bytes) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    let value: Value = match serde_json::from_slice(&bytes) {
        Ok(value) => value,
        Err(_) => return api_error(StatusCode::BAD_REQUEST, "invalid-request", "请求 JSON 无效"),
    };
    let enabled = value
        .as_object()
        .and_then(|object| object.get("enabled"))
        .and_then(Value::as_bool)
        .unwrap_or(false);
    runtime(&state).set_mcu_debug(&owner, enabled);
    Json(json!({ "ok": true })).into_response()
}

async fn capture_sources(
    State(state): State<FlowState>,
    headers: HeaderMap,
    Query(query): Query<HashMap<String, String>>,
) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    let backend = query
        .get("backend")
        .map(String::as_str)
        .filter(|value| !value.trim().is_empty());
    match runtime(&state).capture_sources(&owner, backend) {
        Ok(value) => Json(value).into_response(),
        Err(error) => error.into_response(),
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CaptureConnectRequest {
    #[serde(default)]
    source_id: String,
    #[serde(default)]
    backend: Option<String>,
    #[serde(default)]
    normalization: Option<CaptureNormalization>,
}

async fn capture_connect(
    State(state): State<FlowState>,
    headers: HeaderMap,
    bytes: Bytes,
) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    let request: CaptureConnectRequest = match json_body(&bytes) {
        Ok(request) => request,
        Err(error) => return error.into_response(),
    };
    match runtime(&state).connect_capture(
        &owner,
        &request.source_id,
        request.backend.as_deref(),
        request.normalization,
    ) {
        Ok(value) => Json(value).into_response(),
        Err(error) => error.into_response(),
    }
}

async fn capture_disconnect(State(state): State<FlowState>, headers: HeaderMap) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    match runtime(&state).disconnect_capture(&owner) {
        Ok(value) => Json(value).into_response(),
        Err(error) => error.into_response(),
    }
}

fn raw_frame_message(
    frame: &easycon_sense::video::VideoFrame,
    source_epoch: u64,
) -> Option<Vec<u8>> {
    let width = frame.format.width as usize;
    let height = frame.format.height as usize;
    if width == 0 || height == 0 || frame.rgb.len() < width * height * 3 {
        return None;
    }
    let pixel_bytes = width * height * 3;
    let mut message = vec![0u8; 40 + pixel_bytes];
    message[0..4].copy_from_slice(&0x31464345u32.to_le_bytes());
    message[4] = 1;
    message[5] = 3;
    message[8..12].copy_from_slice(&(width as i32).to_le_bytes());
    message[12..16].copy_from_slice(&(height as i32).to_le_bytes());
    message[16..20].copy_from_slice(&((width * 3) as i32).to_le_bytes());
    message[20..24].copy_from_slice(&(pixel_bytes as i32).to_le_bytes());
    message[24..32].copy_from_slice(&(frame.id.sequence as i64).to_le_bytes());
    message[32..40].copy_from_slice(&(source_epoch as i64).to_le_bytes());
    for (index, pixel) in frame.rgb[..pixel_bytes].chunks_exact(3).enumerate() {
        let out = 40 + index * 3;
        message[out] = pixel[2];
        message[out + 1] = pixel[1];
        message[out + 2] = pixel[0];
    }
    Some(message)
}

async fn capture_stream(
    State(state): State<FlowState>,
    headers: HeaderMap,
    ws: Result<WebSocketUpgrade, WebSocketUpgradeRejection>,
) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    if runtime(&state).capture_reader(&owner).is_none() {
        return V1Error::not_connected("当前 owner 未连接采集设备，无法拉取视频流").into_response();
    }
    let Ok(ws) = ws else {
        return Json(json!({
            "ok": true,
            "message": "capture/stream 仅通过 WebSocket 升级提供当前 owner 的原始帧流。",
        }))
        .into_response();
    };
    let state = state.clone();
    ws.on_upgrade(move |mut socket| async move {
        let runtime = state.v1().clone();
        let mut last_key = i64::MIN;
        loop {
            let mut wrote = false;
            if let Some(frame) = runtime.capture_latest(&owner) {
                let epoch = runtime.capture_epoch(&owner).unwrap_or(0);
                let key = (epoch as i64)
                    .wrapping_mul(1_000_000)
                    .wrapping_add(frame.id.sequence as i64);
                if key != last_key {
                    last_key = key;
                    if let Some(message) = raw_frame_message(&frame, epoch) {
                        if socket.send(Message::Binary(message.into())).await.is_err() {
                            break;
                        }
                        wrote = true;
                    }
                }
            }
            tokio::time::sleep(Duration::from_millis(if wrote { 33 } else { 10 })).await;
        }
        let _ = socket.send(Message::Close(None)).await;
    })
}

#[derive(Deserialize, Default)]
#[serde(rename_all = "camelCase")]
struct RecognizeRequest {
    #[serde(rename = "type", default)]
    kind: String,
    #[serde(default)]
    label_json: Option<String>,
    #[serde(default)]
    label_name: Option<String>,
    #[serde(default)]
    image_base64: Option<String>,
    #[serde(default)]
    roi: Option<Roi>,
    #[serde(default)]
    language: Option<String>,
    #[serde(default)]
    include_roi_png: bool,
}

#[derive(Deserialize)]
struct Roi {
    #[serde(default)]
    x: i32,
    #[serde(default)]
    y: i32,
    #[serde(default)]
    width: i32,
    #[serde(default)]
    height: i32,
}

fn decode_image(image_base64: &str) -> Result<image::RgbImage, V1Error> {
    let bytes = STANDARD
        .decode(image_base64)
        .map_err(|error| V1Error::invalid(format!("imageBase64 无效: {error}")))?;
    let decoded = image::load_from_memory(&bytes).map_err(|_| V1Error::invalid("图像解码失败"))?;
    Ok(decoded.to_rgb8())
}

async fn recognize(State(state): State<FlowState>, headers: HeaderMap, bytes: Bytes) -> Response {
    let owner = optional_owner(&state, &headers);
    let request: RecognizeRequest = match json_body(&bytes) {
        Ok(request) => request,
        Err(error) => return error.into_response(),
    };
    match recognize_inner(&state, owner.as_ref(), &request) {
        Ok(value) => Json(value).into_response(),
        Err(error) => error.into_response(),
    }
}

fn recognize_inner(
    state: &FlowState,
    owner: Option<&OwnerId>,
    request: &RecognizeRequest,
) -> Result<Value, V1Error> {
    let runtime = runtime(state);
    match request.kind.as_str() {
        "crop" => {
            let roi = request
                .roi
                .as_ref()
                .ok_or_else(|| V1Error::invalid("crop 需要 roi"))?;
            let (source, frame_id, source_epoch) = if let Some(encoded) = request
                .image_base64
                .as_deref()
                .filter(|value| !value.trim().is_empty())
            {
                let image = decode_image(encoded)?;
                (image, None, None)
            } else {
                let owner = owner
                    .ok_or_else(|| V1Error::conflict("capture-not-found", "没有可用的视频帧"))?;
                let frame = runtime
                    .capture_latest(owner)
                    .ok_or_else(|| V1Error::conflict("capture-not-found", "没有可用的视频帧"))?;
                let width = frame.format.width;
                let height = frame.format.height;
                let image = image::RgbImage::from_raw(width, height, frame.rgb.to_vec())
                    .ok_or_else(|| V1Error::invalid("图像解码失败"))?;
                (
                    image,
                    Some(frame.id.sequence as i64),
                    runtime.capture_epoch(owner).map(|epoch| epoch as i64),
                )
            };
            let (width, height) = (source.width() as i32, source.height() as i32);
            let x = roi.x.clamp(0, width);
            let y = roi.y.clamp(0, height);
            let crop_width = if roi.width > 0 {
                roi.width.clamp(0, width - x)
            } else {
                width - x
            };
            let crop_height = if roi.height > 0 {
                roi.height.clamp(0, height - y)
            } else {
                height - y
            };
            if crop_width <= 0 || crop_height <= 0 {
                return Err(V1Error::invalid("裁剪区域为空"));
            }
            let crop = image::imageops::crop_imm(
                &source,
                x as u32,
                y as u32,
                crop_width as u32,
                crop_height as u32,
            )
            .to_image();
            let mut png = std::io::Cursor::new(Vec::new());
            crop.write_to(&mut png, image::ImageFormat::Png)
                .map_err(|_| V1Error::invalid("图像编码失败"))?;
            let mut result = serde_json::Map::new();
            result.insert("type".into(), json!("crop"));
            result.insert("box".into(), json!([x, y, crop_width, crop_height]));
            result.insert("roiPng".into(), json!(STANDARD.encode(png.into_inner())));
            if let Some(frame_id) = frame_id {
                result.insert("frameId".into(), json!(frame_id));
            }
            if let Some(epoch) = source_epoch {
                result.insert("sourceEpoch".into(), json!(epoch));
            }
            Ok(Value::Object(result))
        }
        "ocr" => {
            let (source, frame_id, source_epoch) = recognize_source(state, owner, request)?;
            let language = request
                .language
                .as_deref()
                .filter(|value| !value.trim().is_empty())
                .unwrap_or("eng");
            // Native OCR backend resolved from the deployment environment
            // (EASYCON_TESSERACT_LIBRARY / EASYCON_TESSDATA, the same convention as
            // the vision native tests). Unconfigured → honest capability-missing.
            let config = tesseract_config(language)?;
            let mut ocr = easycon_sense::vision::create_ocr(config)
                .map_err(|error| V1Error::capability_missing(format!("OCR 能力不可用: {error}")))?;
            let region = request
                .roi
                .as_ref()
                .filter(|roi| roi.width > 0 && roi.height > 0)
                .map(|roi| easycon_sense::vision::Rect {
                    x: roi.x.max(0) as u32,
                    y: roi.y.max(0) as u32,
                    width: roi.width as u32,
                    height: roi.height as u32,
                });
            let recognized = ocr
                .recognize(&source, region, &CancellationToken::new())
                .map_err(|error| V1Error::invalid(format!("OCR 失败: {error}")))?;
            let mut result = serde_json::Map::new();
            result.insert("type".into(), json!("ocr"));
            result.insert("text".into(), json!(recognized.text));
            if let Some(confidence) = recognized.confidence() {
                result.insert("confidence".into(), json!((confidence * 100.0) as i64));
            }
            if let Some(frame_id) = frame_id {
                result.insert("frameId".into(), json!(frame_id));
            }
            if let Some(epoch) = source_epoch {
                result.insert("sourceEpoch".into(), json!(epoch));
            }
            result.insert("backend".into(), json!(format!("{:?}", recognized.kind)));
            Ok(Value::Object(result))
        }
        "template-match" => {
            let label_json = request
                .label_json
                .as_deref()
                .filter(|value| !value.trim().is_empty())
                .ok_or_else(|| V1Error::invalid("template-match 需要 labelJson"))?;
            let (template, config) =
                crate::template_label::adapt_label_json(label_json).map_err(V1Error::invalid)?;
            let (source, frame_id, source_epoch) = recognize_source(state, owner, request)?;
            let mut matcher = easycon_sense::vision::create_template_matcher(
                easycon_sense::vision::TemplateBackendKind::OpenCv5,
            )
            .map_err(|error| V1Error::capability_missing(format!("模板匹配能力不可用: {error}")))?;
            let matched = matcher
                .match_template(&source, &template, config, &CancellationToken::new())
                .map_err(|error| V1Error::invalid(format!("模板匹配失败: {error}")))?;
            let score = matched.confidence.unwrap_or(matched.raw_score);
            let mut result = serde_json::Map::new();
            result.insert("type".into(), json!("template-match"));
            result.insert("match".into(), json!(score));
            result.insert("matchInteger".into(), json!((score * 1000.0) as i64));
            result.insert(
                "box".into(),
                json!([
                    matched.bounds.x,
                    matched.bounds.y,
                    matched.bounds.width,
                    matched.bounds.height
                ]),
            );
            result.insert("backend".into(), json!(matched.implementation));
            if let Some(frame_id) = frame_id {
                result.insert("frameId".into(), json!(frame_id));
            }
            if let Some(epoch) = source_epoch {
                result.insert("sourceEpoch".into(), json!(epoch));
            }
            if request.include_roi_png {
                if let Some(src) = image::RgbImage::from_raw(
                    source.width(),
                    source.height(),
                    source.rgb().to_vec(),
                ) {
                    let b = matched.bounds;
                    let x = b.x.min(src.width());
                    let y = b.y.min(src.height());
                    let w = b.width.min(src.width() - x);
                    let h = b.height.min(src.height() - y);
                    if w > 0 && h > 0 {
                        let crop = image::imageops::crop_imm(&src, x, y, w, h).to_image();
                        let mut png = std::io::Cursor::new(Vec::new());
                        if crop.write_to(&mut png, image::ImageFormat::Png).is_ok() {
                            result
                                .insert("roiPng".into(), json!(STANDARD.encode(png.into_inner())));
                        }
                    }
                }
            }
            Ok(Value::Object(result))
        }
        other => Err(V1Error::invalid(format!(
            "未知识别类型: {other}（应为 template-match | ocr | crop）"
        ))),
    }
}

/// Acquire the recognize source image: explicit `imageBase64` or the owner's latest
/// capture frame. Returns the native vision image plus frameId/sourceEpoch when live.
fn recognize_source(
    state: &FlowState,
    owner: Option<&OwnerId>,
    request: &RecognizeRequest,
) -> Result<(easycon_sense::vision::Image, Option<i64>, Option<i64>), V1Error> {
    if let Some(encoded) = request
        .image_base64
        .as_deref()
        .filter(|value| !value.trim().is_empty())
    {
        let image = decode_image(encoded)?;
        let native =
            easycon_sense::vision::Image::new(image.width(), image.height(), image.into_raw())
                .map_err(|_| V1Error::invalid("图像解码失败"))?;
        return Ok((native, None, None));
    }
    let owner = owner.ok_or_else(|| V1Error::conflict("capture-not-found", "没有可用的视频帧"))?;
    let runtime = runtime(state);
    let frame = runtime
        .capture_latest(owner)
        .ok_or_else(|| V1Error::conflict("capture-not-found", "没有可用的视频帧"))?;
    let native = easycon_sense::vision::Image::new(
        frame.format.width,
        frame.format.height,
        frame.rgb.to_vec(),
    )
    .map_err(|_| V1Error::invalid("图像解码失败"))?;
    Ok((
        native,
        Some(frame.id.sequence as i64),
        runtime.capture_epoch(owner).map(|epoch| epoch as i64),
    ))
}

/// Resolve the native Tesseract backend from the green package (beside the exe) or
/// explicit `EASYCON_TESSERACT_LIBRARY` / `EASYCON_TESSDATA` overrides.
fn tesseract_config(language: &str) -> Result<easycon_sense::vision::OcrConfig, V1Error> {
    let (library, data) = crate::native::tesseract_paths().map_err(V1Error::capability_missing)?;
    Ok(easycon_sense::vision::OcrConfig::Tesseract(
        easycon_sense::vision::TesseractConfig {
            runtime_library: library,
            data_path: data,
            language: language.to_owned(),
            page_segmentation: 6,
        },
    ))
}

#[derive(Deserialize, Default)]
struct EvalRequest {
    #[serde(default)]
    code: String,
}

async fn eval(State(_state): State<FlowState>, bytes: Bytes) -> Response {
    let request: EvalRequest = match json_body(&bytes) {
        Ok(request) => request,
        Err(error) => return error.into_response(),
    };
    if request.code.trim().is_empty() {
        return api_error(StatusCode::BAD_REQUEST, "invalid-request", "缺少 code");
    }
    let code = request.code;
    let result = tokio::time::timeout(
        Duration::from_secs(15),
        tokio::task::spawn_blocking(move || crate::v1_runtime::eval_fragment(&code)),
    )
    .await;
    let (ok, text) = match result {
        Ok(Ok(pair)) => pair,
        Ok(Err(join)) => (false, format!("[错误] eval 执行异常: {join}")),
        Err(_) => (
            false,
            "[错误] eval 超时（15 秒），请简化片段或缩小识别区域。".to_owned(),
        ),
    };
    Json(json!({ "ok": ok, "text": text })).into_response()
}

async fn start_run(State(state): State<FlowState>, headers: HeaderMap, bytes: Bytes) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    let request: ScriptRunRequest = match json_body(&bytes) {
        Ok(request) => request,
        Err(error) => return error.into_response(),
    };
    match state.v1().start_run(&owner, request) {
        Ok(value) => (StatusCode::ACCEPTED, Json(value)).into_response(),
        Err(error) => error.into_response(),
    }
}

async fn current_run(State(state): State<FlowState>, headers: HeaderMap) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    Json(state.v1().script_state(&owner)).into_response()
}

async fn stop_run(State(state): State<FlowState>, headers: HeaderMap) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    match state.v1().stop_run(&owner) {
        Ok(value) => Json(value).into_response(),
        Err(error) => error.into_response(),
    }
}

async fn list_runs(
    State(state): State<FlowState>,
    headers: HeaderMap,
    Query(query): Query<HashMap<String, String>>,
) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    let limit = query
        .get("limit")
        .and_then(|value| value.parse::<usize>().ok())
        .unwrap_or(20)
        .clamp(1, 200);
    Json(state.v1().runs(&owner, limit)).into_response()
}

async fn run_by_id(
    State(state): State<FlowState>,
    headers: HeaderMap,
    Path(id): Path<String>,
) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    match state.v1().run_by_id(&owner, &id) {
        Some(record) => Json(record).into_response(),
        None => V1Error::not_found("run-not-found", format!("找不到运行: {id}")).into_response(),
    }
}

async fn get_alerts_config(State(state): State<FlowState>) -> Json<Value> {
    Json(state.v1().alerts_config())
}

async fn save_alerts_config(
    State(state): State<FlowState>,
    headers: HeaderMap,
    bytes: Bytes,
) -> Response {
    let owner = optional_owner(&state, &headers).unwrap_or_else(dummy_owner);
    let value: Value = match serde_json::from_slice(&bytes) {
        Ok(value) => value,
        Err(_) => return api_error(StatusCode::BAD_REQUEST, "invalid-request", "请求 JSON 无效"),
    };
    match state.v1().save_alerts_config(&owner, value) {
        Ok(value) => Json(value).into_response(),
        Err(error) => error.into_response(),
    }
}

async fn test_alert(State(state): State<FlowState>, headers: HeaderMap, bytes: Bytes) -> Response {
    let owner = optional_owner(&state, &headers).unwrap_or_else(dummy_owner);
    let request: AlertTestRequest = if bytes.iter().all(u8::is_ascii_whitespace) {
        AlertTestRequest::default()
    } else {
        match json_body(&bytes) {
            Ok(request) => request,
            Err(error) => return error.into_response(),
        }
    };
    Json(state.v1().test_alert(&owner, request)).into_response()
}

async fn qq_verify(State(state): State<FlowState>, bytes: Bytes) -> Response {
    let request: AlertQqVerifyRequest = match json_body(&bytes) {
        Ok(request) => request,
        Err(error) => return error.into_response(),
    };
    Json(state.v1().qq_verify(request)).into_response()
}

async fn qq_bind(State(state): State<FlowState>, headers: HeaderMap, bytes: Bytes) -> Response {
    let owner = optional_owner(&state, &headers).unwrap_or_else(dummy_owner);
    let request: AlertQqBindRequest = match json_body(&bytes) {
        Ok(request) => request,
        Err(error) => return error.into_response(),
    };
    Json(state.v1().qq_bind(&owner, request)).into_response()
}

async fn qq_bind_status(State(state): State<FlowState>, Path(id): Path<String>) -> Response {
    match state.v1().qq_bind_status_any(&id) {
        Ok(value) => Json(value).into_response(),
        Err(error) => error.into_response(),
    }
}

async fn cancel_qq_bind(State(state): State<FlowState>, Path(id): Path<String>) -> Response {
    match state.v1().cancel_qq_bind_any(&id) {
        Ok(value) => Json(value).into_response(),
        Err(error) => error.into_response(),
    }
}

async fn create_alerts_stream(State(state): State<FlowState>, headers: HeaderMap) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    Json(state.v1().create_alerts_stream(&owner, 0)).into_response()
}

async fn alerts_stream_ws(
    State(state): State<FlowState>,
    headers: HeaderMap,
    Path(id): Path<String>,
    ws: Result<WebSocketUpgrade, WebSocketUpgradeRejection>,
) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    let runtime = runtime(&state).clone();
    let Some(bound) = runtime.alerts_stream_owner(&id) else {
        return V1Error::not_found("invalid-request", format!("找不到告警流: {id}"))
            .into_response();
    };
    if bound != owner {
        return V1Error::new(
            StatusCode::FORBIDDEN,
            "owner-mismatch",
            "告警流属于其他 owner",
        )
        .into_response();
    }
    let Ok(ws) = ws else {
        return V1Error::invalid("告警流需要 WebSocket 升级请求").into_response();
    };
    ws.on_upgrade(move |mut socket| async move {
        let mut receiver = runtime.alerts_stream_channel(&id).subscribe();
        loop {
            match receiver.recv().await {
                Ok(value) => {
                    if socket
                        .send(Message::Text(value.to_string().into()))
                        .await
                        .is_err()
                    {
                        break;
                    }
                }
                Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => continue,
                Err(tokio::sync::broadcast::error::RecvError::Closed) => break,
            }
        }
        let _ = socket.send(Message::Close(None)).await;
    })
}

async fn audio_devices(State(state): State<FlowState>) -> Json<Value> {
    Json(state.v1().audio_devices())
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct AudioConnectRequest {
    #[serde(default)]
    device_id: String,
    #[serde(default)]
    sample_rate: Option<u32>,
}

async fn audio_connect(
    State(state): State<FlowState>,
    headers: HeaderMap,
    bytes: Bytes,
) -> Response {
    let owner = optional_owner(&state, &headers);
    let request: AudioConnectRequest = match json_body(&bytes) {
        Ok(request) => request,
        Err(error) => return error.into_response(),
    };
    let arg = owner.clone().unwrap_or_else(dummy_owner);
    match state
        .v1()
        .audio_connect(&arg, &request.device_id, request.sample_rate)
    {
        Ok(_) => Json(state.v1().snapshot(owner.as_ref())).into_response(),
        Err(error) => error.into_response(),
    }
}

async fn audio_disconnect(State(state): State<FlowState>, headers: HeaderMap) -> Response {
    let owner = optional_owner(&state, &headers);
    let arg = owner.clone().unwrap_or_else(dummy_owner);
    match state.v1().audio_disconnect(&arg) {
        Ok(_) => Json(state.v1().snapshot(owner.as_ref())).into_response(),
        Err(error) => error.into_response(),
    }
}

async fn audio_recognize(State(state): State<FlowState>, bytes: Bytes) -> Response {
    let request: AudioRecognizeRequest = match json_body(&bytes) {
        Ok(request) => request,
        Err(error) => return error.into_response(),
    };
    match state.v1().audio_recognize(&dummy_owner(), request) {
        Ok(value) => Json(value).into_response(),
        Err(error) => error.into_response(),
    }
}

async fn audio_labels(State(state): State<FlowState>) -> Json<Value> {
    Json(state.v1().audio_labels())
}

fn audio_frame_message(
    rate: u32,
    channels: u16,
    sample_rate: u32,
    samples: &[f32],
    timestamp_ns: u64,
    sequence: u64,
) -> Vec<u8> {
    let sample_count = samples.len() / channels.max(1) as usize;
    let payload_bytes = samples.len() * 2;
    let mut message = vec![0u8; 64 + payload_bytes];
    message[0..4].copy_from_slice(&0x31464145u32.to_le_bytes());
    message[4] = 1;
    message[6..8].copy_from_slice(&64u16.to_le_bytes());
    message[8..12].copy_from_slice(&(sample_rate as i32).to_le_bytes());
    message[12..14].copy_from_slice(&channels.to_le_bytes());
    message[14..16].copy_from_slice(&16u16.to_le_bytes());
    message[16..20].copy_from_slice(&(sample_count as i32).to_le_bytes());
    message[20..24].copy_from_slice(&(payload_bytes as i32).to_le_bytes());
    message[24..32].copy_from_slice(&(timestamp_ns as i64).to_le_bytes());
    message[32..40].copy_from_slice(&(sequence as i64).to_le_bytes());
    let _ = rate;
    for (index, sample) in samples.iter().enumerate() {
        let value = (sample.clamp(-1.0, 1.0) * 32767.0) as i16;
        let out = 64 + index * 2;
        message[out..out + 2].copy_from_slice(&value.to_le_bytes());
    }
    message
}

async fn audio_stream(
    State(state): State<FlowState>,
    ws: Result<WebSocketUpgrade, WebSocketUpgradeRejection>,
) -> Response {
    let Ok(ws) = ws else {
        return Json(json!({
            "ok": true,
            "message": "Use WebSocket upgrade for raw PCM16 LE stream (AudioFrameCodec 64-byte header).",
        }))
        .into_response();
    };
    let runtime = state.v1().clone();
    let Ok((mut reader, rate, channels)) = runtime.audio_subscribe() else {
        return V1Error::not_connected("音频设备未连接").into_response();
    };
    ws.on_upgrade(move |mut socket| async move {
        let token = CancellationToken::new();
        loop {
            match reader.read_window(1024, &token).await {
                Ok(window) => {
                    let message = audio_frame_message(
                        rate,
                        channels,
                        window.sample_rate,
                        &window.samples,
                        window.time.received_ns,
                        window.id.sequence,
                    );
                    if socket.send(Message::Binary(message.into())).await.is_err() {
                        break;
                    }
                }
                Err(_) => break,
            }
        }
        let _ = socket.send(Message::Close(None)).await;
    })
}

#[derive(Deserialize, Default)]
#[serde(rename_all = "camelCase")]
struct PadSessionRequest {
    #[serde(default)]
    source_id: Option<String>,
}

async fn pad_create(State(state): State<FlowState>, headers: HeaderMap, bytes: Bytes) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    let request: PadSessionRequest = if bytes.iter().all(u8::is_ascii_whitespace) {
        PadSessionRequest::default()
    } else {
        match json_body(&bytes) {
            Ok(request) => request,
            Err(error) => return error.into_response(),
        }
    };
    let scope = state.v1().get_or_create_scope(&owner);
    let value = scope.ensure_pad_session(request.source_id);
    state.v1().publish_state(&owner);
    Json(value).into_response()
}

async fn pad_delete(State(state): State<FlowState>, headers: HeaderMap) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    if let Some(scope) = state.v1().scope(&owner) {
        let value = scope.remove_pad_session();
        state.v1().publish_state(&owner);
        Json(value).into_response()
    } else {
        Json(json!({ "ok": true })).into_response()
    }
}

async fn pad_ws(
    State(state): State<FlowState>,
    headers: HeaderMap,
    ws: Result<WebSocketUpgrade, WebSocketUpgradeRejection>,
) -> Response {
    let owner = match required_owner(&state, &headers) {
        Ok(owner) => owner,
        Err(response) => return response,
    };
    let Some(scope) = state.v1().scope(&owner) else {
        return V1Error::not_found("session-not-found", "当前 owner 没有手柄会话").into_response();
    };
    if !scope.has_pad_session() {
        return V1Error::not_found("session-not-found", "当前 owner 没有手柄会话").into_response();
    }
    let Ok(ws) = ws else {
        return V1Error::invalid("pad 会话需要 WebSocket 升级请求").into_response();
    };
    let state = state.clone();
    ws.on_upgrade(move |socket| pad_session_ws(socket, state, owner))
}

async fn pad_session_ws(mut socket: WebSocket, state: FlowState, owner: OwnerId) {
    let Some(scope) = state.v1().scope(&owner) else {
        let _ = socket.send(Message::Close(None)).await;
        return;
    };
    if let Err(error) = scope.attach_pad_client() {
        let payload = json!({ "error": { "code": error.code, "message": error.message } });
        let _ = socket.send(Message::Text(payload.to_string().into())).await;
        let _ = socket.send(Message::Close(None)).await;
        return;
    }
    loop {
        if !state.leases().is_active(&owner) {
            break;
        }
        match socket.recv().await {
            Some(Ok(Message::Text(text))) => {
                let value: Value = match serde_json::from_str(text.as_str()) {
                    Ok(value) => value,
                    Err(_) => continue,
                };
                match scope.apply_pad_frame(&value) {
                    Ok(Some(reply)) => {
                        if socket
                            .send(Message::Text(reply.to_string().into()))
                            .await
                            .is_err()
                        {
                            break;
                        }
                    }
                    Ok(None) => {}
                    Err(error) => {
                        let payload = json!({
                            "error": { "code": error.code, "message": error.message }
                        });
                        if socket
                            .send(Message::Text(payload.to_string().into()))
                            .await
                            .is_err()
                        {
                            break;
                        }
                    }
                }
            }
            Some(Ok(Message::Binary(_))) | Some(Ok(Message::Pong(_))) => {}
            Some(Ok(Message::Ping(payload))) => {
                if socket.send(Message::Pong(payload)).await.is_err() {
                    break;
                }
            }
            Some(Ok(Message::Close(_))) | None => break,
            Some(Err(_)) => break,
        }
    }
    scope.detach_pad_client();
    state.v1().publish_state(&owner);
    let _ = socket.send(Message::Close(None)).await;
}

async fn shutdown(State(state): State<FlowState>) -> Response {
    let leases = state.leases();
    if !leases.try_begin_shutdown() {
        return V1Error::device_busy(&dummy_owner(), "仍有运行实例，不能关闭后台服务")
            .into_response();
    }
    state.v1().request_shutdown();
    Json(json!({ "ok": true })).into_response()
}
