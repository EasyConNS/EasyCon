//! IR-only flow endpoints (decision A2: pure IR task flow; decision B: post-hoc events).
//!
//! Five `/api/*` endpoints aligned to the .NET serve *envelope* while the task-flow
//! kernel stays pure IR: `/api/nodes` exposes the IR primitive catalog,
//! `/api/flow/run` accepts an IR `Document` (not `.NET flow.json`), `/api/node/run`
//! trials a single IR primitive. The engine is `!Send` and returns its trace only at
//! completion, so each run owns a dedicated current-thread runtime on an OS thread
//! ([`easycon_sense::project::run_document_blocking`]) and events are converted from
//! the finished trace (post-hoc): `running` runs report empty events until they end.
//!
//! Known IR-only divergences from .NET (accepted under A2): no slow-sensing reuse
//! (`reused` is always 0, no `nodeReuse` events), no exec-edge ports, OCR-in-flow and
//! text-input backends are not yet assembled (those primitives report capability
//! unavailable until model resolution lands).

use std::{
    collections::{BTreeMap, HashMap},
    sync::{Arc, Mutex, atomic::Ordering},
    thread::JoinHandle,
    time::{Duration, Instant},
};

use axum::{
    Json,
    body::Bytes,
    extract::{Query, State},
    http::StatusCode,
    response::{IntoResponse, Response},
};
use serde_json::{Value, json};
use tokio_util::sync::CancellationToken;

use easycon_device::{Delivery, Gamepad, Report, SessionInfo, WriteReceipt};
use easycon_sense::{
    ir::{
        Definition, Document, ExecutionLimits, Expr, Flow, FlowOutcome, Literal, NamedExpr, Node,
        RunControl, RunStopReason, SourceKind, SourceRef, TraceEvent, TraceKind, Type,
        ValidatedDocument, Value as IrValue,
    },
    primitives::{Capability, Kind, OutputType, PrimitiveId},
    project::{DocumentHost, HostReport, run_document_blocking},
};

use crate::flow::{FlowState, OCR_BACKENDS, get_int, get_str, invalid, parse_body};

/// Button vocabulary offered to flow authors (the `easycon_device::Button` set).
const KEYS: [&str; 14] = [
    "Y",
    "B",
    "A",
    "X",
    "L",
    "R",
    "ZL",
    "ZR",
    "Minus",
    "Plus",
    "LeftStick",
    "RightStick",
    "Home",
    "Capture",
];

// ---- run registry ----------------------------------------------------------

/// Send-able run summary stored in the registry. The `!Send` [`Execution`] is lowered
/// to this on the run thread before it exits, so handlers only ever touch Send data.
#[derive(Clone)]
pub(crate) struct RunStatus {
    name: String,
    state: String,
    steps: usize,
    total_ms: u64,
    error: Option<String>,
    error_node: Option<String>,
    events: Vec<Value>,
    records: Vec<Value>,
}

impl RunStatus {
    fn running(name: String) -> Self {
        Self {
            name,
            state: "running".into(),
            steps: 0,
            total_ms: 0,
            error: None,
            error_node: None,
            events: Vec::new(),
            records: Vec::new(),
        }
    }

    fn to_json(&self, run_id: &str) -> Value {
        json!({
            "runId": run_id,
            "name": self.name,
            "status": self.state,
            "steps": self.steps,
            "totalMs": self.total_ms,
            "error": self.error,
            "errorNode": self.error_node,
            "events": self.events,
            "records": self.records,
        })
    }
}

/// A live run handle: cooperative stop token, shared status, and the owning thread.
pub(crate) struct RunEntry {
    pub control: RunControl,
    pub status: Arc<Mutex<RunStatus>>,
    /// Owns the run thread; the registry keeps handles for the process lifetime
    /// (matches .NET: run handles are never pruned).
    #[allow(dead_code)]
    pub join: JoinHandle<()>,
}

// ---- #2 GET /api/nodes -----------------------------------------------------

/// IR primitive catalog in the .NET node-catalog envelope (`FlowNodeCatalog.cs:229`).
pub(crate) async fn nodes(State(state): State<FlowState>) -> Json<Value> {
    let _ = &state;
    let nodes: Vec<Value> = PrimitiveId::ALL
        .iter()
        .map(|id| {
            let contract = id.contract();
            let params: Vec<Value> = contract
                .inputs
                .iter()
                .map(|p| {
                    json!({
                        "name": p.name,
                        "type": p.ty,
                        "description": Value::Null,
                        "default": Value::Null,
                        "options": Value::Null,
                    })
                })
                .collect();
            let ports = vec![json!({
                "name": "out",
                "kind": "data-out",
                "type": output_type_name(contract.output),
                "description": Value::Null,
            })];
            json!({
                "type": contract.name,
                "layer": layer_of(contract.capability, contract.kind),
                "summary": summary_of(contract.name),
                "ports": ports,
                "params": params,
            })
        })
        .collect();
    Json(json!({
        "version": 1,
        "nodes": nodes,
        "slow": [
            {"name": "everyFrames", "type": "int"},
            {"name": "onChange", "type": "bool"},
            {"name": "intervalMs", "type": "int"},
        ],
        "keys": KEYS,
        "ocrBackends": OCR_BACKENDS,
    }))
}

fn layer_of(capability: Option<Capability>, kind: Kind) -> &'static str {
    match capability {
        Some(Capability::Gamepad | Capability::TextInput) => "actuation",
        Some(
            Capability::Video | Capability::Audio | Capability::TemplateMatcher | Capability::Ocr,
        ) => "sense",
        Some(Capability::Meta) => "flow",
        None => match kind {
            Kind::Meta => "flow",
            Kind::Pure => "decision",
            Kind::Effectful => "sense",
        },
    }
}

fn output_type_name(output: OutputType) -> &'static str {
    match output {
        OutputType::Frame => "image",
        OutputType::OcrResult => "text",
        OutputType::Float | OutputType::Int => "number",
        OutputType::Unit => "any",
        _ => "any",
    }
}

fn summary_of(name: &str) -> &'static str {
    match name {
        "capture" => "从采集卡抓取一帧画面",
        "read_audio" => "读取一段音频窗口",
        "region_statistics" => "统计图像区域的颜色特征",
        "image_difference" => "计算两幅图像的差异",
        "match_template" => "在图像中匹配模板",
        "ocr" => "识别图像中的文字",
        "audio_rms" => "计算音频窗口的均方根响度",
        "pad_press" => "按下手柄按键",
        "pad_release" => "松开手柄按键",
        "pad_set_hat" => "设置方向键 HAT",
        "pad_set_stick" => "设置摇杆坐标",
        "pad_center_stick" => "摇杆回中",
        "pad_apply_report" => "下发完整手柄报告",
        "pad_reset" => "手柄复位为空报告",
        "type_text" => "输入文本",
        "sleep" => "等待指定毫秒",
        "clock_now" => "读取当前时钟",
        "log" => "写一条日志",
        _ => "",
    }
}

// ---- #9 POST /api/flow/run -------------------------------------------------

pub(crate) async fn flow_run(State(state): State<FlowState>, bytes: Bytes) -> Response {
    let body = match parse_body(&bytes) {
        Ok(body) => body,
        Err(response) => return response,
    };

    // path takes priority over json (`FlowServiceState.cs:136`).
    let text = if let Some(path) = get_str(&body, "path") {
        let full = state.app_dir().join(path);
        match std::fs::read_to_string(&full) {
            Ok(text) => text,
            Err(_) => return invalid(format!("图文件不存在: {}", full.display())),
        }
    } else if let Some(json_text) = get_str(&body, "json") {
        json_text.to_owned()
    } else {
        return invalid("需要 path 或 json 字段");
    };

    let document = match Document::from_json(&text) {
        Ok(document) => document,
        Err(error) => return invalid(error.to_string()),
    };
    let name = document.entry.clone();
    let validated = match document.validate() {
        Ok(validated) => validated,
        Err(error) => return invalid(error.to_string()),
    };

    let params = json_to_params(body.get("params"));
    let max_steps = get_int(&body, "maxSteps", 3000).clamp(1, 100_000) as u64;
    let timeout_sec = get_int(&body, "timeoutSec", 1800).max(1) as u64;
    let limits = ExecutionLimits {
        iterations: max_steps,
        ..ExecutionLimits::default()
    };

    let host = match build_host(&state, &body, &validated).await {
        Ok(host) => host,
        Err(response) => return response,
    };

    let run_id = format!(
        "run-{:03}",
        state.inner.seq.fetch_add(1, Ordering::SeqCst) + 1
    );
    let control = RunControl::new();
    let status = Arc::new(Mutex::new(RunStatus::running(name)));

    let entry_control = control.clone();
    let entry_status = status.clone();
    let done = Arc::new(std::sync::atomic::AtomicBool::new(false));
    let watchdog_done = done.clone();
    let watchdog_control = control.clone();

    let join = std::thread::spawn(move || {
        // Cooperative wall-clock watchdog: the engine checks the token between nodes.
        let watchdog = std::thread::spawn(move || {
            let deadline = Instant::now() + Duration::from_secs(timeout_sec);
            while Instant::now() < deadline {
                if watchdog_done.load(Ordering::SeqCst) {
                    return;
                }
                std::thread::sleep(Duration::from_millis(50));
            }
            if !watchdog_done.load(Ordering::SeqCst) {
                watchdog_control.request_stop(RunStopReason::Aborted);
            }
        });
        let report = run_document_blocking(validated, params, host, &entry_control, limits);
        done.store(true, Ordering::SeqCst);
        let _ = watchdog.join();
        let lowered = lower_report(report, &entry_control);
        *entry_status.lock().unwrap() = lowered;
    });

    state.inner.runs.lock().await.insert(
        run_id.clone(),
        RunEntry {
            control,
            status,
            join,
        },
    );
    (StatusCode::OK, Json(json!({ "runId": run_id }))).into_response()
}

/// Assemble the resources a document needs. Video device comes from the request or
/// the first enumerated source; the gamepad is a real serial handle or a mock.
async fn build_host(
    state: &FlowState,
    body: &Value,
    document: &ValidatedDocument,
) -> Result<DocumentHost, Response> {
    let needs = document_needs(document);
    let mut host = DocumentHost {
        opencv: needs.contains(&Capability::TemplateMatcher),
        ..DocumentHost::default()
    };
    if needs.contains(&Capability::Video) {
        let device = match get_str(body, "videoDevice") {
            Some(id) => id.to_owned(),
            None => first_video_device().ok_or_else(|| invalid("视频源未连接，capture 不可用"))?,
        };
        host.video = Some(device);
    }
    if needs.contains(&Capability::Gamepad) {
        let port = get_str(body, "port").unwrap_or("mock");
        let pad: Box<dyn Gamepad> = if port.eq_ignore_ascii_case("mock") {
            Box::new(MockPad::new())
        } else {
            easycon_device::connect_serial(port, &CancellationToken::new())
                .map_err(|e| invalid(format!("单片机连接失败: {port}: {e}")))?
        };
        host.gamepad = Some(pad);
    }
    let _ = state;
    Ok(host)
}

fn first_video_device() -> Option<String> {
    easycon_sense::video::devices()
        .ok()?
        .into_iter()
        .next()
        .map(|d| d.id)
}

/// Capabilities a validated document exercises (walks every primitive call).
fn document_needs(document: &ValidatedDocument) -> Vec<Capability> {
    let mut caps = Vec::new();
    for definition in document.document().definitions.values() {
        walk_node(&definition.body, &mut caps);
    }
    caps
}

fn walk_node(node: &Node, caps: &mut Vec<Capability>) {
    let mut visit = |child: &Node| walk_node(child, caps);
    match &node.flow {
        Flow::Primitive { name, version, .. } => {
            if let Some(id) = PrimitiveId::lookup(name, *version) {
                if let Some(cap) = id.contract().capability {
                    if !caps.contains(&cap) {
                        caps.push(cap);
                    }
                }
            }
        }
        Flow::Eval { .. } | Flow::SubflowCall { .. } => {}
        Flow::Seq { steps } => steps.iter().for_each(&mut visit),
        Flow::Par { branches, .. } => branches.iter().for_each(&mut visit),
        Flow::Bind { next, .. } => visit(next),
        Flow::Choose { then, else_, .. } => {
            visit(then);
            if let Some(else_) = else_ {
                visit(else_);
            }
        }
        Flow::Retry { body, .. } | Flow::Timeout { body, .. } | Flow::LoopUntil { body, .. } => {
            visit(body)
        }
        Flow::Catch { body, handler, .. } => {
            visit(body);
            visit(handler);
        }
        Flow::Fallback { primary, secondary } => {
            visit(primary);
            visit(secondary);
        }
        Flow::Pipe { source, sink } => {
            visit(source);
            visit(sink);
        }
    }
}

/// Lower a finished host report to the Send-able registry summary (post-hoc events).
fn lower_report(report: HostReport, control: &RunControl) -> RunStatus {
    let mut status = RunStatus::running(String::new());
    match report.execution {
        Ok(execution) => {
            let (events, records, steps, total_ms) = trace_to_status(&execution.trace);
            status.events = events;
            status.records = records;
            status.steps = steps;
            status.total_ms = total_ms;
            match &execution.outcome {
                FlowOutcome::Success(_) => status.state = "completed".into(),
                FlowOutcome::Failure(error) => {
                    status.state = "error".into();
                    status.error = Some(error.to_string());
                    status.error_node = error.node_id.clone();
                }
                FlowOutcome::Cancelled(error) => {
                    status.state = match control.reason() {
                        Some(RunStopReason::Aborted) => "watchdog".into(),
                        _ => "stopped".into(),
                    };
                    status.error = Some(error.to_string());
                    status.error_node = error.node_id.clone();
                }
            }
        }
        Err(error) => {
            if error.is_cancelled() {
                status.state = match control.reason() {
                    Some(RunStopReason::Aborted) => "watchdog".into(),
                    _ => "stopped".into(),
                };
            } else {
                status.state = "error".into();
            }
            status.error = Some(error.to_string());
        }
    }
    status
}

/// Convert a finished trace to .NET-shaped events/records (post-hoc, decision B).
fn trace_to_status(trace: &[TraceEvent]) -> (Vec<Value>, Vec<Value>, usize, u64) {
    let mut events = Vec::new();
    let mut starts: HashMap<u64, (String, u64)> = HashMap::new();
    let mut records: BTreeMap<String, (String, usize, f64, f64)> = BTreeMap::new();
    let mut steps = 0usize;
    let mut total_ms = 0u64;
    for event in trace {
        let node_id = event.node_id.clone().unwrap_or_default();
        match &event.kind {
            TraceKind::NodeStarted => {
                if event.parent_invocation_id.is_none() {
                    steps += 1;
                }
                if let Some(invocation) = event.invocation_id {
                    starts.insert(invocation, (node_id.clone(), event.elapsed_ms));
                }
            }
            TraceKind::NodeSucceeded { output } => {
                let duration = event.elapsed_ms.saturating_sub(
                    event
                        .invocation_id
                        .and_then(|i| starts.get(&i))
                        .map(|(_, start)| *start)
                        .unwrap_or(event.elapsed_ms),
                );
                events.push(json!(format!(
                    "nodeEnd {node_id} {} {duration}ms",
                    type_name(output)
                )));
                let entry = records
                    .entry(node_id.clone())
                    .or_insert_with(|| (type_name(output).to_owned(), 0, 0.0, 0.0));
                entry.1 += 1;
                entry.2 = duration as f64;
                entry.3 += duration as f64;
            }
            TraceKind::NodeFailed { error } => {
                events.push(json!(format!("error {node_id} {}", error.message)));
            }
            TraceKind::NodeCancelled { error } => {
                events.push(json!(format!("error {node_id} {}", error.message)));
            }
            TraceKind::UserLog { message } => {
                events.push(json!(format!("log {message}")));
            }
            TraceKind::RunFinished { .. } => {
                total_ms = event.elapsed_ms;
            }
            _ => {}
        }
        total_ms = total_ms.max(event.elapsed_ms);
    }
    let records = records
        .into_iter()
        .map(|(id, (ty, count, last_ms, total))| {
            json!({
                "id": id,
                "type": ty,
                "count": count,
                "reused": 0,
                "lastMs": last_ms,
                "totalMs": total,
            })
        })
        .collect();
    (events, records, steps, total_ms)
}

fn type_name(ty: &Type) -> &'static str {
    match ty {
        Type::Unit => "unit",
        Type::Bool => "bool",
        Type::Int => "int",
        Type::Float => "float",
        Type::Str => "str",
        Type::Frame => "frame",
        Type::Image => "image",
        Type::SampleId => "sampleId",
        Type::InputReceipt => "inputReceipt",
        Type::AudioWindow => "audioWindow",
        Type::ErrorRecord => "error",
        Type::Option(_) => "option",
        Type::List(_) => "list",
        Type::Tuple(_) => "tuple",
        Type::Record(_) => "record",
        Type::Source(_) => "source",
        Type::Symbol(_) => "symbol",
        Type::FlowRef(_) => "flowRef",
    }
}

// ---- #10 POST /api/flow/stop -----------------------------------------------

pub(crate) async fn flow_stop(State(state): State<FlowState>, bytes: Bytes) -> Response {
    let body = match parse_body(&bytes) {
        Ok(body) => body,
        Err(response) => return response,
    };
    let run_id = get_str(&body, "runId").unwrap_or("");
    let runs = state.inner.runs.lock().await;
    if let Some(entry) = runs.get(run_id) {
        entry.control.request_stop(RunStopReason::UserStop);
    }
    (StatusCode::OK, Json(json!({ "ok": true }))).into_response()
}

// ---- #11 GET /api/flow/status ----------------------------------------------

pub(crate) async fn flow_status(
    State(state): State<FlowState>,
    Query(query): Query<HashMap<String, String>>,
) -> Json<Value> {
    let runs = state.inner.runs.lock().await;
    let selected: Vec<Value> = match query.get("runId") {
        Some(run_id) if !run_id.is_empty() => runs
            .get(run_id)
            .map(|entry| entry.status.lock().unwrap().to_json(run_id))
            .into_iter()
            .collect(),
        _ => runs
            .iter()
            .map(|(run_id, entry)| entry.status.lock().unwrap().to_json(run_id))
            .collect(),
    };
    Json(json!({ "runs": selected }))
}

// ---- #12 POST /api/node/run ------------------------------------------------

pub(crate) async fn node_run(State(state): State<FlowState>, bytes: Bytes) -> Response {
    let body = match parse_body(&bytes) {
        Ok(body) => body,
        Err(response) => return response,
    };

    // Resolve the primitive name + args from {type,params,inputs} or {graph,nodeId}.
    let (name, args_json) = if let Some(graph) = get_str(&body, "graph") {
        let Some(node_id) = get_str(&body, "nodeId") else {
            return node_error("graph 模式需要 nodeId", 0.0);
        };
        let document = match Document::from_json(graph) {
            Ok(document) => document,
            Err(error) => return node_error(&error.to_string(), 0.0),
        };
        match find_primitive(&document, node_id) {
            Some((name, args)) => (name, args),
            None => return node_error(&format!("图中不存在节点: {node_id}"), 0.0),
        }
    } else if let Some(ty) = get_str(&body, "type") {
        let mut merged = serde_json::Map::new();
        if let Some(Value::Object(params)) = body.get("params") {
            merged.extend(params.clone());
        }
        if let Some(Value::Object(inputs)) = body.get("inputs") {
            merged.extend(inputs.clone());
        }
        (ty.to_owned(), Value::Object(merged))
    } else {
        return node_error("需要 type，或 graph + nodeId", 0.0);
    };

    let Some(id) = PrimitiveId::lookup(&name, 1) else {
        return node_error(&format!("未知节点类型: {name}"), 0.0);
    };
    let contract = id.contract();
    if matches!(
        contract.capability,
        Some(Capability::Gamepad | Capability::TextInput)
    ) {
        return node_error(
            &format!("节点类型 {name} 属于 actuation 层（会驱动设备），不支持单节点试跑"),
            0.0,
        );
    }

    let args = json_to_args(&args_json, id);
    let document = single_node_document(&name, args);
    let validated = match document.validate() {
        Ok(validated) => validated,
        Err(error) => return node_error(&error.to_string(), 0.0),
    };
    let host = match build_host(&state, &body, &validated).await {
        Ok(host) => host,
        Err(response) => return response,
    };

    let started = Instant::now();
    let control = RunControl::new();
    let stop_control = control.clone();
    let done = Arc::new(std::sync::atomic::AtomicBool::new(false));
    let watchdog_done = done.clone();
    // Hard-coded 15s trial timeout (`FlowServiceState.cs:394`), not HTTP-adjustable.
    let watchdog = std::thread::spawn(move || {
        let deadline = Instant::now() + Duration::from_secs(15);
        while Instant::now() < deadline {
            if watchdog_done.load(Ordering::SeqCst) {
                return;
            }
            std::thread::sleep(Duration::from_millis(20));
        }
        if !watchdog_done.load(Ordering::SeqCst) {
            stop_control.request_stop(RunStopReason::Aborted);
        }
    });
    let run_control = control.clone();
    let report = tokio::task::spawn_blocking(move || {
        run_document_blocking(
            validated,
            BTreeMap::new(),
            host,
            &run_control,
            ExecutionLimits::default(),
        )
    })
    .await;
    done.store(true, Ordering::SeqCst);
    let _ = watchdog.join();
    let ms = started.elapsed().as_secs_f64() * 1000.0;

    let report = match report {
        Ok(report) => report,
        Err(join) => return node_error(&join.to_string(), ms),
    };
    if control.reason() == Some(RunStopReason::Aborted) {
        return node_error("试跑超时（15 秒）", ms);
    }
    match report.execution {
        Ok(execution) => match execution.outcome {
            FlowOutcome::Success(value) => {
                let outputs = lower_outputs(&value);
                (
                    StatusCode::OK,
                    Json(json!({
                        "ok": true, "ms": ms, "reused": false,
                        "error": Value::Null, "port": Value::Null, "outputs": outputs,
                    })),
                )
                    .into_response()
            }
            FlowOutcome::Failure(error) => node_error(&error.to_string(), ms),
            FlowOutcome::Cancelled(error) => node_error(&error.to_string(), ms),
        },
        Err(error) => node_error(&error.to_string(), ms),
    }
}

fn node_error(message: &str, ms: f64) -> Response {
    (
        StatusCode::BAD_REQUEST,
        Json(json!({
            "ok": false, "ms": ms, "reused": false,
            "error": message, "port": Value::Null, "outputs": {},
        })),
    )
        .into_response()
}

/// Find a primitive node by id in a document, returning its name and literal args.
fn find_primitive(document: &Document, node_id: &str) -> Option<(String, Value)> {
    for definition in document.definitions.values() {
        if let Some(found) = find_in_node(&definition.body, node_id) {
            return Some(found);
        }
    }
    None
}

fn find_in_node(node: &Node, node_id: &str) -> Option<(String, Value)> {
    if node.node_id == node_id {
        if let Flow::Primitive { name, args, .. } = &node.flow {
            let mut map = serde_json::Map::new();
            for arg in args {
                if let Expr::Literal { value } = &arg.expr {
                    map.insert(arg.name.clone(), literal_to_json(value));
                }
            }
            return Some((name.clone(), Value::Object(map)));
        }
    }
    let mut visit = |child: &Node| find_in_node(child, node_id);
    match &node.flow {
        Flow::Seq { steps } => steps.iter().find_map(&mut visit),
        Flow::Par { branches, .. } => branches.iter().find_map(&mut visit),
        Flow::Bind { next, .. } => visit(next),
        Flow::Choose { then, else_, .. } => {
            visit(then).or_else(|| else_.as_deref().and_then(visit))
        }
        Flow::Retry { body, .. } | Flow::Timeout { body, .. } | Flow::LoopUntil { body, .. } => {
            visit(body)
        }
        Flow::Catch { body, handler, .. } => visit(body).or_else(|| visit(handler)),
        Flow::Fallback { primary, secondary } => visit(primary).or_else(|| visit(secondary)),
        Flow::Pipe { source, sink } => visit(source).or_else(|| visit(sink)),
        _ => None,
    }
}

/// Build a single-primitive trial document (`entry` runs one primitive call).
fn single_node_document(name: &str, args: Vec<NamedExpr>) -> Document {
    let body = Node::new(
        "trial",
        Flow::Primitive {
            name: name.to_owned(),
            version: 1,
            args,
        },
    );
    let mut definitions = BTreeMap::new();
    definitions.insert(
        "trial".to_owned(),
        Definition {
            params: BTreeMap::new(),
            output: Type::Unit,
            body,
        },
    );
    Document {
        ir_version: "0.1".to_owned(),
        entry: "trial".to_owned(),
        definitions,
    }
}

/// Convert trial JSON args to IR literal args, injecting the video source for capture.
fn json_to_args(args: &Value, id: PrimitiveId) -> Vec<NamedExpr> {
    let mut named = Vec::new();
    if id == PrimitiveId::Capture {
        named.push(NamedExpr {
            name: "source".into(),
            expr: Expr::Literal {
                value: Literal::Source(SourceRef {
                    kind: SourceKind::Video,
                    binding: "video".into(),
                }),
            },
        });
        named.push(NamedExpr {
            name: "after".into(),
            expr: Expr::None {
                element: Type::SampleId,
            },
        });
        return named;
    }
    if let Value::Object(map) = args {
        for (key, value) in map {
            if let Some(expr) = json_to_expr(value) {
                named.push(NamedExpr {
                    name: key.clone(),
                    expr,
                });
            }
        }
    }
    named
}

fn json_to_expr(value: &Value) -> Option<Expr> {
    match value {
        Value::Bool(b) => Some(Expr::boolean(*b)),
        Value::Number(n) => {
            if let Some(i) = n.as_i64() {
                Some(Expr::int(i))
            } else {
                n.as_f64()
                    .and_then(easycon_sense::ir::Finite::new)
                    .map(|f| Expr::Literal {
                        value: Literal::Float(f),
                    })
            }
        }
        Value::String(s) => Some(Expr::Literal {
            value: Literal::Str(s.clone()),
        }),
        Value::Null => Some(Expr::Literal {
            value: Literal::Unit,
        }),
        _ => None,
    }
}

fn json_to_params(value: Option<&Value>) -> BTreeMap<String, IrValue> {
    let mut params = BTreeMap::new();
    if let Some(Value::Object(map)) = value {
        for (key, value) in map {
            if let Some(ir) = json_to_ir_value(value) {
                params.insert(key.clone(), ir);
            }
        }
    }
    params
}

fn json_to_ir_value(value: &Value) -> Option<IrValue> {
    match value {
        Value::Bool(b) => Some(IrValue::Bool(*b)),
        Value::Number(n) => {
            if let Some(i) = n.as_i64() {
                Some(IrValue::Int(i))
            } else {
                n.as_f64()
                    .and_then(easycon_sense::ir::Finite::new)
                    .map(IrValue::Float)
            }
        }
        Value::String(s) => Some(IrValue::Str(s.clone())),
        Value::Null => Some(IrValue::Unit),
        _ => None,
    }
}

fn literal_to_json(literal: &Literal) -> Value {
    match literal {
        Literal::Unit => Value::Null,
        Literal::Bool(b) => json!(b),
        Literal::Int(i) => json!(i),
        Literal::Float(f) => json!(f.get()),
        Literal::Str(s) => json!(s),
        Literal::Source(s) => json!({"kind": format!("{:?}", s.kind), "binding": s.binding}),
        Literal::Symbol(s) => json!(format!("{s:?}")),
    }
}

/// Lower a trial output value to the .NET `outputs` object (capture → image+frameIndex).
fn lower_outputs(value: &IrValue) -> Value {
    match value {
        IrValue::Frame(frame) => {
            let image = frame_png_base64(&frame.rgb, frame.format.width, frame.format.height);
            json!({ "image": image, "frameIndex": frame.id.sequence })
        }
        IrValue::Record(map) => {
            let mut out = serde_json::Map::new();
            for (key, value) in map {
                out.insert(key.clone(), ir_value_to_json(value));
            }
            Value::Object(out)
        }
        other => json!({ "out": ir_value_to_json(other) }),
    }
}

fn ir_value_to_json(value: &IrValue) -> Value {
    match value {
        IrValue::Unit => Value::Null,
        IrValue::Bool(b) => json!(b),
        IrValue::Int(i) => json!(i),
        IrValue::Float(f) => json!(f.get()),
        IrValue::Str(s) => json!(s),
        IrValue::List { items, .. } => Value::Array(items.iter().map(ir_value_to_json).collect()),
        IrValue::Tuple(items) => Value::Array(items.iter().map(ir_value_to_json).collect()),
        IrValue::Record(map) => {
            let mut out = serde_json::Map::new();
            for (key, value) in map {
                out.insert(key.clone(), ir_value_to_json(value));
            }
            Value::Object(out)
        }
        IrValue::Option { value, .. } => match value {
            Some(inner) => ir_value_to_json(inner),
            None => Value::Null,
        },
        IrValue::Frame(frame) => json!({
            "image": frame_png_base64(&frame.rgb, frame.format.width, frame.format.height),
            "frameIndex": frame.id.sequence,
        }),
        IrValue::SampleId(id) => json!(id.sequence),
        IrValue::InputReceipt(receipt) => json!({
            "session": receipt.session,
            "sequence": receipt.sequence,
            "delivery": format!("{:?}", receipt.delivery),
        }),
        IrValue::ErrorRecord(error) => {
            json!({"kind": format!("{:?}", error.kind), "message": error.message})
        }
        IrValue::Source(s) => json!({"kind": format!("{:?}", s.kind), "binding": s.binding}),
        IrValue::Symbol(s) => json!(format!("{s:?}")),
        IrValue::FlowRef(r) => json!(format!("{r:?}")),
        IrValue::Image(_) => json!({"image": Value::Null}),
        IrValue::AudioWindow(_) => json!({"audio": Value::Null}),
    }
}

/// Encode RGB pixels to a Base64 PNG (the .NET preview output, `ecs_vision.rs:291`).
fn frame_png_base64(rgb: &[u8], width: u32, height: u32) -> Value {
    use base64::Engine;
    let Some(buffer) = image::RgbImage::from_raw(width, height, rgb.to_vec()) else {
        return Value::Null;
    };
    let dynamic = image::DynamicImage::ImageRgb8(buffer);
    let mut cursor = std::io::Cursor::new(Vec::new());
    if dynamic
        .write_to(&mut cursor, image::ImageFormat::Png)
        .is_err()
    {
        return Value::Null;
    }
    json!(base64::engine::general_purpose::STANDARD.encode(cursor.into_inner()))
}

// ---- mock gamepad ----------------------------------------------------------

/// No-op gamepad for `port:"mock"` runs: every write succeeds without hardware.
struct MockPad {
    info: SessionInfo,
    state: Report,
    sequence: u64,
}

impl MockPad {
    fn new() -> Self {
        Self {
            info: SessionInfo {
                port: "mock".into(),
                backend: "mock",
                baud_rate: 0,
                session: 0,
            },
            state: Report::default(),
            sequence: 0,
        }
    }

    fn receipt(&mut self) -> WriteReceipt {
        self.sequence += 1;
        WriteReceipt {
            session: self.info.session,
            sequence: self.sequence,
            delivery: Delivery::Written,
            written_at: Instant::now(),
        }
    }
}

impl Gamepad for MockPad {
    fn info(&self) -> &SessionInfo {
        &self.info
    }
    fn is_connected(&self) -> bool {
        true
    }
    fn state(&self) -> Option<Report> {
        Some(self.state)
    }
    fn apply_report(
        &mut self,
        report: Report,
        _token: &CancellationToken,
    ) -> easycon_device::Result<WriteReceipt> {
        self.state = report;
        Ok(self.receipt())
    }
    fn disconnect(&mut self) -> easycon_device::Result<()> {
        Ok(())
    }
}

// ---- tests -----------------------------------------------------------------

#[cfg(test)]
mod tests {
    use super::*;
    use crate::flow::serve_router;
    use crate::hardware::Hardware;
    use axum::{body::Body, http::Request};
    use std::path::PathBuf;
    use tower::ServiceExt;

    fn app() -> axum::Router {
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
        let bytes = axum::body::to_bytes(response.into_body(), 4 * 1024 * 1024)
            .await
            .unwrap();
        serde_json::from_slice(&bytes).unwrap()
    }

    #[tokio::test]
    async fn nodes_catalog_lists_ir_primitives() {
        let response = app().oneshot(get("/api/nodes")).await.unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        let json = json_of(response).await;
        assert_eq!(json["version"], 1);
        let nodes = json["nodes"].as_array().unwrap();
        assert_eq!(nodes.len(), 18);
        assert!(nodes.iter().any(|n| n["type"] == "capture"));
        assert!(
            nodes
                .iter()
                .any(|n| n["type"] == "pad_press" && n["layer"] == "actuation")
        );
        assert_eq!(json["ocrBackends"], json!(["none", "tesseract", "ppocr"]));
        assert_eq!(json["keys"].as_array().unwrap().len(), 14);
    }

    #[tokio::test]
    async fn flow_run_requires_path_or_json() {
        let response = app().oneshot(post("/api/flow/run", "{}")).await.unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        let json = json_of(response).await;
        assert_eq!(json["error"], "需要 path 或 json 字段");
    }

    #[tokio::test]
    async fn flow_run_missing_file_is_400() {
        let response = app()
            .oneshot(post("/api/flow/run", r#"{"path":"nope.json"}"#))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        let json = json_of(response).await;
        assert!(
            json["error"]
                .as_str()
                .unwrap()
                .starts_with("图文件不存在: ")
        );
    }

    #[tokio::test]
    async fn flow_run_invalid_ir_is_400() {
        let response = app()
            .oneshot(post("/api/flow/run", r#"{"json":"{\"bad\":true}"}"#))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        assert!(json_of(response).await["error"].is_string());
    }

    #[tokio::test]
    async fn flow_stop_unknown_run_is_ok() {
        let response = app()
            .oneshot(post("/api/flow/stop", r#"{"runId":"run-999"}"#))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        assert_eq!(json_of(response).await, json!({"ok": true}));
    }

    #[tokio::test]
    async fn flow_status_empty_lists_nothing() {
        let response = app().oneshot(get("/api/flow/status")).await.unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        assert_eq!(json_of(response).await, json!({"runs": []}));
    }

    #[tokio::test]
    async fn flow_status_unknown_run_is_empty() {
        let response = app()
            .oneshot(get("/api/flow/status?runId=run-999"))
            .await
            .unwrap();
        assert_eq!(json_of(response).await, json!({"runs": []}));
    }

    #[tokio::test]
    async fn node_run_requires_type_or_graph() {
        let response = app().oneshot(post("/api/node/run", "{}")).await.unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        let json = json_of(response).await;
        assert_eq!(json["ok"], false);
        assert_eq!(json["error"], "需要 type，或 graph + nodeId");
    }

    #[tokio::test]
    async fn node_run_rejects_actuation() {
        let response = app()
            .oneshot(post("/api/node/run", r#"{"type":"pad_press"}"#))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::BAD_REQUEST);
        let json = json_of(response).await;
        assert_eq!(json["ok"], false);
        assert!(json["error"].as_str().unwrap().contains("actuation"));
    }

    #[tokio::test]
    async fn node_run_graph_requires_node_id() {
        let response = app()
            .oneshot(post("/api/node/run", r#"{"graph":"{}"}"#))
            .await
            .unwrap();
        let json = json_of(response).await;
        assert_eq!(json["error"], "graph 模式需要 nodeId");
    }

    #[tokio::test]
    async fn sleep_trial_runs_to_completion() {
        // A pure-meta primitive needs no hardware; it must complete and report ok.
        let response = app()
            .oneshot(post(
                "/api/node/run",
                r#"{"type":"sleep","params":{"duration_ms":1}}"#,
            ))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        let json = json_of(response).await;
        assert_eq!(json["ok"], true, "error: {}", json["error"]);
        assert_eq!(json["reused"], false);
    }

    #[tokio::test]
    async fn flow_run_sleep_document_completes() {
        // Build the IR document with the Rust API and serialize it, so the fixture
        // always matches the canonical wire format (decimal Int strings, snake_case).
        let body_node = Node::new(
            "s1",
            Flow::Primitive {
                name: "sleep".into(),
                version: 1,
                args: vec![NamedExpr {
                    name: "duration_ms".into(),
                    expr: Expr::int(1),
                }],
            },
        );
        let mut definitions = BTreeMap::new();
        definitions.insert(
            "main".to_owned(),
            Definition {
                params: BTreeMap::new(),
                output: Type::Unit,
                body: body_node,
            },
        );
        let document = Document {
            ir_version: "0.1".into(),
            entry: "main".into(),
            definitions,
        };
        let body = json!({"json": document.to_json().unwrap()});
        // One shared router/state: the run registry must persist across requests.
        let router = app();
        let response = router
            .clone()
            .oneshot(post("/api/flow/run", &body.to_string()))
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::OK);
        let run_id = json_of(response).await["runId"]
            .as_str()
            .unwrap()
            .to_owned();
        assert!(run_id.starts_with("run-"));

        // Poll until the run finishes (post-hoc events appear at completion).
        let mut final_status = Value::Null;
        for _ in 0..100 {
            let response = router
                .clone()
                .oneshot(get(&format!("/api/flow/status?runId={run_id}")))
                .await
                .unwrap();
            let json = json_of(response).await;
            if let Some(run) = json["runs"].as_array().and_then(|runs| runs.first()) {
                if run["status"] != "running" {
                    final_status = run.clone();
                    break;
                }
            }
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
        assert_eq!(
            final_status["status"], "completed",
            "status: {final_status}"
        );
        assert!(final_status["steps"].as_u64().unwrap() >= 1);
    }
}
