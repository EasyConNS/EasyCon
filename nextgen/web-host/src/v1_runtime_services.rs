// Included by `v1_runtime.rs`; services keep the owner/session core readable.

#[derive(Default)]
struct AudioRuntime {
    session: Option<AudioSession>,
    device_id: Option<String>,
    device_name: Option<String>,
    sample_rate: u32,
    channels: u16,
    level: f64,
    status: Option<String>,
    error: Option<String>,
}

impl AudioRuntime {
    fn state_json(&self) -> Value {
        let connected = self.session.is_some();
        obj([
            ("connected", json!(connected)),
            ("sourceId", json!(self.device_id.clone())),
            ("level", json!(if connected { self.level } else { 0.0 })),
            ("deviceName", json!(self.device_name)),
            (
                "status",
                json!(self.status.clone().unwrap_or_else(|| {
                    if connected {
                        "connected".into()
                    } else {
                        "disconnected".into()
                    }
                })),
            ),
            ("error", json!(self.error)),
        ])
    }

    fn devices_json(&self) -> Value {
        let devices = easycon_sense::audio::devices()
            .map(|devices| {
                devices
                    .into_iter()
                    .map(|device| json!({ "deviceId": device.id, "name": device.name }))
                    .collect::<Vec<_>>()
            })
            .unwrap_or_default();
        json!({ "devices": devices })
    }

    fn connect(&mut self, device_id: &str, sample_rate: Option<u32>) -> Result<(), V1Error> {
        let device_id = device_id.trim();
        if device_id.is_empty() {
            return Err(V1Error::invalid("deviceId 不能为空"));
        }
        if self.session.is_some() {
            if self.device_id.as_deref() == Some(device_id) {
                return Ok(());
            }
            return Err(V1Error::conflict("audio-busy", "另一音频设备已连接")
                .with_details(json!({ "deviceId": self.device_id })));
        }
        let mut config = AudioConfig::default();
        if let Some(rate) = sample_rate {
            let ranges = easycon_sense::audio::formats(device_id)
                .map_err(|error| V1Error::not_connected(error.to_string()))?;
            let range = ranges
                .into_iter()
                .find(|range| range.min_sample_rate <= rate && rate <= range.max_sample_rate)
                .ok_or_else(|| V1Error::invalid(format!("音频设备不支持采样率 {rate}")))?;
            config.format = Some(easycon_sense::audio::AudioFormat {
                sample_rate: rate,
                channels: range.channels,
                sample_format: range.sample_format,
            });
        }
        let session = AudioSession::open(device_id, config, CaptureClock::default())
            .map_err(|error| V1Error::not_connected(format!("音频设备连接失败: {error}")))?;
        let format = session.format().clone();
        self.device_name = easycon_sense::audio::devices()
            .ok()
            .and_then(|devices| devices.into_iter().find(|device| device.id == device_id))
            .map(|device| device.name);
        self.device_id = Some(device_id.to_owned());
        self.sample_rate = format.sample_rate;
        self.channels = format.channels;
        self.level = 0.0;
        self.error = None;
        self.status = Some("connected".into());
        self.session = Some(session);
        Ok(())
    }

    fn disconnect(&mut self) -> Result<(), V1Error> {
        if let Some(mut session) = self.session.take() {
            let _ = session.stop();
        }
        self.device_id = None;
        self.device_name = None;
        self.level = 0.0;
        self.status = Some("disconnected".into());
        self.error = None;
        Ok(())
    }

    fn subscribe(&self) -> Result<(AudioReader, u32, u16), V1Error> {
        let session = self
            .session
            .as_ref()
            .ok_or_else(|| V1Error::conflict("audio-not-found", "音频设备未连接"))?;
        let reader = session
            .subscribe()
            .map_err(|error| V1Error::internal(error.to_string()))?;
        Ok((reader, self.sample_rate, self.channels))
    }

    fn recognize(&self, _app_dir: &Path, request: AudioRecognizeRequest) -> Result<Value, V1Error> {
        if self.session.is_none() {
            return Err(V1Error::conflict("audio-not-found", "音频设备未连接"));
        }
        let _ = request;
        Err(V1Error::capability_missing(
            "Rust 服务端尚未实现音频模板匹配",
        ))
    }

    fn labels_json(&self, app_dir: &Path) -> Value {
        let mut seen = std::collections::BTreeMap::new();
        let mut roots = vec![app_dir.to_path_buf()];
        if let Ok(current) = std::env::current_dir() {
            roots.push(current);
        }
        for root in roots {
            let directory = root.join("audiolabel");
            let Ok(entries) = std::fs::read_dir(directory) else {
                continue;
            };
            for entry in entries.flatten() {
                let path = entry.path();
                if !path.is_dir()
                    || path.extension().and_then(|value| value.to_str()) != Some("audiolabel")
                {
                    continue;
                }
                let metadata = path.join("label.json");
                let Ok(text) = std::fs::read_to_string(&metadata) else {
                    continue;
                };
                let Ok(value) = serde_json::from_str::<Value>(&text) else {
                    continue;
                };
                let name = value
                    .get("metadata")
                    .and_then(|metadata| metadata.get("name"))
                    .and_then(Value::as_str)
                    .or_else(|| value.get("name").and_then(Value::as_str))
                    .unwrap_or_default()
                    .to_owned();
                if name.trim().is_empty() || seen.contains_key(&name) {
                    continue;
                }
                let absolute = std::fs::canonicalize(&metadata).unwrap_or(metadata);
                seen.insert(
                    name.clone(),
                    json!({ "name": name, "metadataPath": absolute.to_string_lossy() }),
                );
            }
        }
        json!({ "labels": seen.into_values().collect::<Vec<_>>() })
    }
}

#[derive(Default)]
struct AlertsRuntime {
    config: Option<Value>,
    streams: HashMap<OwnerId, String>,
    stream_channels: HashMap<String, tokio::sync::broadcast::Sender<Value>>,
    bind_operations: HashMap<String, Value>,
}

impl AlertsRuntime {
    fn default_config() -> Value {
        json!({
            "schema_version": 1,
            "timeout": 10,
            "alerts": [],
        })
    }

    fn load(&mut self, app_dir: &Path) {
        if self.config.is_some() {
            return;
        }
        let path = app_dir.join("alert.json");
        self.config = std::fs::read_to_string(path)
            .ok()
            .and_then(|text| serde_json::from_str::<Value>(&text).ok());
    }

    fn config_json(&mut self) -> Value {
        let mut config = self.config.clone().unwrap_or_else(Self::default_config);
        sanitize_alert_config(&mut config);
        config
    }

    fn save(&mut self, app_dir: &Path, value: Value) -> Result<Value, V1Error> {
        let Some(object) = value.as_object() else {
            return Err(V1Error::invalid("请求体必须是 JSON 对象"));
        };
        let alerts = object
            .get("alerts")
            .and_then(Value::as_array)
            .cloned()
            .unwrap_or_default();
        for alert in &alerts {
            if !alert.is_object() {
                return Err(V1Error::invalid("alerts 项必须是对象"));
            }
        }
        let mut config = value;
        if let Some(map) = config.as_object_mut() {
            map.remove("load_error");
            map.entry("schema_version").or_insert(json!(1));
            map.entry("timeout").or_insert(json!(10));
            map.entry("alerts").or_insert(json!(alerts));
        }
        let _ = std::fs::create_dir_all(app_dir);
        let path = app_dir.join("alert.json");
        if let Ok(text) = serde_json::to_string_pretty(&config) {
            let temp = app_dir.join("alert.json.tmp");
            if std::fs::write(&temp, text).is_ok() {
                let _ = std::fs::rename(temp, path);
            }
        }
        self.config = Some(config);
        Ok(self.config_json())
    }

    fn test(&mut self, app_dir: &Path, request: AlertTestRequest) -> Value {
        self.load(app_dir);
        let config = self.config.clone().unwrap_or_else(Self::default_config);
        let alerts = config
            .get("alerts")
            .and_then(Value::as_array)
            .cloned()
            .unwrap_or_default();
        let message = request
            .message
            .filter(|value| !value.trim().is_empty())
            .unwrap_or_else(|| "EasyCon 告警测试".into());
        let mut results = Vec::new();
        for alert in alerts {
            let Some(alert) = alert.as_object() else {
                continue;
            };
            if request.channel_config.is_some() {
                // A draft channel is tested instead of persisted channels.
                continue;
            }
            let id = alert.get("id").and_then(Value::as_str).unwrap_or_default();
            if let Some(channel) = request.channel.as_deref()
                && !id.eq_ignore_ascii_case(channel)
            {
                continue;
            }
            if !alert
                .get("enable")
                .and_then(Value::as_bool)
                .unwrap_or(false)
            {
                continue;
            }
            results.push(json!({
                "channel": id,
                "name": alert.get("name").and_then(Value::as_str).unwrap_or(id),
                "provider": alert.get("provider").and_then(Value::as_str).unwrap_or("webhook"),
                "ok": false,
                "message": "告警发送尚未实现",
                "detail": "Rust 服务端暂未实现 webhook / QQ 发送能力",
            }));
        }
        if let Some(draft) = &request.channel_config
            && let Some(alert) = draft.as_object()
        {
            let id = alert.get("id").and_then(Value::as_str).unwrap_or("draft");
            results.push(json!({
                "channel": id,
                "name": alert.get("name").and_then(Value::as_str).unwrap_or(id),
                "provider": alert.get("provider").and_then(Value::as_str).unwrap_or("webhook"),
                "ok": false,
                "message": "告警发送尚未实现",
                "detail": "Rust 服务端暂未实现 webhook / QQ 发送能力",
            }));
        }
        json!({
            "kind": "test",
            "message": message,
            "ok": false,
            "results": results,
            "detail": if results.is_empty() { "没有已启用的告警通道" } else { "Rust 服务端尚未实现告警发送" },
        })
    }

    fn qq_verify(&self, _request: AlertQqVerifyRequest) -> Value {
        json!({ "verified": false })
    }

    fn qq_bind(&mut self, owner: &OwnerId, request: AlertQqBindRequest) -> Value {
        let operation_id = crate::lease::new_server_id();
        let value = json!({
            "operationId": operation_id,
            "targetKind": request.target_kind,
            "state": "failed",
            "code": "unsupported",
            "seconds": 0,
            "message": "Rust 服务端尚未实现 QQ 绑定",
            "error": "Rust 服务端尚未实现 QQ 绑定",
            "ownerId": owner,
        });
        self.bind_operations.insert(operation_id, value.clone());
        value
    }

    fn qq_bind_status(&self, owner: &OwnerId, operation_id: &str) -> Result<Value, V1Error> {
        self.bind_operations
            .get(operation_id)
            .filter(|value| value.get("ownerId").and_then(Value::as_str) == Some(owner.as_str()))
            .cloned()
            .ok_or_else(|| V1Error::not_found("invalid-request", "找不到 QQ 绑定操作"))
    }

    fn qq_bind_status_any(&self, operation_id: &str) -> Result<Value, V1Error> {
        self.bind_operations
            .get(operation_id)
            .cloned()
            .ok_or_else(|| V1Error::not_found("invalid-request", "找不到 QQ 绑定操作"))
    }

    fn cancel_qq_bind_any(&mut self, operation_id: &str) -> Result<Value, V1Error> {
        let Some(value) = self.bind_operations.get_mut(operation_id) else {
            return Err(V1Error::not_found("invalid-request", "找不到 QQ 绑定操作"));
        };
        if value.get("state").and_then(Value::as_str) == Some("running") {
            value["state"] = json!("cancelled");
        }
        Ok(json!({ "ok": true }))
    }

    fn cancel_qq_bind(&mut self, owner: &OwnerId, operation_id: &str) -> Result<Value, V1Error> {
        let Some(value) = self.bind_operations.get_mut(operation_id) else {
            return Err(V1Error::not_found("invalid-request", "找不到 QQ 绑定操作"));
        };
        if value.get("ownerId").and_then(Value::as_str) != Some(owner.as_str()) {
            return Err(V1Error::not_found("invalid-request", "找不到 QQ 绑定操作"));
        }
        if value.get("state").and_then(Value::as_str) == Some("running") {
            value["state"] = json!("cancelled");
        }
        Ok(json!({ "ok": true }))
    }

    fn remove_stream_for_owner(&mut self, owner: &OwnerId) {
        if let Some(stream) = self.streams.remove(owner) {
            self.stream_channels.remove(&stream);
        }
    }
}

fn sanitize_alert_config(config: &mut Value) {
    let Some(alerts) = config.get_mut("alerts").and_then(Value::as_array_mut) else {
        return;
    };
    for alert in alerts {
        let Some(alert) = alert.as_object_mut() else {
            continue;
        };
        alert.remove("token");
        if let Some(qq) = alert.get_mut("qq").and_then(Value::as_object_mut) {
            let has_secret = qq
                .get("secret")
                .and_then(Value::as_str)
                .is_some_and(|value| !value.is_empty())
                || qq
                    .get("protected_secret")
                    .and_then(Value::as_str)
                    .is_some_and(|value| !value.is_empty());
            qq.remove("secret");
            qq.insert("hasSecret".into(), json!(has_secret));
        }
    }
}

// Pad mutations are kept here so the REST and WebSocket paths share one implementation.

impl OwnerScope {
    pub fn ensure_pad_session(&self, source_id: Option<String>) -> Value {
        let mut pad = lock(&self.pad);
        if pad.session_id.is_none() {
            pad.session_id = Some(crate::lease::new_server_id());
        }
        if source_id.is_some() {
            pad.source_id = source_id;
        }
        json!({
            "sessionId": pad.session_id.clone().unwrap_or_default(),
            "wsUrl": "/api/v1/pad/current/ws",
        })
    }

    pub fn has_pad_session(&self) -> bool {
        lock(&self.pad).session_id.is_some()
    }

    pub fn remove_pad_session(&self) -> Value {
        let mut pad = lock(&self.pad);
        pad.session_id = None;
        pad.clients = 0;
        pad.report = Report::default();
        pad.left_directions = 0;
        pad.right_directions = 0;
        json!({ "ok": true })
    }

    pub fn attach_pad_client(&self) -> Result<String, V1Error> {
        let mut pad = lock(&self.pad);
        let Some(session_id) = pad.session_id.clone() else {
            return Err(V1Error::conflict(
                "session-not-found",
                "当前 owner 没有 pad 会话",
            ));
        };
        if pad.clients > 0 {
            return Err(V1Error::conflict(
                "device-busy",
                "该 pad 会话已有客户端连接",
            ));
        }
        pad.clients += 1;
        Ok(session_id)
    }

    pub fn detach_pad_client(&self) {
        let mut pad = lock(&self.pad);
        pad.clients = pad.clients.saturating_sub(1);
    }

    pub fn pad_mut<R>(&self, action: impl FnOnce(&mut PadSlot) -> R) -> R {
        action(&mut lock(&self.pad))
    }

    pub fn pad_report(&self) -> Report {
        lock(&self.pad).report
    }

    pub fn apply_pad_report(&self, report: Report) -> Result<(), V1Error> {
        report
            .validate()
            .map_err(|error| V1Error::invalid(error.to_string()))?;
        let mut pad = lock(&self.pad);
        pad.report = report;
        drop(pad);
        let mut mcu = lock(&self.mcu);
        if let Some(gamepad) = mcu.gamepad.as_mut() {
            gamepad
                .apply_report(report, &CancellationToken::new())
                .map_err(|error| V1Error::internal(error.to_string()))?;
        }
        Ok(())
    }

    pub fn mcu_is_mock_or_connected(&self) -> (bool, bool) {
        let mcu = lock(&self.mcu);
        (mcu.connected(), mcu.mock)
    }

    pub fn execute_pad_command(&self, request: DeviceCommandRequest) -> Result<Value, V1Error> {
        let op = request.op.trim();
        let (connected, mock) = self.mcu_is_mock_or_connected();
        if !connected {
            return Ok(json!({ "ok": true }));
        }
        if mock {
            return Ok(json!({ "ok": true }));
        }
        match op {
            "reset" => {
                self.apply_pad_report(Report::default())?;
                Ok(json!({ "ok": true }))
            }
            "key" => {
                let code = request
                    .index
                    .or_else(|| request.value)
                    .or_else(|| request.key.as_deref().and_then(|value| value.parse().ok()))
                    .unwrap_or(-1);
                let down = request
                    .mode
                    .as_deref()
                    .map(|mode| matches!(mode, "down" | "1" | "true"))
                    .unwrap_or(false);
                if let Some(button) = u32::try_from(code).ok().and_then(button_from_code) {
                    let mut report = self.pad_report();
                    if down {
                        report.buttons |= button.mask();
                    } else {
                        report.buttons &= !button.mask();
                    }
                    self.apply_pad_report(report)?;
                }
                Ok(json!({ "ok": true }))
            }
            "input-begin" | "input-end" | "record" | "remote-start" | "remote-stop"
            | "clear-flash" | "flash" => Ok(json!({ "ok": true })),
            _ => Err(V1Error::invalid(format!("不支持的手柄命令: {op}"))),
        }
    }
}

impl OwnerScope {
    pub(crate) fn apply_pad_frame(&self, frame: &Value) -> Result<Option<Value>, V1Error> {
        let kind = frame
            .get("type")
            .and_then(Value::as_str)
            .unwrap_or_default();
        match kind {
            "keepalive" => Ok(None),
            "key" => {
                let Some(code) = frame.get("keyCode").and_then(Value::as_u64) else {
                    return Err(V1Error::invalid("key 帧需要 keyCode"));
                };
                let Some(down) = frame.get("down").and_then(Value::as_bool) else {
                    return Err(V1Error::invalid("key 帧需要 down"));
                };
                let mut report = self.pad_report();
                if code == 32 || code == 33 {
                    if down {
                        if code == 32 {
                            report.left = Stick::default();
                        } else {
                            report.right = Stick::default();
                        }
                    }
                } else if (code & 0x10) != 0 && code < 32 {
                    if down {
                        let hat_code = (code & 0x0f) as u8;
                        if hat_code > 8 {
                            return Err(V1Error::invalid(format!("无效 HAT 值: {hat_code}")));
                        }
                        report.hat = hat_from_code(u32::from(hat_code));
                    }
                } else if let Some(button) = u32::try_from(code).ok().and_then(button_from_code) {
                    if down {
                        report.buttons |= button.mask();
                    } else {
                        report.buttons &= !button.mask();
                    }
                } else {
                    return Err(V1Error::invalid(format!("无效按键码: {code}")));
                }
                self.apply_pad_report(report)?;
                Ok(None)
            }
            "hat" => {
                let down = frame.get("down").and_then(Value::as_bool).unwrap_or(false);
                let direction = frame.get("direction").and_then(Value::as_str).unwrap_or("");
                let mut report = self.pad_report();
                if down {
                    report.hat = direction_to_hat(direction)
                        .ok_or_else(|| V1Error::invalid(format!("未知方向: {direction}")))?;
                } else if report.hat == direction_to_hat(direction).unwrap_or(Hat::Center) {
                    report.hat = Hat::Center;
                }
                self.apply_pad_report(report)?;
                Ok(None)
            }
            "direction" => {
                let side = frame.get("side").and_then(Value::as_str).unwrap_or("");
                let down = frame.get("down").and_then(Value::as_bool).unwrap_or(false);
                let direction = frame.get("direction").and_then(Value::as_str).unwrap_or("");
                let bits = direction_bits(direction)
                    .ok_or_else(|| V1Error::invalid(format!("未知方向: {direction}")))?;
                let mut pad = lock(&self.pad);
                let mask = if side.eq_ignore_ascii_case("left") {
                    &mut pad.left_directions
                } else if side.eq_ignore_ascii_case("right") {
                    &mut pad.right_directions
                } else {
                    return Err(V1Error::invalid("direction 帧需要 side=left|right"));
                };
                if down {
                    *mask |= bits;
                } else {
                    *mask &= !bits;
                }
                let effect = *mask;
                if side.eq_ignore_ascii_case("left") {
                    pad.report.left = direction_stick(effect);
                } else {
                    pad.report.right = direction_stick(effect);
                }
                let report = pad.report;
                drop(pad);
                self.apply_pad_report(report)?;
                Ok(None)
            }
            "report" => {
                let Some(report) = frame.get("report") else {
                    return Err(V1Error::invalid("report 帧需要 report"));
                };
                let buttons = report.get("button").and_then(Value::as_i64).unwrap_or(0);
                let hat = report.get("hat").and_then(Value::as_i64).unwrap_or(8);
                let lx = report.get("lx").and_then(Value::as_i64).unwrap_or(128);
                let ly = report.get("ly").and_then(Value::as_i64).unwrap_or(128);
                let rx = report.get("rx").and_then(Value::as_i64).unwrap_or(128);
                let ry = report.get("ry").and_then(Value::as_i64).unwrap_or(128);
                let report = Report {
                    buttons: u16::try_from(buttons)
                        .map_err(|_| V1Error::invalid("button 超出范围"))?,
                    hat: hat_from_code(u32::try_from(hat).unwrap_or(8)),
                    left: Stick {
                        x: u8::try_from(lx).map_err(|_| V1Error::invalid("lx 超出范围"))?,
                        y: u8::try_from(ly).map_err(|_| V1Error::invalid("ly 超出范围"))?,
                    },
                    right: Stick {
                        x: u8::try_from(rx).map_err(|_| V1Error::invalid("rx 超出范围"))?,
                        y: u8::try_from(ry).map_err(|_| V1Error::invalid("ry 超出范围"))?,
                    },
                };
                self.apply_pad_report(report)?;
                Ok(None)
            }
            "reset" => {
                self.apply_pad_report(Report::default())?;
                Ok(None)
            }
            "cmd" | "input-begin" | "input-end" => {
                let op = frame
                    .get("cmd")
                    .and_then(Value::as_str)
                    .or_else(|| (kind != "cmd").then_some(kind))
                    .unwrap_or_default();
                let request = DeviceCommandRequest {
                    op: op.to_owned(),
                    session_id: frame
                        .get("sessionId")
                        .and_then(Value::as_str)
                        .map(str::to_owned),
                    key: frame.get("key").and_then(Value::as_str).map(str::to_owned),
                    duration: frame.get("duration").and_then(Value::as_i64),
                    x: frame.get("x").and_then(Value::as_i64),
                    y: frame.get("y").and_then(Value::as_i64),
                    ..DeviceCommandRequest::default()
                };
                let result = self.execute_pad_command(request)?;
                Ok(Some(json!({
                    "type": "cmd",
                    "cmd": op,
                    "ok": result.get("ok").and_then(Value::as_bool).unwrap_or(true),
                    "sessionId": frame.get("sessionId").and_then(Value::as_str),
                })))
            }
            other => Err(V1Error::invalid(format!("未知的 pad 帧类型: {other}"))),
        }
    }
}

fn direction_to_hat(direction: &str) -> Option<Hat> {
    Some(match direction.to_ascii_lowercase().as_str() {
        "up" => Hat::Up,
        "upright" | "up-right" | "up_right" => Hat::UpRight,
        "right" => Hat::Right,
        "downright" | "down-right" | "down_right" => Hat::DownRight,
        "down" => Hat::Down,
        "downleft" | "down-left" | "down_left" => Hat::DownLeft,
        "left" => Hat::Left,
        "upleft" | "up-left" | "up_left" => Hat::UpLeft,
        "center" | "none" => Hat::Center,
        _ => return None,
    })
}

fn direction_bits(direction: &str) -> Option<u8> {
    Some(match direction.to_ascii_lowercase().as_str() {
        "up" => 1,
        "down" => 2,
        "left" => 4,
        "right" => 8,
        _ => return None,
    })
}

fn direction_stick(bits: u8) -> Stick {
    let mut x = 128i16;
    let mut y = 128i16;
    if bits & 8 != 0 {
        x = 255;
    } else if bits & 4 != 0 {
        x = 0;
    }
    if bits & 2 != 0 {
        y = 255;
    } else if bits & 1 != 0 {
        y = 0;
    }
    Stick {
        x: x as u8,
        y: y as u8,
    }
}
