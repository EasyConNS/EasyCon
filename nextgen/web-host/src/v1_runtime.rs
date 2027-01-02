//! Owner-scoped runtime for the `/api/v1` surface.
//!
//! The legacy `/api/*` flow host keeps its process-global [`crate::hardware::Hardware`].
//! The v1 API is the server contract used by workbenches, so its resources are owned by
//! a lease: MCU, capture, pad session, script runs, alert streams and audio all live
//! behind [`V1Runtime`] and are reclaimed when the lease is released or expires.

use std::{
    collections::{HashMap, VecDeque},
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex, MutexGuard, Weak,
        atomic::{AtomicBool, AtomicU64, Ordering},
    },
    time::{Duration, Instant},
};

use axum::http::StatusCode;
use easycon_device::{Button, Gamepad, Hat, Report, Stick, StickId};
use easycon_sense::{
    CaptureClock,
    audio::{AudioConfig, AudioReader, AudioSession},
    video::{self, VideoFrame, VideoReader, VideoSession},
};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};
use time::OffsetDateTime;
use tokio::sync::{Notify, broadcast};
use tokio_util::sync::CancellationToken;

use crate::lease::{Holdings, LeaseHooks, LeaseList, LeaseTable, OwnerId};

pub const DEFAULT_TOKEN: &str = "easycon-token-test";
pub const HISTORY_LIMIT: usize = 64;

/// Structured `/api/v1` error (`{ "error": { code, message, details? } }`).
#[derive(Clone, Debug)]
pub struct V1Error {
    pub status: StatusCode,
    pub code: &'static str,
    pub message: String,
    pub details: Option<Value>,
}

impl V1Error {
    pub fn new(status: StatusCode, code: &'static str, message: impl Into<String>) -> Self {
        Self {
            status,
            code,
            message: message.into(),
            details: None,
        }
    }

    pub fn invalid(message: impl Into<String>) -> Self {
        Self::new(StatusCode::BAD_REQUEST, "invalid-request", message)
    }

    pub fn conflict(code: &'static str, message: impl Into<String>) -> Self {
        Self::new(StatusCode::CONFLICT, code, message)
    }

    pub fn not_connected(message: impl Into<String>) -> Self {
        Self::new(StatusCode::CONFLICT, "not-connected", message)
    }

    pub fn not_found(code: &'static str, message: impl Into<String>) -> Self {
        Self::new(StatusCode::NOT_FOUND, code, message)
    }

    pub fn unsupported(message: impl Into<String>) -> Self {
        Self::new(StatusCode::BAD_REQUEST, "unsupported", message)
    }

    pub fn capability_missing(message: impl Into<String>) -> Self {
        Self::new(
            StatusCode::UNPROCESSABLE_ENTITY,
            "capability-missing",
            message,
        )
    }

    pub fn device_busy(held_by: &OwnerId, message: impl Into<String>) -> Self {
        let mut error = Self::conflict("device-busy", message);
        error.details = Some(json!({ "heldBy": held_by }));
        error
    }

    pub fn with_details(mut self, details: Value) -> Self {
        self.details = Some(details);
        self
    }

    pub fn internal(message: impl Into<String>) -> Self {
        Self::new(StatusCode::INTERNAL_SERVER_ERROR, "internal", message)
    }
}

/// Insert only non-null fields, matching the .NET `WhenWritingNull` wire policy.
fn obj(items: impl IntoIterator<Item = (&'static str, Value)>) -> Value {
    let mut map = Map::new();
    for (key, value) in items {
        if !value.is_null() {
            map.insert(key.to_owned(), value);
        }
    }
    Value::Object(map)
}

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
}

/// Block (up to 5s) until the run task signals completion. `block_in_place` requires
/// the multi-threaded runtime (the production server); on a current-thread runtime
/// it panics, so we fall back to cancel-only there (no wait) rather than crash.
fn wait_run_done(done: &Arc<Notify>) {
    let Ok(handle) = tokio::runtime::Handle::try_current() else {
        return;
    };
    let done = done.clone();
    let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        tokio::task::block_in_place(|| {
            handle.block_on(async move {
                let _ = tokio::time::timeout(Duration::from_secs(5), done.notified()).await;
            })
        })
    }));
}

/// One wire event queued for SSE subscribers.
#[derive(Clone, Debug)]
pub struct EventMessage {
    pub id: u64,
    pub owner: OwnerId,
    pub kind: &'static str,
    pub data: Value,
}

struct EventBus {
    sender: broadcast::Sender<EventMessage>,
    history: Mutex<VecDeque<EventMessage>>,
    next_id: AtomicU64,
}

impl EventBus {
    fn new() -> Self {
        let (sender, _) = broadcast::channel(512);
        Self {
            sender,
            history: Mutex::new(VecDeque::new()),
            next_id: AtomicU64::new(1),
        }
    }

    fn publish(&self, owner: &OwnerId, kind: &'static str, mut data: Value) -> EventMessage {
        if let Value::Object(map) = &mut data
            && !map.contains_key("ownerId")
        {
            map.insert("ownerId".into(), json!(owner));
        }
        let message = EventMessage {
            id: self.next_id.fetch_add(1, Ordering::Relaxed),
            owner: owner.clone(),
            kind,
            data,
        };
        {
            let mut history = lock(&self.history);
            history.push_back(message.clone());
            while history.len() > 512 {
                history.pop_front();
            }
        }
        let _ = self.sender.send(message.clone());
        message
    }

    fn subscribe(&self) -> broadcast::Receiver<EventMessage> {
        self.sender.subscribe()
    }

    fn replay(&self, owner: &OwnerId, after: Option<u64>) -> Vec<EventMessage> {
        let history = lock(&self.history);
        history
            .iter()
            .filter(|event| event.owner == *owner && after.is_none_or(|id| event.id > id))
            .cloned()
            .collect()
    }
}

#[derive(Default)]
struct ShutdownState {
    requested: Arc<AtomicBool>,
    wake: Arc<Notify>,
    idle_wake: Arc<Notify>,
}

impl ShutdownState {
    fn notify_idle(&self) {
        self.idle_wake.notify_waiters();
    }
}

/// Server-owned options (`GET/PATCH /api/v1/options`).
#[derive(Clone, Debug, Default)]
pub struct ServerOptions {
    pub ocr_profile: Option<String>,
}

impl ServerOptions {
    fn json(&self) -> Value {
        obj([("ocrProfile", json!(self.ocr_profile))])
    }
}

/// Data for one accepted JS run.
#[derive(Clone, Debug)]
struct PreparedRun {
    name: String,
    source: Option<String>,
    source_kind: String,
    content: String,
    path: Option<PathBuf>,
    entry_name: Option<String>,
    project_path: Option<PathBuf>,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RunRecord {
    pub run_id: String,
    pub name: String,
    pub source: Option<String>,
    pub source_kind: String,
    pub status: String,
    pub error_code: Option<String>,
    pub error_node: Option<String>,
    pub elapsed_ms: i64,
    pub cleanup: String,
    pub diagnostic_path: Option<String>,
    #[serde(with = "time::serde::rfc3339")]
    pub started_at: OffsetDateTime,
    #[serde(with = "time::serde::rfc3339::option")]
    pub ended_at: Option<OffsetDateTime>,
}

impl RunRecord {
    fn accepted(&self) -> Value {
        json!({ "runId": self.run_id, "state": "running" })
    }
}

/// Request body of `POST /api/v1/runs`.
#[derive(Clone, Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ScriptRunRequest {
    #[serde(default)]
    pub source_kind: Option<String>,
    #[serde(default)]
    pub project_path: Option<String>,
    #[serde(default)]
    pub script_path: Option<String>,
    #[serde(default)]
    pub entry_name: Option<String>,
    #[serde(default)]
    pub content: Option<String>,
    #[serde(default)]
    pub args: Option<Vec<String>>,
}

#[derive(Clone, Debug)]
struct LastResult {
    run_id: String,
    outcome: String,
    error_code: Option<String>,
    elapsed_ms: i64,
    cleanup: String,
    diagnostic_path: Option<String>,
}

struct ActiveRun {
    run_id: String,
    name: String,
    started_at: OffsetDateTime,
    token: CancellationToken,
    /// Notified once the run task has finalized (`finish_run`), so owner release can
    /// wait for cleanup to complete (bounded, mirroring .NET).
    done: Arc<Notify>,
}

#[derive(Default)]
struct RunSlot {
    current: Option<ActiveRun>,
    history: VecDeque<RunRecord>,
    last_result: Option<LastResult>,
    stop_requested: bool,
}

impl RunSlot {
    fn state_json(&self, owner: &OwnerId) -> Value {
        let (state, run_id, name, started) = match &self.current {
            Some(active) => (
                "running",
                Some(active.run_id.clone()),
                Some(active.name.clone()),
                Some(active.started_at),
            ),
            None => ("idle", None, None, None),
        };
        let last = self.last_result.as_ref().map(|result| {
            obj([
                ("runId", json!(result.run_id)),
                ("outcome", json!(result.outcome)),
                ("errorCode", json!(result.error_code)),
                ("elapsedMs", json!(result.elapsed_ms)),
                ("cleanup", json!(result.cleanup)),
                ("diagnosticPath", json!(result.diagnostic_path)),
            ])
        });
        obj([
            ("state", json!(state)),
            ("runId", json!(run_id)),
            ("name", json!(name)),
            (
                "startedAt",
                json!(started.map(|value| {
                    value
                        .format(&time::format_description::well_known::Rfc3339)
                        .unwrap_or_default()
                })),
            ),
            ("stopRequested", json!(self.stop_requested)),
            ("lastResult", last.unwrap_or(Value::Null)),
            ("ownerId", json!(owner)),
        ])
    }
}

/// Runtime-owned MCU slot.
#[derive(Default)]
struct McuSlot {
    gamepad: Option<Box<dyn Gamepad>>,
    endpoint: Option<String>,
    firmware_name: Option<String>,
    firmware_version: Option<String>,
    console_connected: Option<bool>,
    supports_legacy_commands: bool,
    connection_epoch: u64,
    last_error: Option<String>,
    flash_progress: Option<Value>,
    debug: bool,
    mock: bool,
}

impl McuSlot {
    fn connected(&self) -> bool {
        self.gamepad.is_some() || self.mock
    }

    fn state_json(&self, flash: Option<Value>) -> Value {
        obj([
            ("connected", json!(self.connected())),
            ("endpoint", json!(self.endpoint)),
            ("firmwareName", json!(self.firmware_name)),
            ("firmwareVersion", json!(self.firmware_version)),
            ("consoleConnected", json!(self.console_connected)),
            (
                "supportsLegacyCommands",
                json!(self.supports_legacy_commands),
            ),
            ("connectionEpoch", json!(self.connection_epoch)),
            ("lastError", json!(self.last_error)),
            (
                "flashProgress",
                flash
                    .or_else(|| self.flash_progress.clone())
                    .unwrap_or(Value::Null),
            ),
        ])
    }

    fn take_gamepad(&mut self) -> Option<Box<dyn Gamepad>> {
        self.gamepad.take()
    }
}

impl Drop for McuSlot {
    fn drop(&mut self) {
        if let Some(mut pad) = self.gamepad.take() {
            let _ = pad.disconnect();
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CaptureCrop {
    pub x: i32,
    pub y: i32,
    pub width: i32,
    pub height: i32,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CaptureNormalization {
    pub crop: Option<CaptureCrop>,
    pub rotation: i32,
    pub interpolation: Option<String>,
}

impl CaptureNormalization {
    fn json(&self) -> Value {
        if self.crop.is_none() && self.rotation == 0 && self.interpolation.is_none() {
            return Value::Null;
        }
        json!({
            "crop": self.crop,
            "rotation": self.rotation,
            "interpolation": self.interpolation,
        })
    }
}

struct CaptureSlot {
    session: Option<VideoSession>,
    reader: Option<VideoReader>,
    source_id: Option<String>,
    source_name: Option<String>,
    backend: Option<String>,
    width: u32,
    height: u32,
    source_epoch: u64,
    last_error: Option<String>,
    normalization: Option<CaptureNormalization>,
}

impl Default for CaptureSlot {
    fn default() -> Self {
        Self {
            session: None,
            reader: None,
            source_id: None,
            source_name: None,
            backend: None,
            width: 0,
            height: 0,
            source_epoch: 0,
            last_error: None,
            normalization: None,
        }
    }
}

impl CaptureSlot {
    fn connected(&self) -> bool {
        self.session.is_some()
    }

    fn state_json(&self) -> Value {
        obj([
            ("connected", json!(self.connected())),
            ("sourceId", json!(self.source_id)),
            ("sourceName", json!(self.source_name)),
            ("backend", json!(self.backend)),
            ("width", json!(self.width)),
            ("height", json!(self.height)),
            ("sourceEpoch", json!(self.source_epoch)),
            ("lastError", json!(self.last_error)),
            (
                "normalization",
                self.normalization
                    .as_ref()
                    .map(CaptureNormalization::json)
                    .unwrap_or(Value::Null),
            ),
        ])
    }

    fn latest_frame(&self) -> Option<Arc<VideoFrame>> {
        self.reader.as_ref()?.latest()
    }
}

#[derive(Default)]
struct PadSlot {
    session_id: Option<String>,
    source_id: Option<String>,
    report: Report,
    left_directions: u8,
    right_directions: u8,
    clients: usize,
}

impl PadSlot {
    fn state_json(&self, owner: &OwnerId) -> Value {
        let _ = owner;
        json!({
            "connected": self.session_id.is_some() && self.clients > 0,
            "sourceId": self.source_id,
            "clients": self.clients,
        })
    }
}

/// Per-owner resource scope.
pub struct OwnerScope {
    owner: OwnerId,
    mcu: Mutex<McuSlot>,
    capture: Mutex<CaptureSlot>,
    pad: Mutex<PadSlot>,
    run: Mutex<RunSlot>,
    alerts_stream: Mutex<Option<String>>,
    released: AtomicBool,
}

impl OwnerScope {
    fn new(owner: OwnerId) -> Self {
        Self {
            owner,
            mcu: Mutex::new(McuSlot::default()),
            capture: Mutex::new(CaptureSlot::default()),
            pad: Mutex::new(PadSlot::default()),
            run: Mutex::new(RunSlot::default()),
            alerts_stream: Mutex::new(None),
            released: AtomicBool::new(false),
        }
    }

    pub fn owner(&self) -> &OwnerId {
        &self.owner
    }

    fn cleanup(&self) {
        self.released.store(true, Ordering::SeqCst);
        let run_done = {
            let slot = lock(&self.run);
            slot.current.as_ref().map(|active| {
                active.token.cancel();
                active.done.clone()
            })
        };
        if let Some(mut pad) = lock(&self.mcu).take_gamepad() {
            let _ = pad.disconnect();
        }
        if let Some(mut session) = lock(&self.capture).session.take() {
            let _ = session.stop();
        }
        let mut capture = lock(&self.capture);
        capture.reader = None;
        capture.source_id = None;
        capture.source_name = None;
        capture.width = 0;
        capture.height = 0;
        let mut pad = lock(&self.pad);
        pad.session_id = None;
        pad.clients = 0;
        pad.report = Report::default();
        pad.left_directions = 0;
        pad.right_directions = 0;
        *lock(&self.alerts_stream) = None;
        // Wait (bounded) for the cancelled run to finalize before release returns,
        // mirroring .NET's up-to-5s cleanup wait. No run lock is held here.
        if let Some(done) = run_done {
            wait_run_done(&done);
        }
    }

    pub fn is_released(&self) -> bool {
        self.released.load(Ordering::SeqCst)
    }

    fn state_snapshot(&self) -> Value {
        let (mcu, capture, pad, script, alerts) = (
            lock(&self.mcu).state_json(None),
            lock(&self.capture).state_json(),
            lock(&self.pad).state_json(&self.owner),
            lock(&self.run).state_json(&self.owner),
            json!(lock(&self.alerts_stream).clone()),
        );
        json!({ "mcu": mcu, "capture": capture, "pad": pad, "script": script, "alertsStream": alerts })
    }
}

/// Lease hooks that bridge owner release/idle back into [`V1Runtime`].
pub struct RuntimeHooks {
    runtime: Weak<V1Runtime>,
}

impl RuntimeHooks {
    pub(crate) fn new(runtime: &Arc<V1Runtime>) -> Self {
        Self {
            runtime: Arc::downgrade(runtime),
        }
    }
}

impl LeaseHooks for RuntimeHooks {
    fn released(&self, owner: &OwnerId) {
        if let Some(runtime) = self.runtime.upgrade() {
            runtime.release_owner(owner);
        }
    }

    fn holdings(&self, owner: &OwnerId) -> Option<Holdings> {
        let runtime = self.runtime.upgrade()?;
        let scope = runtime.scope(owner)?;
        let mut devices = Vec::new();
        if lock(&scope.mcu).connected() {
            devices.push("mcu".into());
        }
        if lock(&scope.capture).connected() {
            devices.push("capture".into());
        }
        let pad_sessions = {
            let pad = lock(&scope.pad);
            pad.session_id.clone().into_iter().collect()
        };
        Some(Holdings {
            devices,
            pad_sessions,
        })
    }

    fn idle(&self) {
        if let Some(runtime) = self.runtime.upgrade() {
            runtime.shutdown.notify_idle();
        }
    }
}

/// All owner-scoped server state for `/api/v1`.
pub struct V1Runtime {
    app_dir: PathBuf,
    server_id: String,
    started_at: OffsetDateTime,
    version: &'static str,
    owners: Mutex<HashMap<OwnerId, Arc<OwnerScope>>>,
    leases: Mutex<Option<LeaseTable<RuntimeHooks>>>,
    events: EventBus,
    options: Mutex<ServerOptions>,
    shutdown: ShutdownState,
    audio: Mutex<AudioRuntime>,
    alerts: Mutex<AlertsRuntime>,
}

impl V1Runtime {
    pub fn new(app_dir: PathBuf) -> Self {
        Self {
            app_dir,
            server_id: crate::lease::new_server_id(),
            started_at: OffsetDateTime::now_utc(),
            version: crate::PRODUCT_VERSION,
            owners: Mutex::new(HashMap::new()),
            leases: Mutex::new(None),
            events: EventBus::new(),
            options: Mutex::new(ServerOptions::default()),
            shutdown: ShutdownState::default(),
            audio: Mutex::new(AudioRuntime::default()),
            alerts: Mutex::new(AlertsRuntime::default()),
        }
    }

    pub fn attach_leases(&self, leases: LeaseTable<RuntimeHooks>) {
        *lock(&self.leases) = Some(leases);
    }

    fn lease_list(&self) -> LeaseList {
        let leases = lock(&self.leases).clone();
        LeaseList {
            active: leases.map(|table| table.active()).unwrap_or_default(),
        }
    }

    pub fn server_id(&self) -> &str {
        &self.server_id
    }

    pub fn started_at_rfc3339(&self) -> String {
        self.started_at
            .format(&time::format_description::well_known::Rfc3339)
            .unwrap_or_default()
    }

    pub fn version(&self) -> &'static str {
        self.version
    }

    pub fn app_dir(&self) -> &Path {
        &self.app_dir
    }

    pub fn scope(&self, owner: &OwnerId) -> Option<Arc<OwnerScope>> {
        lock(&self.owners).get(owner).cloned()
    }

    pub fn get_or_create_scope(&self, owner: &OwnerId) -> Arc<OwnerScope> {
        let mut owners = lock(&self.owners);
        owners
            .entry(owner.clone())
            .or_insert_with(|| Arc::new(OwnerScope::new(owner.clone())))
            .clone()
    }

    pub fn release_owner(&self, owner: &OwnerId) {
        let scope = lock(&self.owners).remove(owner);
        if let Some(scope) = scope {
            scope.cleanup();
        }
        lock(&self.alerts).remove_stream_for_owner(owner);
    }

    pub fn release_all(&self) {
        let owners: Vec<OwnerId> = lock(&self.owners).keys().cloned().collect();
        for owner in owners {
            self.release_owner(&owner);
        }
    }

    pub fn has_active_runs(&self) -> bool {
        let scopes: Vec<Arc<OwnerScope>> = lock(&self.owners).values().cloned().collect();
        scopes
            .iter()
            .any(|scope| lock(&scope.run).current.is_some())
    }

    pub fn shutdown_requested(&self) -> bool {
        self.shutdown.requested.load(Ordering::SeqCst)
    }

    pub fn request_shutdown(&self) {
        if !self.shutdown.requested.swap(true, Ordering::SeqCst) {
            self.shutdown.wake.notify_waiters();
        }
    }

    pub fn wait_shutdown(&self) -> impl std::future::Future<Output = ()> + Send + 'static {
        let requested = self.shutdown.requested.clone();
        let wake = self.shutdown.wake.clone();
        async move {
            if requested.load(Ordering::SeqCst) {
                return;
            }
            loop {
                let notified = wake.notified();
                if requested.load(Ordering::SeqCst) {
                    return;
                }
                notified.await;
                if requested.load(Ordering::SeqCst) {
                    return;
                }
            }
        }
    }

    pub fn wait_idle(&self) -> impl std::future::Future<Output = ()> + Send + 'static {
        let wake = self.shutdown.idle_wake.clone();
        async move { wake.notified().await }
    }

    pub fn subscribe_events(&self) -> broadcast::Receiver<EventMessage> {
        self.events.subscribe()
    }

    pub fn replay_events(&self, owner: &OwnerId, after: Option<u64>) -> Vec<EventMessage> {
        self.events.replay(owner, after)
    }

    pub fn publish_event(&self, owner: &OwnerId, kind: &'static str, data: Value) {
        self.events.publish(owner, kind, data);
    }

    pub fn publish_state(&self, owner: &OwnerId) {
        let Some(scope) = self.scope(owner) else {
            return;
        };
        let event = json!({
            "kind": "state",
            "snapshot": self.snapshot(Some(owner)),
            "ownerId": owner,
        });
        let _ = scope;
        self.events.publish(owner, "state", event);
    }

    pub fn publish_state_all(&self) {
        let owners: Vec<OwnerId> = lock(&self.owners).keys().cloned().collect();
        for owner in owners {
            self.publish_state(&owner);
        }
    }

    pub fn snapshot(&self, owner: Option<&OwnerId>) -> Value {
        let (mcu, capture, pad, script, alerts_stream) = match owner.and_then(|id| self.scope(id)) {
            Some(scope) => {
                let mcu = lock(&scope.mcu).state_json(None);
                let capture = lock(&scope.capture).state_json();
                let pad = lock(&scope.pad).state_json(&scope.owner);
                let script = lock(&scope.run).state_json(&scope.owner);
                let alerts = json!(lock(&scope.alerts_stream).clone());
                (mcu, capture, pad, script, alerts)
            }
            None => (
                json!({
                    "connected": false,
                    "supportsLegacyCommands": false,
                    "connectionEpoch": 0,
                }),
                json!({
                    "connected": false,
                    "width": 0,
                    "height": 0,
                    "sourceEpoch": 0,
                }),
                json!({ "connected": false, "clients": 0 }),
                json!({ "state": "idle", "stopRequested": false }),
                Value::Null,
            ),
        };
        let audio = lock(&self.audio).state_json();
        let options = lock(&self.options).json();
        let server = json!({
            "id": self.server_id,
            "version": self.version,
            "apiVersion": 1,
            "startedAt": self.started_at_rfc3339(),
            "supportsOwner": true,
        });
        obj([
            ("server", server),
            ("mcu", mcu),
            ("capture", capture),
            ("pad", pad),
            ("script", script),
            ("options", options),
            ("leases", json!(self.lease_list())),
            ("audio", audio),
            ("alertsStream", alerts_stream),
        ])
    }

    // ---- options ----------------------------------------------------------

    pub fn options_json(&self) -> Value {
        lock(&self.options).json()
    }

    pub fn patch_options(&self, ocr_profile: Option<String>) -> Value {
        let mut options = lock(&self.options);
        if let Some(profile) = ocr_profile {
            options.ocr_profile = (!profile.trim().is_empty()).then_some(profile);
        }
        let value = options.json();
        drop(options);
        self.publish_state_all();
        value
    }

    // ---- MCU --------------------------------------------------------------

    pub fn mcu_ports(&self, owner: &OwnerId) -> Result<Vec<String>, V1Error> {
        self.get_or_create_scope(owner);
        easycon_device::ports()
            .map(|ports| ports.into_iter().map(|port| port.name).collect())
            .map_err(|error| V1Error::internal(error.to_string()))
    }

    pub fn connect_mcu(&self, owner: &OwnerId, endpoint: &str) -> Result<Value, V1Error> {
        let scope = self.get_or_create_scope(owner);
        let target = if endpoint.trim().is_empty() {
            "auto"
        } else {
            endpoint.trim()
        };
        if !target.eq_ignore_ascii_case("mock") && !target.eq_ignore_ascii_case("auto") {
            let others: Vec<(OwnerId, Arc<OwnerScope>)> = lock(&self.owners)
                .iter()
                .filter(|(other, _)| *other != owner)
                .map(|(other, scope)| (other.clone(), scope.clone()))
                .collect();
            for (other, other_scope) in others {
                let mcu = lock(&other_scope.mcu);
                if mcu.connected()
                    && mcu
                        .endpoint
                        .as_deref()
                        .is_some_and(|value| value.eq_ignore_ascii_case(target))
                {
                    return Err(V1Error::device_busy(
                        &other,
                        "该单片机端口正被其他 owner 租约占用",
                    ));
                }
            }
        }
        if lock(&scope.mcu).connected() {
            return Ok(self.snapshot(Some(owner)));
        }
        let token = CancellationToken::new();
        if target.eq_ignore_ascii_case("mock") {
            let mut mcu = lock(&scope.mcu);
            mcu.mock = true;
            mcu.endpoint = Some("mock".into());
            mcu.firmware_name = Some("EasyCon Mock MCU".into());
            mcu.firmware_version = Some(self.version.into());
            mcu.console_connected = Some(false);
            mcu.supports_legacy_commands = true;
            mcu.connection_epoch += 1;
            mcu.last_error = None;
            drop(mcu);
            self.publish_state(owner);
            return Ok(self.snapshot(Some(owner)));
        }
        let target_owned = target.to_owned();
        let opened = if target.eq_ignore_ascii_case("auto") {
            easycon_device::ports()
                .ok()
                .and_then(|ports| ports.into_iter().next())
                .ok_or_else(|| "没有可用单片机端口".to_owned())
                .and_then(|port| {
                    easycon_device::connect_serial(&port.name, &token)
                        .map(|pad| (port.name, pad))
                        .map_err(|error| error.to_string())
                })
        } else {
            easycon_device::connect_serial(&target_owned, &token)
                .map(|pad| (target_owned.clone(), pad))
                .map_err(|error| error.to_string())
        };
        match opened {
            Ok((port, pad)) => {
                let mut mcu = lock(&scope.mcu);
                mcu.gamepad = Some(pad);
                mcu.mock = false;
                mcu.endpoint = Some(port);
                mcu.firmware_name = None;
                mcu.firmware_version = None;
                mcu.console_connected = None;
                mcu.supports_legacy_commands = false;
                mcu.connection_epoch += 1;
                mcu.last_error = None;
                drop(mcu);
                self.publish_state(owner);
                Ok(self.snapshot(Some(owner)))
            }
            Err(error) => {
                let mut mcu = lock(&scope.mcu);
                mcu.gamepad = None;
                mcu.mock = false;
                mcu.endpoint = Some(target.to_owned());
                mcu.last_error = Some(error.clone());
                mcu.connection_epoch += 1;
                drop(mcu);
                self.publish_state(owner);
                Err(V1Error::new(
                    StatusCode::BAD_REQUEST,
                    "invalid-request",
                    format!("单片机连接失败: {error}"),
                ))
            }
        }
    }

    pub fn disconnect_mcu(&self, owner: &OwnerId) -> Result<Value, V1Error> {
        if let Some(scope) = self.scope(owner) {
            if let Some(mut pad) = lock(&scope.mcu).take_gamepad() {
                let _ = pad.disconnect();
            }
            let mut mcu = lock(&scope.mcu);
            mcu.mock = false;
            mcu.endpoint = None;
            mcu.firmware_name = None;
            mcu.firmware_version = None;
            mcu.console_connected = None;
            mcu.supports_legacy_commands = false;
            mcu.last_error = None;
            mcu.flash_progress = None;
            mcu.connection_epoch += 1;
            drop(mcu);
            self.publish_state(owner);
        }
        Ok(self.snapshot(Some(owner)))
    }

    pub fn mcu_command(
        &self,
        owner: &OwnerId,
        request: DeviceCommandRequest,
    ) -> Result<Value, V1Error> {
        const ALLOWED: &[&str] = &[
            "capture-image",
            "get-firmware",
            "flash",
            "clear-flash",
            "get-flash-progress",
            "record",
            "start-record",
            "stop-record",
            "get-record-script",
            "remote-start",
            "remote-stop",
            "reset",
        ];
        let op = request.op.trim();
        if op.is_empty() {
            return Err(V1Error::invalid("缺少 op 字段"));
        }
        if !ALLOWED.contains(&op) {
            return Err(V1Error::invalid(format!(
                "该命令已移至 pad WebSocket cmd 帧，HTTP 不支持: {op}"
            )));
        }
        let scope = self.get_or_create_scope(owner);
        let mock = lock(&scope.mcu).connected() && lock(&scope.mcu).mock;
        if !lock(&scope.mcu).connected() {
            return Err(V1Error::not_connected("当前 owner 未连接单片机"));
        }
        if mock {
            return Ok(json!({ "ok": true }));
        }
        match op {
            "reset" => {
                let result = {
                    let mut mcu = lock(&scope.mcu);
                    let Some(pad) = mcu.gamepad.as_mut() else {
                        return Err(V1Error::not_connected("当前 owner 未连接单片机"));
                    };
                    pad.reset(&CancellationToken::new())
                        .map(|_| json!({ "ok": true }))
                        .map_err(|error| V1Error::internal(error.to_string()))
                };
                result
            }
            "get-firmware" => Ok(json!({ "ok": true, "text": null })),
            "get-flash-progress" => {
                let flash = lock(&scope.mcu).flash_progress.clone().unwrap_or(json!({
                    "percent": 0,
                }));
                Ok(json!({ "ok": true, "value": flash.get("percent").and_then(Value::as_i64) }))
            }
            "flash" | "record" | "start-record" | "stop-record" | "get-record-script"
            | "capture-image" | "clear-flash" | "remote-start" | "remote-stop" => Err(
                V1Error::capability_missing(format!("Rust 服务端尚未实现单片机命令: {op}")),
            ),
            _ => Err(V1Error::invalid(format!("不支持的单片机命令: {op}"))),
        }
    }

    pub fn set_mcu_debug(&self, owner: &OwnerId, enabled: bool) {
        let scope = self.get_or_create_scope(owner);
        lock(&scope.mcu).debug = enabled;
    }

    // ---- capture ----------------------------------------------------------

    pub fn capture_sources(
        &self,
        _owner: &OwnerId,
        _backend: Option<&str>,
    ) -> Result<Value, V1Error> {
        let sources = video::devices()
            .map_err(|error| V1Error::internal(error.to_string()))?
            .into_iter()
            .map(|device| {
                let backend = if cfg!(target_os = "windows") {
                    "DSHOW"
                } else if cfg!(target_os = "macos") {
                    "AVFOUNDATION"
                } else if cfg!(target_os = "linux") {
                    "V4L2"
                } else {
                    "CCAP"
                };
                json!({
                    "sourceId": device.id,
                    "name": device.name,
                    "backend": backend,
                    "displayKey": format!("{}:{}", backend, device.name),
                })
            })
            .collect::<Vec<_>>();
        Ok(json!({ "sources": sources }))
    }

    pub fn connect_capture(
        &self,
        owner: &OwnerId,
        source_id: &str,
        _backend: Option<&str>,
        normalization: Option<CaptureNormalization>,
    ) -> Result<Value, V1Error> {
        let source_id = source_id.trim();
        if source_id.is_empty() {
            return Err(V1Error::invalid("缺少 sourceId"));
        }
        let others: Vec<(OwnerId, Arc<OwnerScope>)> = lock(&self.owners)
            .iter()
            .filter(|(other, _)| *other != owner)
            .map(|(other, scope)| (other.clone(), scope.clone()))
            .collect();
        for (other, scope) in others {
            let capture = lock(&scope.capture);
            if capture.connected() && capture.source_id.as_deref() == Some(source_id) {
                return Err(V1Error::device_busy(&other, "该视频源已被其他 owner 占用"));
            }
        }
        let scope = self.get_or_create_scope(owner);
        {
            let mut capture = lock(&scope.capture);
            if capture.source_id.as_deref() == Some(source_id) && capture.connected() {
                return Ok(self.snapshot(Some(owner)));
            }
            if let Some(mut session) = capture.session.take() {
                let _ = session.stop();
            }
            capture.reader = None;
            capture.last_error = None;
        }
        let devices = video::devices().map_err(|error| V1Error::internal(error.to_string()))?;
        let device = devices
            .into_iter()
            .find(|device| device.id == source_id)
            .or_else(|| {
                source_id.parse::<usize>().ok().and_then(|index| {
                    video::devices()
                        .ok()
                        .and_then(|all| all.get(index).cloned())
                })
            })
            .ok_or_else(|| {
                V1Error::new(
                    StatusCode::NOT_FOUND,
                    "invalid-source",
                    format!("找不到采集源: {source_id}"),
                )
            })?;
        let opened = VideoSession::open_default(&device.id, CaptureClock::default());
        match opened {
            Ok(session) => {
                let reader = session.subscribe();
                let format = session.format().clone();
                let mut capture = lock(&scope.capture);
                capture.source_id = Some(device.id.clone());
                capture.source_name = Some(device.name.clone());
                capture.backend = Some(if cfg!(target_os = "windows") {
                    "DSHOW".into()
                } else if cfg!(target_os = "macos") {
                    "AVFOUNDATION".into()
                } else if cfg!(target_os = "linux") {
                    "V4L2".into()
                } else {
                    "CCAP".into()
                });
                capture.width = format.width;
                capture.height = format.height;
                capture.source_epoch += 1;
                capture.last_error = None;
                capture.normalization = normalization;
                capture.reader = Some(reader);
                capture.session = Some(session);
                drop(capture);
                self.publish_state(owner);
                Ok(self.snapshot(Some(owner)))
            }
            Err(error) => {
                let mut capture = lock(&scope.capture);
                capture.last_error = Some(error.to_string());
                drop(capture);
                self.publish_state(owner);
                Err(V1Error::new(
                    StatusCode::BAD_REQUEST,
                    "invalid-source",
                    format!("采集源打开失败: {}", device.id),
                ))
            }
        }
    }

    pub fn disconnect_capture(&self, owner: &OwnerId) -> Result<Value, V1Error> {
        if let Some(scope) = self.scope(owner) {
            let mut capture = lock(&scope.capture);
            if let Some(mut session) = capture.session.take() {
                let _ = session.stop();
            }
            capture.reader = None;
            capture.source_id = None;
            capture.source_name = None;
            capture.backend = None;
            capture.width = 0;
            capture.height = 0;
            capture.source_epoch += 1;
            capture.normalization = None;
            drop(capture);
            self.publish_state(owner);
        }
        Ok(self.snapshot(Some(owner)))
    }

    pub fn capture_latest(&self, owner: &OwnerId) -> Option<Arc<VideoFrame>> {
        let scope = self.scope(owner)?;
        let capture = lock(&scope.capture);
        capture.latest_frame()
    }

    pub fn capture_reader(&self, owner: &OwnerId) -> Option<VideoReader> {
        let scope = self.scope(owner)?;
        lock(&scope.capture).reader.clone()
    }

    pub fn capture_epoch(&self, owner: &OwnerId) -> Option<u64> {
        let scope = self.scope(owner)?;
        let capture = lock(&scope.capture);
        capture.connected().then_some(capture.source_epoch)
    }

    // ---- audio / alerts are implemented in the sibling submodules ---------

    pub fn audio_devices(&self) -> Value {
        lock(&self.audio).devices_json()
    }

    pub fn audio_connect(
        &self,
        owner: &OwnerId,
        device_id: &str,
        sample_rate: Option<u32>,
    ) -> Result<Value, V1Error> {
        lock(&self.audio).connect(device_id, sample_rate)?;
        self.publish_state_all();
        Ok(self.snapshot(Some(owner)))
    }

    pub fn audio_disconnect(&self, owner: &OwnerId) -> Result<Value, V1Error> {
        lock(&self.audio).disconnect()?;
        self.publish_state_all();
        Ok(self.snapshot(Some(owner)))
    }

    pub fn audio_recognize(
        &self,
        owner: &OwnerId,
        request: AudioRecognizeRequest,
    ) -> Result<Value, V1Error> {
        lock(&self.audio).recognize(&self.app_dir, request)
    }

    pub fn audio_labels(&self) -> Value {
        lock(&self.audio).labels_json(&self.app_dir)
    }

    pub fn audio_state(&self) -> Value {
        lock(&self.audio).state_json()
    }

    pub fn audio_subscribe(&self) -> Result<(AudioReader, u32, u16), V1Error> {
        lock(&self.audio).subscribe()
    }

    // ---- alerts -----------------------------------------------------------

    pub fn alerts_config(&self) -> Value {
        lock(&self.alerts).config_json()
    }

    pub fn save_alerts_config(&self, owner: &OwnerId, value: Value) -> Result<Value, V1Error> {
        let config = lock(&self.alerts).save(&self.app_dir, value)?;
        self.publish_state(owner);
        Ok(config)
    }

    pub fn test_alert(&self, owner: &OwnerId, request: AlertTestRequest) -> Value {
        let result = lock(&self.alerts).test(&self.app_dir, request);
        self.publish_event(owner, "alert", result.clone());
        result
    }

    pub fn qq_verify(&self, request: AlertQqVerifyRequest) -> Value {
        lock(&self.alerts).qq_verify(request)
    }

    pub fn qq_bind(&self, owner: &OwnerId, request: AlertQqBindRequest) -> Value {
        lock(&self.alerts).qq_bind(owner, request)
    }

    pub fn qq_bind_status(&self, owner: &OwnerId, operation_id: &str) -> Result<Value, V1Error> {
        lock(&self.alerts).qq_bind_status(owner, operation_id)
    }

    pub fn cancel_qq_bind(&self, owner: &OwnerId, operation_id: &str) -> Result<Value, V1Error> {
        lock(&self.alerts).cancel_qq_bind(owner, operation_id)
    }

    pub fn qq_bind_status_any(&self, operation_id: &str) -> Result<Value, V1Error> {
        lock(&self.alerts).qq_bind_status_any(operation_id)
    }

    pub fn cancel_qq_bind_any(&self, operation_id: &str) -> Result<Value, V1Error> {
        lock(&self.alerts).cancel_qq_bind_any(operation_id)
    }

    pub fn create_alerts_stream(&self, owner: &OwnerId, port: u16) -> Value {
        let stream_id = crate::lease::new_server_id();
        let mut alerts = lock(&self.alerts);
        alerts.remove_stream_for_owner(owner);
        alerts.streams.insert(owner.clone(), stream_id.clone());
        *lock(&self.get_or_create_scope(owner).alerts_stream) = Some(stream_id.clone());
        drop(alerts);
        self.publish_state(owner);
        json!({ "wsUrl": format!("/api/v1/alerts/stream/{stream_id}/ws") })
    }

    pub fn ensure_alerts_stream(&self, owner: &OwnerId) -> Result<String, V1Error> {
        let scope = self.get_or_create_scope(owner);
        if let Some(stream) = lock(&scope.alerts_stream).clone() {
            return Ok(stream);
        }
        let value = self.create_alerts_stream(owner, 0);
        Ok(value["wsUrl"]
            .as_str()
            .unwrap_or_default()
            .trim_start_matches("/api/v1/alerts/stream/")
            .trim_end_matches("/ws")
            .to_owned())
    }

    pub fn alerts_stream_owner(&self, stream_id: &str) -> Option<OwnerId> {
        lock(&self.alerts)
            .streams
            .iter()
            .find(|(_, id)| id.as_str() == stream_id)
            .map(|(owner, _)| owner.clone())
    }

    pub fn alerts_stream_exists(&self, stream_id: &str) -> bool {
        self.alerts_stream_owner(stream_id).is_some()
    }

    pub fn alerts_stream_clients(
        &self,
        stream_id: &str,
    ) -> Option<tokio::sync::broadcast::Sender<Value>> {
        lock(&self.alerts).stream_channels.get(stream_id).cloned()
    }

    pub fn alerts_stream_channel(&self, stream_id: &str) -> tokio::sync::broadcast::Sender<Value> {
        lock(&self.alerts)
            .stream_channels
            .entry(stream_id.to_owned())
            .or_insert_with(|| {
                let (sender, _) = tokio::sync::broadcast::channel(128);
                sender
            })
            .clone()
    }

    // ---- runs -------------------------------------------------------------

    pub fn start_run(
        self: &Arc<Self>,
        owner: &OwnerId,
        request: ScriptRunRequest,
    ) -> Result<Value, V1Error> {
        let prepared = self.prepare_run(request)?;
        let scope = self.get_or_create_scope(owner);
        let done = Arc::new(Notify::new());
        let (run_id, token, record) = {
            let mut slot = lock(&scope.run);
            if slot.current.is_some() {
                let busy = slot
                    .current
                    .as_ref()
                    .map(|active| active.run_id.clone())
                    .unwrap_or_default();
                return Err(
                    V1Error::conflict("run-busy", "已有脚本正在运行").with_details(json!({
                        "runId": busy,
                        "currentRunId": busy,
                        "heldBy": owner,
                    })),
                );
            }
            let run_id = crate::lease::new_server_id();
            let started_at = OffsetDateTime::now_utc();
            let record = RunRecord {
                run_id: run_id.clone(),
                name: prepared.name.clone(),
                source: prepared.source.clone(),
                source_kind: prepared.source_kind.clone(),
                status: "running".into(),
                error_code: None,
                error_node: None,
                elapsed_ms: 0,
                cleanup: "NotRequired".into(),
                diagnostic_path: None,
                started_at,
                ended_at: None,
            };
            slot.current = Some(ActiveRun {
                run_id: run_id.clone(),
                name: prepared.name.clone(),
                started_at,
                token: CancellationToken::new(),
                done: done.clone(),
            });
            slot.stop_requested = false;
            slot.history.push_back(record.clone());
            while slot.history.len() > HISTORY_LIMIT {
                slot.history.pop_front();
            }
            let token = slot.current.as_ref().unwrap().token.clone();
            (run_id, token, record)
        };
        self.publish_event(
            owner,
            "run",
            json!({ "kind": "run", "run": record, "ownerId": owner }),
        );
        self.publish_state(owner);

        let runtime = Arc::clone(self);
        let owner = owner.clone();
        let scope = Arc::clone(&scope);
        let task_run_id = run_id.clone();
        let task_done = done.clone();
        tokio::spawn(async move {
            let result = tokio::task::spawn_blocking({
                let prepared = prepared.clone();
                let scope = Arc::clone(&scope);
                let token = token.clone();
                move || execute_run(&scope, &prepared, &token)
            })
            .await
            .unwrap_or_else(|error| RunOutcome {
                error: Some(format!("运行任务异常: {error}")),
                cancelled: false,
                elapsed_ms: 0,
            });
            runtime.finish_run(&owner, &scope, &task_run_id, result);
            task_done.notify_one();
        });

        Ok(json!({ "runId": run_id, "state": "running" }))
    }

    fn prepare_run(&self, request: ScriptRunRequest) -> Result<PreparedRun, V1Error> {
        let raw_kind = request
            .source_kind
            .as_deref()
            .map(str::trim)
            .unwrap_or_default();
        if raw_kind.is_empty() {
            return Err(V1Error::invalid("sourceKind 不能为空（file 或 content）"));
        }
        let kind = raw_kind.to_ascii_lowercase();
        match kind.as_str() {
            "file" => {
                if request.content.is_some() {
                    return Err(V1Error::invalid("file 运行不能同时提供 content"));
                }
                let entry = request
                    .script_path
                    .as_deref()
                    .filter(|value| !value.trim().is_empty())
                    .or(request.entry_name.as_deref())
                    .unwrap_or("");
                if entry.trim().is_empty() {
                    return Err(V1Error::invalid("file 运行需要 scriptPath 或 entryName"));
                }
                let project_path = request
                    .project_path
                    .as_deref()
                    .filter(|value| !value.trim().is_empty())
                    .map(|value| PathBuf::from(value));
                if let Some(project) = &project_path
                    && !project.is_dir()
                {
                    return Err(V1Error::invalid(format!(
                        "项目目录不存在: {}",
                        project.display()
                    )));
                }
                if project_path.is_none() && !Path::new(entry).is_absolute() {
                    return Err(V1Error::invalid(
                        "未提供 projectPath 时 scriptPath 必须是绝对路径",
                    ));
                }
                let full = match &project_path {
                    Some(project) if !Path::new(entry).is_absolute() => project.join(entry),
                    _ => PathBuf::from(entry),
                };
                let full = std::fs::canonicalize(&full).unwrap_or(full);
                if !full.is_file() {
                    return Err(V1Error::invalid(format!(
                        "脚本文件不存在: {}",
                        full.display()
                    )));
                }
                let content = std::fs::read_to_string(&full)
                    .map_err(|error| V1Error::invalid(format!("读取脚本失败: {error}")))?;
                let name = full
                    .file_name()
                    .map(|value| value.to_string_lossy().into_owned())
                    .unwrap_or_else(|| entry.to_owned());
                Ok(PreparedRun {
                    name,
                    source: Some(full.to_string_lossy().into_owned()),
                    source_kind: "file".into(),
                    content,
                    path: Some(full),
                    entry_name: request.entry_name,
                    project_path,
                })
            }
            "content" => {
                let Some(content) = request.content else {
                    return Err(V1Error::invalid("content 运行需要 content 文本"));
                };
                if request
                    .script_path
                    .as_deref()
                    .is_some_and(|value| !value.trim().is_empty())
                {
                    return Err(V1Error::invalid("content 运行不能同时提供 scriptPath"));
                }
                let project_path = request
                    .project_path
                    .as_deref()
                    .filter(|value| !value.trim().is_empty())
                    .map(|value| PathBuf::from(value));
                if let Some(project) = &project_path
                    && !project.is_dir()
                {
                    return Err(V1Error::invalid(format!(
                        "项目目录不存在: {}",
                        project.display()
                    )));
                }
                let entry = request
                    .entry_name
                    .as_deref()
                    .filter(|value| !value.trim().is_empty())
                    .unwrap_or("unsaved.ecs")
                    .to_owned();
                Ok(PreparedRun {
                    name: entry.clone(),
                    source: Some(entry.clone()),
                    source_kind: "content".into(),
                    content,
                    path: None,
                    entry_name: Some(entry),
                    project_path,
                })
            }
            _ => Err(V1Error::invalid(format!(
                "未知的 sourceKind: {raw_kind}（应为 file 或 content）"
            ))),
        }
    }

    fn finish_run(
        &self,
        owner: &OwnerId,
        scope: &Arc<OwnerScope>,
        run_id: &str,
        outcome: RunOutcome,
    ) {
        let completed_at = OffsetDateTime::now_utc();
        let elapsed = outcome.elapsed_ms.max(0);
        let (status, error_code, cleanup) = if outcome.cancelled {
            (
                "cancelled".to_owned(),
                Some("cancelled".to_owned()),
                "Completed".to_owned(),
            )
        } else if let Some(error) = outcome.error.as_ref() {
            let _ = error;
            (
                "error".to_owned(),
                Some("runtime-error".to_owned()),
                "Completed".to_owned(),
            )
        } else {
            ("success".to_owned(), None, "NotRequired".to_owned())
        };
        let record = {
            let mut slot = lock(&scope.run);
            let Some(index) = slot
                .history
                .iter()
                .rposition(|record| record.run_id == run_id)
            else {
                return;
            };
            let record = &mut slot.history[index];
            record.status = status.clone();
            record.error_code = error_code.clone();
            record.elapsed_ms = elapsed;
            record.cleanup = cleanup.clone();
            record.ended_at = Some(completed_at);
            let record = record.clone();
            slot.last_result = Some(LastResult {
                run_id: run_id.to_owned(),
                outcome: status.clone(),
                error_code: error_code.clone(),
                elapsed_ms: elapsed,
                cleanup: cleanup.clone(),
                diagnostic_path: None,
            });
            if slot
                .current
                .as_ref()
                .is_some_and(|active| active.run_id == run_id)
            {
                slot.current = None;
            }
            slot.stop_requested = false;
            record
        };
        if !scope.is_released() {
            self.publish_event(
                owner,
                "run",
                json!({ "kind": "run", "run": record, "ownerId": owner }),
            );
            self.publish_state(owner);
        }
    }

    pub fn stop_run(&self, owner: &OwnerId) -> Result<Value, V1Error> {
        let scope = self.get_or_create_scope(owner);
        {
            let mut slot = lock(&scope.run);
            let token = slot.current.as_ref().map(|active| active.token.clone());
            if let Some(token) = token {
                slot.stop_requested = true;
                token.cancel();
            }
        }
        self.publish_state(owner);
        Ok(self.script_state(owner))
    }

    pub fn script_state(&self, owner: &OwnerId) -> Value {
        match self.scope(owner) {
            Some(scope) => lock(&scope.run).state_json(owner),
            None => json!({ "state": "idle", "stopRequested": false }),
        }
    }

    pub fn runs(&self, owner: &OwnerId, limit: usize) -> Value {
        let runs = self
            .scope(owner)
            .map(|scope| {
                let slot = lock(&scope.run);
                slot.history
                    .iter()
                    .rev()
                    .take(limit)
                    .cloned()
                    .collect::<Vec<_>>()
            })
            .unwrap_or_default();
        json!({ "runs": runs })
    }

    pub fn run_by_id(&self, owner: &OwnerId, run_id: &str) -> Option<RunRecord> {
        let scope = self.scope(owner)?;
        let slot = lock(&scope.run);
        slot.history
            .iter()
            .rev()
            .find(|record| record.run_id == run_id)
            .cloned()
    }

    pub fn script_log(&self, owner: &OwnerId, lines: Vec<Value>) {
        self.publish_event(owner, "log", json!({ "kind": "log", "runId": self.current_run_id(owner), "lines": lines, "ownerId": owner }));
    }

    fn current_run_id(&self, owner: &OwnerId) -> Option<String> {
        let scope = self.scope(owner)?;
        lock(&scope.run)
            .current
            .as_ref()
            .map(|active| active.run_id.clone())
    }
}

// ---- run execution -------------------------------------------------------

struct RunOutcome {
    error: Option<String>,
    cancelled: bool,
    elapsed_ms: i64,
}

fn execute_run(
    scope: &Arc<OwnerScope>,
    prepared: &PreparedRun,
    token: &CancellationToken,
) -> RunOutcome {
    let started = Instant::now();
    let mut host = easycon_ecs_run::Host::new();
    if token.is_cancelled() {
        return RunOutcome {
            error: None,
            cancelled: true,
            elapsed_ms: started.elapsed().as_millis() as i64,
        };
    }
    host.effects = Some(Box::new(OwnerEffects {
        scope: Arc::clone(scope),
        token: token.clone(),
    }));
    let opts = easycon_ecs_run::OptimizeOptions::default();
    let output = if let Some(path) = &prepared.path {
        easycon_ecs_run::run_project_with_host(path, &opts, host)
    } else {
        easycon_ecs_run::run_with_host(&prepared.content, &prepared.name, &opts, host)
    };
    let cancelled = token.is_cancelled();
    RunOutcome {
        error: if cancelled { None } else { output.error },
        cancelled,
        elapsed_ms: started.elapsed().as_millis() as i64,
    }
}

/// Evaluate an ECS fragment read-only (no Pad), mirroring .NET `EvalEcsRuntime`:
/// compile failure / runtime error / 200-line truncation, with `PRINT`+`ALERT`
/// captured in execution order. The 15s timeout is enforced by the async caller.
/// Returns `(ok, text)` for `EvalResultDto`.
pub fn eval_fragment(code: &str) -> (bool, String) {
    let parsed = easycon_ecs::parse_named("<eval>", code);
    if parsed.has_errors() {
        return (
            false,
            format!("[错误] 片段编译失败:\n{}", parsed.render_diagnostics()),
        );
    }
    let lines = Arc::new(Mutex::new(Vec::<String>::new()));
    let recorder = EvalRecorder {
        lines: Arc::clone(&lines),
        deadline: Instant::now() + Duration::from_secs(15),
    };
    let host = easycon_ecs_run::Host::with_effects(Box::new(recorder));
    let output = easycon_ecs_run::run_with_host(
        code,
        "<eval>",
        &easycon_ecs_run::OptimizeOptions::default(),
        host,
    );
    if let Some(error) = output.error {
        return (false, format!("[错误] 运行出错: {error}"));
    }
    let lines = lock(&lines);
    if lines.is_empty() {
        return (true, "(无 PRINT 输出)".to_owned());
    }
    let mut text = lines
        .iter()
        .take(200)
        .cloned()
        .collect::<Vec<_>>()
        .join("\n");
    if lines.len() > 200 {
        text.push_str(&format!(
            "\n[输出过长已截断：共 {} 行，仅保留前 200 行]",
            lines.len()
        ));
    }
    (true, text)
}

/// Read-only eval console: records `PRINT`/`ALERT` in order (like .NET
/// `ConsoleRecorder`); `WAIT` sleeps bounded by the deadline, pad actions no-op.
struct EvalRecorder {
    lines: Arc<Mutex<Vec<String>>>,
    deadline: Instant,
}

impl easycon_ecs_run::HostEffects for EvalRecorder {
    fn wait(&mut self, ms: i32) {
        let end = Instant::now() + Duration::from_millis(ms.max(0) as u64);
        while Instant::now() < end && Instant::now() < self.deadline {
            std::thread::sleep(Duration::from_millis(20));
        }
    }
    fn key(&mut self, _code: u32, _duration: i32) {}
    fn key_state(&mut self, _code: u32, _down: bool) {}
    fn stick_set(&mut self, _stick: u32, _x: u8, _y: u8) {}
    fn stick_click(&mut self, _stick: u32, _x: u8, _y: u8, _duration: i32) {}
    fn amiibo(&mut self, _index: u32) {}
    fn print(&mut self, line: String) {
        lock(&self.lines).push(line);
    }
    fn alert(&mut self, message: String) {
        lock(&self.lines).push(format!("[ALERT] {message}"));
    }
}

/// Live `HostEffects` backed by the owner's connected gamepad or mock MCU.
struct OwnerEffects {
    scope: Arc<OwnerScope>,
    token: CancellationToken,
}

impl OwnerEffects {
    fn with_pad(&self, action: impl FnOnce(&mut Box<dyn Gamepad>, &CancellationToken)) {
        if self.token.is_cancelled() {
            return;
        }
        let mut mcu = lock(&self.scope.mcu);
        if let Some(pad) = mcu.gamepad.as_mut() {
            action(pad, &self.token);
        }
    }

    fn button(&self, code: u32, down: bool) {
        if code == 32 || code == 33 {
            let stick = if code == 32 {
                StickId::Left
            } else {
                StickId::Right
            };
            self.with_pad(|pad, token| {
                let _ = pad.center_stick(stick, token);
            });
            return;
        }
        if let Some(button) = button_from_code(code) {
            self.with_pad(|pad, token| {
                let _ = if down {
                    pad.press(button, token)
                } else {
                    pad.release(button, token)
                };
            });
            return;
        }
        if code >= 0x10 && code <= 0x18 {
            if down {
                let hat = hat_from_code(code & 0x0f);
                self.with_pad(|pad, token| {
                    let _ = pad.set_hat(hat, token);
                });
            }
        }
    }

    fn stick(&self, stick: u32, x: u8, y: u8) {
        let id = if stick == 1 {
            StickId::Right
        } else {
            StickId::Left
        };
        self.with_pad(|pad, token| {
            let _ = pad.set_stick(id, Stick { x, y }, token);
        });
    }
}

fn button_from_code(code: u32) -> Option<Button> {
    Some(match code {
        0 => Button::Y,
        1 => Button::B,
        2 => Button::A,
        3 => Button::X,
        4 => Button::L,
        5 => Button::R,
        6 => Button::ZL,
        7 => Button::ZR,
        8 => Button::Minus,
        9 => Button::Plus,
        10 => Button::LeftStick,
        11 => Button::RightStick,
        12 => Button::Home,
        13 => Button::Capture,
        _ => return None,
    })
}

fn hat_from_code(code: u32) -> Hat {
    match code {
        0 => Hat::Up,
        1 => Hat::UpRight,
        2 => Hat::Right,
        3 => Hat::DownRight,
        4 => Hat::Down,
        5 => Hat::DownLeft,
        6 => Hat::Left,
        7 => Hat::UpLeft,
        _ => Hat::Center,
    }
}

impl easycon_ecs_run::HostEffects for OwnerEffects {
    fn wait(&mut self, ms: i32) {
        let total = if ms > 0 { ms as u64 } else { 0 };
        let mut remaining = total;
        while remaining > 0 && !self.token.is_cancelled() {
            let chunk = remaining.min(10);
            std::thread::sleep(Duration::from_millis(chunk));
            remaining -= chunk;
        }
    }

    fn key(&mut self, code: u32, duration: i32) {
        self.button(code, true);
        self.wait(duration);
        self.button(code, false);
    }

    fn key_state(&mut self, code: u32, down: bool) {
        self.button(code, down);
    }

    fn stick_set(&mut self, stick: u32, x: u8, y: u8) {
        self.stick(stick, x, y);
    }

    fn stick_click(&mut self, stick: u32, x: u8, y: u8, duration: i32) {
        self.stick(stick, x, y);
        self.wait(duration);
        self.stick(stick, 128, 128);
    }

    fn amiibo(&mut self, _index: u32) {}

    fn print(&mut self, line: String) {
        let _ = line;
    }

    fn alert(&mut self, _message: String) {}
}

// ---- request payloads and owner-scoped command execution ------------------

#[derive(Clone, Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DeviceCommandRequest {
    #[serde(default)]
    pub op: String,
    #[serde(default)]
    pub text: Option<String>,
    #[serde(default)]
    pub index: Option<i64>,
    #[serde(default)]
    pub value: Option<i64>,
    #[serde(default)]
    pub bytes: Option<Vec<u8>>,
    #[serde(default)]
    pub mode: Option<String>,
    #[serde(default)]
    pub session_id: Option<String>,
    #[serde(default)]
    pub key: Option<String>,
    #[serde(default)]
    pub duration: Option<i64>,
    #[serde(default)]
    pub x: Option<i64>,
    #[serde(default)]
    pub y: Option<i64>,
}

#[derive(Clone, Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AudioRecognizeRequest {
    #[serde(default)]
    pub mode: String,
    #[serde(default)]
    pub label_name: Option<String>,
    #[serde(default)]
    pub sample_seconds: Option<f64>,
    #[serde(default)]
    pub template_pcm: Option<Vec<u8>>,
    #[serde(default)]
    pub template_sample_rate: Option<i32>,
    #[serde(default)]
    pub threshold: Option<i32>,
}

#[derive(Clone, Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AlertTestRequest {
    #[serde(default)]
    pub message: Option<String>,
    #[serde(default)]
    pub title: Option<String>,
    #[serde(default)]
    pub channel: Option<String>,
    #[serde(default)]
    pub channel_config: Option<Value>,
}

#[derive(Clone, Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AlertQqVerifyRequest {
    #[serde(default)]
    pub app_id: String,
    #[serde(default)]
    pub secret: String,
    #[serde(default)]
    pub channel_id: Option<String>,
}

#[derive(Clone, Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AlertQqBindRequest {
    #[serde(default)]
    pub app_id: String,
    #[serde(default)]
    pub secret: String,
    #[serde(default)]
    pub target_kind: String,
    #[serde(default)]
    pub channel_id: Option<String>,
}

include!("v1_runtime_services.rs");

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn release_owner_waits_for_run_cleanup() {
        let runtime = Arc::new(V1Runtime::new(PathBuf::from(".")));
        let owner = OwnerId::new("easycon-owner-cleanup").unwrap();
        let scope = runtime.get_or_create_scope(&owner);
        let request = ScriptRunRequest {
            source_kind: Some("content".into()),
            content: Some("WAIT 300".into()),
            ..Default::default()
        };
        runtime.start_run(&owner, request).unwrap();
        assert!(lock(&scope.run).current.is_some());
        runtime.release_owner(&owner);
        // Release waits for the cancelled run to finalize (finish_run clears current).
        assert!(lock(&scope.run).current.is_none());
        assert!(scope.is_released());
    }
}
