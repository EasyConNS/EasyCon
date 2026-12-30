//! WebRTC preview (decision H1): str0m 0.26 (sans-IO) + openh264 0.9 (H264).
//!
//! Signaling: `POST /api/webrtc/offer` with a raw SDP offer body → raw SDP answer
//! (vanilla ICE, no trickle). Media: latest scaled RGB8 frame from
//! `hardware.preview_rgb` → I420 → H264 Annex-B → str0m RTP (str0m does the
//! FU-A/STAP-A packetization). One `Rtc` + one `Encoder` + one loopback UDP
//! socket per viewer; the session task ends on ICE disconnect, `Event::Closed`,
//! hardware stop, or a connect deadline. MJPEG (`/api/video/stream`) stays as
//! the fallback and is untouched.
//!
//! Player: `GET /api/webrtc/player` (HTML) + `GET /api/webrtc/player.js`
//! (same-origin script so the `local_only` CSP `default-src 'self'` allows it;
//! an inline `<script>` would be blocked). All routes sit inside `router()` and
//! inherit the loopback `local_only` middleware.
//!
//! Crypto: with `str0m` `default-features = false, features = ["rust-crypto"]`,
//! `Rtc::builder().build(..)` auto-falls back to `crypto::from_feature_flags()`
//! when no process default is installed (str0m `src/lib.rs` `new_from_config`),
//! so no manual `install_process_default()` is required here. DTLS/SRTP are
//! handled inside str0m (dimpl + rust-crypto backend).

use std::sync::Arc;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::{Duration, Instant};

use axum::body::Bytes;
use axum::extract::State;
use axum::http::{StatusCode, header};
use axum::response::{Html, IntoResponse, Response};
use tokio::net::UdpSocket;
use tokio::sync::watch;
use tokio_util::sync::CancellationToken;

use openh264::encoder::{
    BitRate, Encoder, EncoderConfig, FrameRate, IntraFramePeriod, RateControlMode, UsageType,
};
use openh264::formats::{RgbSliceU8, YUVBuffer};
use openh264::{OpenH264API, Timestamp};
use str0m::change::SdpOffer;
use str0m::format::Codec;
use str0m::media::{MediaKind, MediaTime, Mid, Pt};
use str0m::net::{Protocol, Receive};
use str0m::{Candidate, Event, Input, Output, Rtc};

use crate::hardware::RgbPreview;
use crate::{ApiError, AppState, invalid};

/// H264 RTP clock is 90 kHz; at 24 fps each frame advances 3750 ticks.
const RTP_TICKS_PER_FRAME: u64 = 90_000 / 24;
const ENCODE_BITRATE_BPS: u32 = 2_500_000;
/// IDR every 48 frames = 2 s at 24 fps (viewers also get PLI-driven IDRs).
const GOP_FRAMES: u32 = 48;
const CONNECT_DEADLINE: Duration = Duration::from_secs(20);
/// str0m `DATAGRAM_MAX_PACKET_SIZE` is 2000; larger receives are truncated.
const UDP_BUF: usize = 2000;

static VIEWERS: AtomicUsize = AtomicUsize::new(0);

/// Live WebRTC session count (diagnostics; MJPEG fallback is unaffected).
#[allow(dead_code)] // reserved for /api/state or CLI diagnostics wiring
pub(crate) fn viewer_count() -> usize {
    VIEWERS.load(Ordering::Relaxed)
}

struct ViewerGuard;
impl ViewerGuard {
    fn new() -> Self {
        VIEWERS.fetch_add(1, Ordering::Relaxed);
        Self
    }
}
impl Drop for ViewerGuard {
    fn drop(&mut self) {
        VIEWERS.fetch_sub(1, Ordering::Relaxed);
    }
}

/// `POST /api/webrtc/offer` — body is the browser's SDP offer (raw text).
/// Returns the SDP answer (raw text, `application/sdp`). Spawns one session
/// task owning the UDP socket, the `Rtc`, and the H264 encoder.
pub(crate) async fn offer(
    State(state): State<AppState>,
    body: Bytes,
) -> Result<Response, ApiError> {
    let sdp =
        String::from_utf8(body.to_vec()).map_err(|_| invalid("offer 必须是 UTF-8 SDP 文本"))?;
    let answer_sdp = negotiate(&state.hardware, &sdp)
        .await
        .map_err(|(code, msg)| ApiError(code, msg))?;
    Ok(([(header::CONTENT_TYPE, "application/sdp")], answer_sdp).into_response())
}

/// Hardware-generic SDP negotiation shared by the browser host (`router`) and
/// the .NET-shaped `serve` host (`flow::serve_router`). Returns the answer SDP
/// or a `(status, message)` error. Spawns one session task per viewer.
pub(crate) async fn negotiate(
    hardware: &crate::hardware::Hardware,
    sdp: &str,
) -> Result<String, (StatusCode, String)> {
    let offer =
        SdpOffer::from_sdp_string(sdp).map_err(|e| (StatusCode::BAD_REQUEST, e.to_string()))?;

    let socket = UdpSocket::bind("127.0.0.1:0")
        .await
        .map_err(|e| (StatusCode::INTERNAL_SERVER_ERROR, format!("绑定 UDP: {e}")))?;
    let addr = socket
        .local_addr()
        .map_err(|e| (StatusCode::INTERNAL_SERVER_ERROR, format!("UDP addr: {e}")))?;

    // ICE-lite: server only answers STUN checks; the browser is controlling.
    let mut rtc = Rtc::builder().set_ice_lite(true).build(Instant::now());
    let candidate = Candidate::host(addr, "udp")
        .map_err(|e| (StatusCode::BAD_REQUEST, format!("host candidate: {e:?}")))?;
    // Add BEFORE accept_offer so the host candidate lands in the answer SDP.
    rtc.add_local_candidate(candidate);

    let answer = rtc
        .sdp_api()
        .accept_offer(offer)
        .map_err(|e| (StatusCode::BAD_REQUEST, e.to_string()))?;
    let answer_sdp = answer.to_sdp_string();

    // Holding a watch receiver keeps `video_monitor` producing RGB frames
    // (it only scales/encodes while `receiver_count() > 0`).
    let frames = hardware.preview_rgb.subscribe();
    let stop = hardware.stop.child_token();
    tokio::spawn(session(socket, rtc, frames, stop));

    Ok(answer_sdp)
}

/// Per-viewer state carried through the sans-IO drive loop.
struct Session {
    mid: Option<Mid>,
    pt: Option<Pt>,
    encoder: Option<Encoder>,
    yuv: Option<YUVBuffer>,
    dims: (usize, usize),
    last_id: String,
    rtp_ticks: u64,
    connected: bool,
    started: Instant,
}

/// One task per viewer: UDP I/O + str0m timers + frame encoding share a single
/// `select!` loop so every `Rtc` mutation happens on this task only.
async fn session(
    socket: UdpSocket,
    mut rtc: Rtc,
    mut frames: watch::Receiver<Option<RgbPreview>>,
    stop: CancellationToken,
) {
    let _guard = ViewerGuard::new();
    let Ok(local_addr) = socket.local_addr() else {
        return;
    };
    let mut buf = vec![0u8; UDP_BUF];
    let mut st = Session {
        mid: None,
        pt: None,
        encoder: None,
        yuv: None,
        dims: (0, 0),
        last_id: String::new(),
        rtp_ticks: 0,
        connected: false,
        started: Instant::now(),
    };
    let connect_deadline = Instant::now() + CONNECT_DEADLINE;
    let mut next_timeout = Instant::now();

    loop {
        if !rtc.is_alive() {
            break;
        }
        if !st.connected && Instant::now() >= connect_deadline {
            break;
        }

        let wake = if st.connected {
            next_timeout
        } else {
            next_timeout.min(connect_deadline)
        };
        tokio::select! {
            recv = socket.recv_from(&mut buf) => {
                let Ok((n, source)) = recv else { break };
                let Ok(receive) = Receive::new(Protocol::Udp, source, local_addr, &buf[..n]) else {
                    continue; // not STUN/DTLS/RTP/RTCP — ignore
                };
                if rtc.handle_input(Input::Receive(Instant::now(), receive)).is_err() {
                    rtc.disconnect();
                }
            }
            _ = tokio::time::sleep_until(tokio::time::Instant::from_std(wake)) => {
                if rtc.handle_input(Input::Timeout(Instant::now())).is_err() {
                    rtc.disconnect();
                }
            }
            changed = frames.changed() => {
                if changed.is_err() {
                    break; // hardware dropped the preview sender
                }
                encode_latest(&mut rtc, &mut frames, &mut st);
            }
            _ = stop.cancelled() => break,
        }

        // sans-IO invariant: after exactly one mutation, drain poll_output()
        // until Output::Timeout, sending every Transmit on the way.
        next_timeout = drain(&mut rtc, &socket, &mut st).await;
    }

    // Teardown: RTCP BYE + DTLS close_notify, then drop socket/encoder.
    let _ = rtc.close();
    let _ = drain(&mut rtc, &socket, &mut st).await;
}

/// Drain `poll_output()` until `Output::Timeout`; returns the next deadline.
async fn drain(rtc: &mut Rtc, socket: &UdpSocket, st: &mut Session) -> Instant {
    let mut timeout = Instant::now() + Duration::from_millis(50);
    loop {
        match rtc.poll_output() {
            Ok(Output::Timeout(t)) => {
                timeout = t;
                break;
            }
            Ok(Output::Transmit(t)) => {
                let _ = socket.send_to(&t.contents, t.destination).await;
            }
            Ok(Output::Event(event)) => handle_event(rtc, event, st),
            Err(_) => {
                rtc.disconnect();
                break;
            }
        }
    }
    timeout
}

fn handle_event(rtc: &mut Rtc, event: Event, st: &mut Session) {
    match event {
        Event::MediaAdded(added) if added.kind == MediaKind::Video => {
            st.mid = Some(added.mid);
            // Negotiated H264 payload type from the answer (offer ∩ codec config).
            st.pt = rtc.writer(added.mid).and_then(|w| {
                w.payload_params()
                    .find(|p| p.spec().codec == Codec::H264)
                    .map(|p| p.pt())
            });
        }
        Event::IceConnectionStateChange(
            str0m::IceConnectionState::Connected | str0m::IceConnectionState::Completed,
        ) => {
            st.connected = true;
        }
        Event::IceConnectionStateChange(str0m::IceConnectionState::Disconnected) => {
            rtc.disconnect();
        }
        Event::KeyframeRequest(_) => {
            if let Some(encoder) = st.encoder.as_mut() {
                encoder.force_intra_frame();
            }
        }
        Event::Closed => rtc.disconnect(),
        _ => {}
    }
}

/// Encode the newest preview frame (if unseen) and push it as one RTP sample.
/// Runs inline on the session task: 640×360@24fps costs a few ms per frame.
/// `Encoder` is `Send + Sync`, so a dedicated `spawn_blocking` pipeline is a
/// drop-in optimization later if profiling ever demands it.
fn encode_latest(
    rtc: &mut Rtc,
    frames: &mut watch::Receiver<Option<RgbPreview>>,
    st: &mut Session,
) {
    if !st.connected {
        return; // str0m drops media written before ICE Connected anyway
    }
    let (Some(mid), Some(pt)) = (st.mid, st.pt) else {
        return;
    };
    let preview = frames.borrow_and_update().clone();
    let Some(preview) = preview else {
        return;
    };
    if preview.id == st.last_id {
        return;
    }

    // I420 needs even dimensions; the shared preview is ≤640×360 and may be odd.
    let w = (preview.width & !1) as usize;
    let h = (preview.height & !1) as usize;
    if w == 0 || h == 0 {
        return;
    }
    let rgb: Arc<[u8]> = if w as u32 == preview.width && h as u32 == preview.height {
        preview.rgb.clone()
    } else {
        let Some(img) =
            image::RgbImage::from_raw(preview.width, preview.height, preview.rgb.to_vec())
        else {
            return;
        };
        image::imageops::thumbnail(&img, w as u32, h as u32)
            .into_vec()
            .into()
    };

    if st.encoder.is_none() || st.dims != (w, h) {
        let config = EncoderConfig::new()
            .usage_type(UsageType::ScreenContentRealTime)
            .rate_control_mode(RateControlMode::Bitrate)
            .bitrate(BitRate::from_bps(ENCODE_BITRATE_BPS))
            .max_frame_rate(FrameRate::from_hz(24.0))
            .intra_frame_period(IntraFramePeriod::from_num_frames(GOP_FRAMES))
            .num_threads(1);
        let Ok(encoder) = Encoder::with_api_config(OpenH264API::from_source(), config) else {
            return;
        };
        st.encoder = Some(encoder);
        st.yuv = Some(YUVBuffer::new(w, h));
        st.dims = (w, h);
        // A resolution change re-inits openh264 and forces an IDR automatically.
    }

    let yuv = st.yuv.as_mut().expect("yuv allocated with encoder");
    yuv.read_rgb8(RgbSliceU8::new(&rgb, (w, h)));
    let timestamp = Timestamp::from_millis(st.started.elapsed().as_millis() as u64);
    let encoder = st.encoder.as_mut().expect("encoder allocated");
    let Ok(bitstream) = encoder.encode_at(yuv, timestamp) else {
        return;
    };
    // Annex-B (start codes included); str0m splits NALs into FU-A/STAP-A and
    // caches SPS/PPS to prepend to every IDR.
    let annexb = bitstream.to_vec();
    st.last_id = preview.id;
    st.rtp_ticks = st.rtp_ticks.wrapping_add(RTP_TICKS_PER_FRAME);
    if annexb.is_empty() {
        return; // encoder skipped this frame
    }
    if let Some(writer) = rtc.writer(mid) {
        let _ = writer.write(
            pt,
            Instant::now(),
            MediaTime::from_90khz(st.rtp_ticks),
            annexb,
        );
    }
}

/// `GET /api/webrtc/player` — minimal viewer page (Chrome/Edge recommended;
/// Firefox refuses loopback addresses for WebRTC).
pub(crate) async fn player() -> Html<&'static str> {
    Html(PLAYER_HTML)
}

/// `GET /api/webrtc/player.js` — same-origin script (CSP `default-src 'self'`).
pub(crate) async fn player_js() -> impl IntoResponse {
    (
        [(
            header::CONTENT_TYPE,
            "application/javascript; charset=utf-8",
        )],
        PLAYER_JS,
    )
}

const PLAYER_HTML: &str = r#"<!doctype html>
<html lang="zh">
<head>
<meta charset="utf-8">
<title>EasyCon WebRTC 预览</title>
<style>
  body { font-family: system-ui, sans-serif; margin: 1rem; background: #111; color: #eee; }
  video { max-width: 100%; background: #000; }
  #status { margin: .5rem 0; font-size: .9rem; color: #9c9; }
</style>
</head>
<body>
<h3>WebRTC 预览（H264，回环）</h3>
<div id="status">初始化…</div>
<video id="v" autoplay playsinline muted controls></video>
<p>推荐 Chrome/Edge；Firefox 不允许 127.0.0.1 的 WebRTC 连接。兜底：<a href="/api/video/stream">MJPEG</a>。</p>
<script src="/api/webrtc/player.js"></script>
</body>
</html>
"#;

const PLAYER_JS: &str = r#"
const video = document.getElementById('v');
const status = document.getElementById('status');
const pc = new RTCPeerConnection({ iceServers: [] });
pc.addTransceiver('video', { direction: 'recvonly' });
pc.ontrack = (e) => {
  video.srcObject = e.streams[0];
  video.play().catch(() => {});
};
pc.onconnectionstatechange = () => {
  status.textContent = '连接状态: ' + pc.connectionState;
};
(async () => {
  try {
    const offer = await pc.createOffer();
    await pc.setLocalDescription(offer);
    // Vanilla ICE: wait until host candidates are in localDescription.
    if (pc.iceGatheringState !== 'complete') {
      await new Promise((resolve) => {
        const timer = setTimeout(resolve, 2000);
        pc.addEventListener('icegatheringstatechange', () => {
          if (pc.iceGatheringState === 'complete') {
            clearTimeout(timer);
            resolve();
          }
        });
      });
    }
    const res = await fetch('/api/webrtc/offer', {
      method: 'POST',
      headers: { 'Content-Type': 'text/plain' },
      body: pc.localDescription.sdp,
    });
    if (!res.ok) {
      throw new Error('offer 被拒绝: ' + res.status + ' ' + (await res.text()));
    }
    const answer = await res.text();
    await pc.setRemoteDescription({ type: 'answer', sdp: answer });
    status.textContent = '已协商，等待媒体…';
  } catch (err) {
    status.textContent = '失败: ' + err;
  }
})();
"#;

#[cfg(test)]
mod tests {
    use super::*;

    /// A minimal browser-style H264 recvonly offer (vanilla ICE, actpass). The
    /// DTLS fingerprint is a dummy 32-byte value: `accept_offer` only parses the
    /// SDP structure; the real DTLS handshake happens later in the session task.
    const OFFER: &str = "v=0\r\n\
o=- 1 1 IN IP4 127.0.0.1\r\n\
s=-\r\n\
t=0 0\r\n\
a=group:BUNDLE 0\r\n\
m=video 9 UDP/TLS/RTP/SAVPF 96\r\n\
c=IN IP4 0.0.0.0\r\n\
a=rtpmap:96 H264/90000\r\n\
a=fmtp:96 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f\r\n\
a=rtcp-mux\r\n\
a=ice-ufrag:abcd\r\n\
a=ice-pwd:abcdefghijklmnopqrstuvwx\r\n\
a=fingerprint:sha-256 AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB:AB\r\n\
a=setup:actpass\r\n\
a=mid:0\r\n\
a=recvonly\r\n";

    #[tokio::test]
    async fn negotiate_answers_h264_offer_with_ice_lite() {
        let hardware = crate::hardware::Hardware::new();
        let answer = negotiate(&hardware, OFFER).await.expect("accept_offer");
        assert!(
            answer.contains("a=ice-lite"),
            "answer must be ice-lite:\n{answer}"
        );
        assert!(
            answer.contains("H264/90000"),
            "answer must keep H264:\n{answer}"
        );
        assert!(
            answer.contains("a=setup:passive"),
            "ice-lite answerer is DTLS passive:\n{answer}"
        );
        // A host candidate for the loopback UDP socket lands in the answer.
        assert!(
            answer.contains("a=candidate:"),
            "answer must carry a host candidate:\n{answer}"
        );
    }

    #[tokio::test]
    async fn negotiate_rejects_garbage_sdp() {
        let hardware = crate::hardware::Hardware::new();
        let err = negotiate(&hardware, "not-a-valid-sdp").await.unwrap_err();
        assert_eq!(err.0, StatusCode::BAD_REQUEST);
    }
}
