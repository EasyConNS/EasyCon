//! Owner leases for the HTTP server, mirroring the contract of the .NET
//! `easycon serve` owner-lease design.
//!
//! A lease is an in-memory capability handed to one workbench (GUI) instance.
//! It is created lazily by `POST /api/v1/leases`, renewed either explicitly
//! (`reuse`) or by activity (`touch`), and expires after the configured TTL.
//! Every released or expired owner produces a [`LeaseHooks::released`]
//! callback so the host can tear down exactly that owner's resources. Hooks
//! are invoked without holding the table lock and a panicking hook cannot
//! corrupt the bookkeeping.

use std::{
    collections::BTreeMap,
    fmt,
    hash::{Hash, Hasher},
    panic::AssertUnwindSafe,
    str::FromStr,
    sync::{
        Arc,
        Mutex,
        MutexGuard,
        atomic::{AtomicU64, Ordering},
        // `Duration` is also used by the public policy fields.
    },
    time::{Duration, SystemTime, UNIX_EPOCH},
};

use serde::{Deserialize, Deserializer, Serialize, Serializer};
use time::OffsetDateTime;

/// Request header carrying the caller's owner lease id.
pub const OWNER_HEADER: &str = "X-EasyCon-Owner";
/// Default lease lifetime, kept in sync with the .NET server.
pub const DEFAULT_TTL: Duration = Duration::from_secs(30 * 60);
/// Default cadence for the host's background expiry sweep.
pub const DEFAULT_SWEEP_INTERVAL: Duration = Duration::from_secs(30);

/// Opaque owner identity. Generated ids have the `easycon-owner-<32hex>` shape
/// of the .NET server; any non-blank request id is accepted for lookups so the
/// table never invents an identity it did not issue.
#[derive(Clone, Debug, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct OwnerId(Arc<str>);

impl OwnerId {
    /// Generate a fresh, process-local owner id.
    pub fn generate() -> Self {
        Self(format!("easycon-owner-{}", random_hex_32()).into())
    }

    /// Build an owner id from a non-blank string.
    pub fn new(value: impl AsRef<str>) -> Option<Self> {
        let value = value.as_ref();
        if value.trim().is_empty() {
            None
        } else {
            Some(Self(Arc::from(value)))
        }
    }

    /// Borrow the id as a string slice.
    pub fn as_str(&self) -> &str {
        &self.0
    }
}

/// Generate a process-unique 32-hex-digit id without pulling in a PRNG crate.
fn random_hex_32() -> String {
    static COUNTER: AtomicU64 = AtomicU64::new(0);

    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_nanos() as u64)
        .unwrap_or(0);
    let counter = COUNTER.fetch_add(1, Ordering::Relaxed);
    let pid = u64::from(std::process::id());

    let mut first = std::collections::hash_map::DefaultHasher::new();
    (pid, nanos, counter).hash(&mut first);
    let high = first.finish();

    let mut second = std::collections::hash_map::DefaultHasher::new();
    (counter, high, nanos.rotate_left(17)).hash(&mut second);
    let low = second.finish();

    format!("{high:016x}{low:016x}")
}

/// A server id for `/api/v1/health` (`serverId` in the wire contract).
pub fn new_server_id() -> String {
    random_hex_32()
}

impl fmt::Display for OwnerId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

impl AsRef<str> for OwnerId {
    fn as_ref(&self) -> &str {
        &self.0
    }
}

/// Error returned when a header or JSON owner id is blank.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct InvalidOwnerId;

impl fmt::Display for InvalidOwnerId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("owner id must not be blank")
    }
}

impl std::error::Error for InvalidOwnerId {}

impl FromStr for OwnerId {
    type Err = InvalidOwnerId;

    fn from_str(s: &str) -> Result<Self, Self::Err> {
        Self::new(s).ok_or(InvalidOwnerId)
    }
}

impl Serialize for OwnerId {
    fn serialize<S>(&self, serializer: S) -> Result<S::Ok, S::Error>
    where
        S: Serializer,
    {
        serializer.serialize_str(&self.0)
    }
}

impl<'de> Deserialize<'de> for OwnerId {
    fn deserialize<D>(deserializer: D) -> Result<Self, D::Error>
    where
        D: Deserializer<'de>,
    {
        let value = String::deserialize(deserializer)?;
        Self::new(value).ok_or_else(|| serde::de::Error::custom(InvalidOwnerId))
    }
}

/// TTL and sweep cadence of a lease table.
#[derive(Clone, Debug)]
pub struct LeasePolicy {
    /// How long an owner stays active without activity.
    pub ttl: Duration,
    /// How often the host should call [`LeaseTable::sweep_expired`].
    pub sweep_interval: Duration,
}

impl Default for LeasePolicy {
    fn default() -> Self {
        Self {
            ttl: DEFAULT_TTL,
            sweep_interval: DEFAULT_SWEEP_INTERVAL,
        }
    }
}

impl LeasePolicy {
    /// A policy with the given TTL (zero falls back to the default).
    pub fn new(ttl: Duration) -> Self {
        Self {
            ttl: if ttl.is_zero() { DEFAULT_TTL } else { ttl },
            ..Self::default()
        }
    }

    /// Override the sweep cadence (zero keeps the current value).
    pub fn with_sweep_interval(mut self, sweep_interval: Duration) -> Self {
        if !sweep_interval.is_zero() {
            self.sweep_interval = sweep_interval;
        }
        self
    }
}

/// Resources currently held by an owner, as reported by host hooks.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Holdings {
    /// Connected physical devices, for example `"mcu"` or `"capture"`.
    pub devices: Vec<String>,
    /// Active pad session ids, for example `["keyboard"]`.
    pub pad_sessions: Vec<String>,
}

/// Wire representation of an active lease (`LeaseDto` in the .NET contract).
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LeaseView {
    /// Identity of the lease owner.
    pub owner_id: OwnerId,
    /// Creation timestamp in RFC 3339 form.
    #[serde(with = "time::serde::rfc3339")]
    pub created_at: OffsetDateTime,
    /// Most recent acquire/reuse/touch timestamp in RFC 3339 form.
    #[serde(with = "time::serde::rfc3339")]
    pub last_seen_at: OffsetDateTime,
    /// Remaining lifetime in milliseconds.
    pub ttl_ms: i64,
    /// Connected devices, omitted when the host has no holdings hook.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub held_devices: Option<Vec<String>>,
    /// Active pad sessions, omitted when the host has no holdings hook.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub held_pad_sessions: Option<Vec<String>>,
}

/// Wire representation of `GET /api/v1/leases`.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct LeaseList {
    /// Active leases ordered by creation time.
    pub active: Vec<LeaseView>,
}

/// Body of `POST /api/v1/leases`. An empty body is equivalent to `{}`.
#[derive(Clone, Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LeaseAcquireRequest {
    /// Existing owner id to renew instead of creating a new lease.
    #[serde(default)]
    pub reuse: Option<OwnerId>,
}

/// Why a lease could not be acquired.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum AcquireError {
    /// The server has stopped issuing leases because it is shutting down.
    Closing,
    /// The requested `reuse` owner does not exist or has expired.
    Expired,
}

impl fmt::Display for AcquireError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Closing => f.write_str("server is shutting down"),
            Self::Expired => f.write_str("owner lease does not exist or has expired"),
        }
    }
}

impl std::error::Error for AcquireError {}

/// Host callbacks around the lease lifecycle.
///
/// Hooks run on the calling thread, outside the table lock. A panic is caught
/// and treated as a failed callback; bookkeeping still completes.
pub trait LeaseHooks: Send + Sync + 'static {
    /// A brand-new owner lease was created.
    fn created(&self, _owner: &OwnerId) {}

    /// An owner lease expired or was released and its resources must be torn
    /// down.
    fn released(&self, _owner: &OwnerId);

    /// Current holdings of an owner, or `None` when the host does not track
    /// them (the corresponding fields are omitted from the wire response).
    fn holdings(&self, _owner: &OwnerId) -> Option<Holdings> {
        None
    }

    /// The last owner was released and no release callback is still running.
    fn idle(&self) {}
}

/// Hooks that do nothing, for hosts without per-owner resources.
#[derive(Clone, Copy, Debug, Default)]
pub struct NoHooks;

impl LeaseHooks for NoHooks {
    fn released(&self, _owner: &OwnerId) {}
}

type Clock = Arc<dyn Fn() -> OffsetDateTime + Send + Sync>;

struct TableInner<H> {
    policy: LeasePolicy,
    ttl: time::Duration,
    hooks: H,
    clock: Clock,
    state: Mutex<State>,
}

#[derive(Debug, Default)]
struct State {
    entries: BTreeMap<OwnerId, Entry>,
    closing: bool,
    releasing: usize,
}

#[derive(Clone, Debug)]
struct Entry {
    owner: OwnerId,
    created_at: OffsetDateTime,
    last_seen_at: OffsetDateTime,
    expires_at: OffsetDateTime,
}

/// In-memory owner lease table.
///
/// Cloning is cheap and shares the same table. The table is runtime-agnostic:
/// the host drives expiry by calling [`LeaseTable::sweep_expired`] on its own
/// timer.
pub struct LeaseTable<H: LeaseHooks = NoHooks> {
    inner: Arc<TableInner<H>>,
}

impl<H: LeaseHooks> Clone for LeaseTable<H> {
    fn clone(&self) -> Self {
        Self {
            inner: Arc::clone(&self.inner),
        }
    }
}

impl<H: LeaseHooks> LeaseTable<H> {
    /// Build a table with the default policy.
    pub fn new(hooks: H) -> Self {
        Self::with_policy(LeasePolicy::default(), hooks)
    }

    /// Build a table with a custom policy, reading the wall clock.
    pub fn with_policy(policy: LeasePolicy, hooks: H) -> Self {
        Self::with_clock(policy, hooks, OffsetDateTime::now_utc)
    }

    /// Build a table with an injectable clock, used by tests and hosts that
    /// need a different time source.
    pub fn with_clock<C>(policy: LeasePolicy, hooks: H, clock: C) -> Self
    where
        C: Fn() -> OffsetDateTime + Send + Sync + 'static,
    {
        let policy = LeasePolicy {
            ttl: if policy.ttl.is_zero() {
                DEFAULT_TTL
            } else {
                policy.ttl
            },
            sweep_interval: if policy.sweep_interval.is_zero() {
                DEFAULT_SWEEP_INTERVAL
            } else {
                policy.sweep_interval
            },
        };
        let ttl = time::Duration::try_from(policy.ttl).unwrap_or(time::Duration::seconds(30 * 60));
        Self {
            inner: Arc::new(TableInner {
                policy,
                ttl,
                hooks,
                clock: Arc::new(clock),
                state: Mutex::new(State::default()),
            }),
        }
    }

    /// The policy this table was built with.
    pub fn policy(&self) -> &LeasePolicy {
        &self.inner.policy
    }

    /// Acquire a new lease, or renew an existing one when `reuse` is set.
    ///
    /// Expired leases are swept first so a `reuse` of an expired id fails with
    /// [`AcquireError::Expired`] and produces the matching release callback.
    pub fn acquire(&self, reuse: Option<&OwnerId>) -> Result<LeaseView, AcquireError> {
        let now = self.now();
        self.sweep_expired_at(now);
        let (entry, created) = {
            let mut state = self.state();
            if state.closing {
                return Err(AcquireError::Closing);
            }
            match reuse {
                Some(owner) => {
                    let Some(entry) = state.entries.get_mut(owner) else {
                        return Err(AcquireError::Expired);
                    };
                    entry.last_seen_at = now;
                    entry.expires_at = now + self.inner.ttl;
                    (entry.clone(), false)
                }
                None => {
                    let owner = OwnerId::generate();
                    let entry = Entry {
                        owner: owner.clone(),
                        created_at: now,
                        last_seen_at: now,
                        expires_at: now + self.inner.ttl,
                    };
                    state.entries.insert(owner, entry.clone());
                    (entry, true)
                }
            }
        };
        if created {
            let _ = std::panic::catch_unwind(AssertUnwindSafe(|| {
                self.inner.hooks.created(&entry.owner)
            }));
        }
        Ok(self.view(&entry, now))
    }

    /// Renew an owner's lease if it is still active. Returns `false` when the
    /// owner is unknown or has expired; an expired owner is released.
    pub fn touch(&self, owner: &OwnerId) -> bool {
        let now = self.now();
        let mut expired = false;
        {
            let mut state = self.state();
            if let Some(entry) = state.entries.get_mut(owner) {
                if entry.expires_at > now {
                    entry.last_seen_at = now;
                    entry.expires_at = now + self.inner.ttl;
                    return true;
                }
                expired = true;
            }
            if expired {
                state.entries.remove(owner);
                state.releasing += 1;
            }
        }
        if expired {
            self.notify_released(owner);
            self.finish_release(1);
        }
        false
    }

    /// Release an active lease. Returns `false` when it was already gone.
    pub fn release(&self, owner: &OwnerId) -> bool {
        let removed = {
            let mut state = self.state();
            let removed = state.entries.remove(owner).is_some();
            if removed {
                state.releasing += 1;
            }
            removed
        };
        if removed {
            self.notify_released(owner);
            self.finish_release(1);
        }
        removed
    }

    /// Remove every expired lease and notify the host for each one. Returns the
    /// number of leases removed.
    pub fn sweep_expired(&self) -> usize {
        let now = self.now();
        self.sweep_expired_at(now)
    }

    fn sweep_expired_at(&self, now: OffsetDateTime) -> usize {
        let expired: Vec<OwnerId> = {
            let mut state = self.state();
            let expired: Vec<OwnerId> = state
                .entries
                .iter()
                .filter(|(_, entry)| entry.expires_at <= now)
                .map(|(owner, _)| owner.clone())
                .collect();
            for owner in &expired {
                state.entries.remove(owner);
            }
            state.releasing += expired.len();
            expired
        };
        for owner in &expired {
            self.notify_released(owner);
        }
        if !expired.is_empty() {
            self.finish_release(expired.len());
        }
        expired.len()
    }

    /// Look up an active lease, sweeping expired leases first.
    pub fn get(&self, owner: &OwnerId) -> Option<LeaseView> {
        let now = self.now();
        self.sweep_expired_at(now);
        let entry = { self.state().entries.get(owner).cloned() };
        entry.map(|entry| self.view(&entry, now))
    }

    /// Whether the owner currently holds an active lease.
    pub fn is_active(&self, owner: &OwnerId) -> bool {
        let now = self.now();
        self.sweep_expired_at(now);
        self.state().entries.contains_key(owner)
    }

    /// Snapshot every active lease, ordered by creation time.
    pub fn active(&self) -> Vec<LeaseView> {
        let now = self.now();
        self.sweep_expired_at(now);
        let entries: Vec<Entry> = {
            let state = self.state();
            let mut entries: Vec<Entry> = state.entries.values().cloned().collect();
            entries.sort_by(|a, b| {
                a.created_at
                    .cmp(&b.created_at)
                    .then_with(|| a.owner.cmp(&b.owner))
            });
            entries
        };
        entries.iter().map(|entry| self.view(entry, now)).collect()
    }

    /// Close the table to new leases if no owner is active and no release
    /// callback is in flight. The shutdown check and closing transition are
    /// atomic with respect to [`LeaseTable::acquire`].
    pub fn try_begin_shutdown(&self) -> bool {
        let mut state = self.state();
        if state.closing || !state.entries.is_empty() || state.releasing != 0 {
            return false;
        }
        state.closing = true;
        true
    }

    /// Whether [`LeaseTable::try_begin_shutdown`] succeeded.
    pub fn is_closing(&self) -> bool {
        self.state().closing
    }

    fn now(&self) -> OffsetDateTime {
        (self.inner.clock)()
    }

    fn state(&self) -> MutexGuard<'_, State> {
        self.inner
            .state
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
    }

    fn view(&self, entry: &Entry, now: OffsetDateTime) -> LeaseView {
        let remaining = (entry.expires_at - now).whole_milliseconds().max(0);
        let ttl_ms = i64::try_from(remaining).unwrap_or(i64::MAX);
        let holdings =
            std::panic::catch_unwind(AssertUnwindSafe(|| self.inner.hooks.holdings(&entry.owner)))
                .ok()
                .flatten();
        let (held_devices, held_pad_sessions) = match holdings {
            Some(holdings) => (Some(holdings.devices), Some(holdings.pad_sessions)),
            None => (None, None),
        };
        LeaseView {
            owner_id: entry.owner.clone(),
            created_at: entry.created_at,
            last_seen_at: entry.last_seen_at,
            ttl_ms,
            held_devices,
            held_pad_sessions,
        }
    }

    fn notify_released(&self, owner: &OwnerId) {
        let _ = std::panic::catch_unwind(AssertUnwindSafe(|| self.inner.hooks.released(owner)));
    }

    fn finish_release(&self, count: usize) {
        if count == 0 {
            return;
        }
        let became_idle = {
            let mut state = self.state();
            state.releasing = state.releasing.saturating_sub(count);
            state.releasing == 0 && state.entries.is_empty()
        };
        if became_idle {
            let _ = std::panic::catch_unwind(AssertUnwindSafe(|| self.inner.hooks.idle()));
        }
    }
}

#[cfg(test)]
mod tests {
    use std::sync::{Arc, Mutex};

    use time::Duration as TimeDuration;

    use super::*;

    #[derive(Default)]
    struct Recorded {
        created: Vec<OwnerId>,
        released: Vec<OwnerId>,
        idle: usize,
    }

    struct TestHooks {
        recorded: Arc<Mutex<Recorded>>,
        holdings: Option<Holdings>,
        panic_on_release: bool,
        panic_on_idle: bool,
    }

    impl LeaseHooks for TestHooks {
        fn created(&self, owner: &OwnerId) {
            self.recorded.lock().unwrap().created.push(owner.clone());
        }

        fn released(&self, owner: &OwnerId) {
            {
                self.recorded.lock().unwrap().released.push(owner.clone());
            }
            assert!(!self.panic_on_release, "release hook panic");
        }

        fn holdings(&self, _owner: &OwnerId) -> Option<Holdings> {
            self.holdings.clone()
        }

        fn idle(&self) {
            {
                self.recorded.lock().unwrap().idle += 1;
            }
            assert!(!self.panic_on_idle, "idle hook panic");
        }
    }

    fn table(
        ttl: Duration,
        holdings: Option<Holdings>,
        panic_on_release: bool,
        panic_on_idle: bool,
    ) -> (
        LeaseTable<TestHooks>,
        Arc<Mutex<Recorded>>,
        Arc<Mutex<OffsetDateTime>>,
    ) {
        let recorded = Arc::new(Mutex::new(Recorded::default()));
        let clock = Arc::new(Mutex::new(OffsetDateTime::UNIX_EPOCH));
        let hook_clock = Arc::clone(&clock);
        let leases = LeaseTable::with_clock(
            LeasePolicy::new(ttl).with_sweep_interval(Duration::from_secs(15)),
            TestHooks {
                recorded: Arc::clone(&recorded),
                holdings,
                panic_on_release,
                panic_on_idle,
            },
            move || *hook_clock.lock().unwrap(),
        );
        (leases, recorded, clock)
    }

    fn advance(clock: &Arc<Mutex<OffsetDateTime>>, seconds: i64) {
        *clock.lock().unwrap() += TimeDuration::seconds(seconds);
    }

    #[test]
    fn generated_owner_ids_match_the_wire_shape() {
        let owner = OwnerId::generate();
        let suffix = owner.as_str().strip_prefix("easycon-owner-").unwrap();
        assert_eq!(suffix.len(), 32);
        assert!(
            suffix
                .chars()
                .all(|c| c.is_ascii_hexdigit() && !c.is_ascii_uppercase())
        );
        assert_ne!(owner, OwnerId::generate());
        assert_eq!(OwnerId::new("   "), None);
    }

    #[test]
    fn acquire_reuses_and_renews_an_owner() {
        let (leases, recorded, clock) = table(Duration::from_secs(60), None, false, false);
        let lease = leases.acquire(None).unwrap();
        assert_eq!(lease.ttl_ms, 60_000);
        assert_eq!(lease.created_at, OffsetDateTime::UNIX_EPOCH);
        assert_eq!(lease.last_seen_at, OffsetDateTime::UNIX_EPOCH);
        assert_eq!(lease.held_devices, None);
        assert_eq!(lease.held_pad_sessions, None);
        assert_eq!(
            recorded.lock().unwrap().created,
            vec![lease.owner_id.clone()]
        );

        advance(&clock, 40);
        let renewed = leases.acquire(Some(&lease.owner_id)).unwrap();
        assert_eq!(renewed.owner_id, lease.owner_id);
        assert_eq!(renewed.created_at, lease.created_at);
        assert_eq!(
            renewed.last_seen_at,
            OffsetDateTime::UNIX_EPOCH + TimeDuration::seconds(40)
        );
        assert_eq!(renewed.ttl_ms, 60_000);
        assert_eq!(recorded.lock().unwrap().created.len(), 1);
        assert!(leases.is_active(&lease.owner_id));
        assert_eq!(
            leases.get(&lease.owner_id).unwrap().owner_id,
            lease.owner_id
        );
        assert_eq!(recorded.lock().unwrap().released.len(), 0);

        let unknown = OwnerId::new("easycon-owner-unknown").unwrap();
        assert_eq!(leases.acquire(Some(&unknown)), Err(AcquireError::Expired));
    }

    #[test]
    fn touch_renews_only_live_leases() {
        let (leases, recorded, clock) = table(Duration::from_secs(60), None, false, false);
        let lease = leases.acquire(None).unwrap();
        advance(&clock, 50);
        assert!(leases.touch(&lease.owner_id));
        let view = leases.get(&lease.owner_id).unwrap();
        assert_eq!(
            view.last_seen_at,
            OffsetDateTime::UNIX_EPOCH + TimeDuration::seconds(50)
        );
        assert_eq!(view.ttl_ms, 60_000);

        advance(&clock, 61);
        assert!(!leases.touch(&lease.owner_id));
        assert!(!leases.is_active(&lease.owner_id));
        assert_eq!(
            recorded.lock().unwrap().released,
            vec![lease.owner_id.clone()]
        );
        assert_eq!(recorded.lock().unwrap().idle, 1);
        assert!(!leases.touch(&lease.owner_id));
    }

    #[test]
    fn sweep_reports_every_expired_owner_once() {
        let (leases, recorded, clock) = table(Duration::from_secs(30), None, false, false);
        let first = leases.acquire(None).unwrap().owner_id;
        advance(&clock, 10);
        let second = leases.acquire(None).unwrap().owner_id;
        advance(&clock, 25);
        assert_eq!(leases.sweep_expired(), 1);
        assert_eq!(recorded.lock().unwrap().released, vec![first.clone()]);
        assert!(leases.is_active(&second));

        advance(&clock, 30);
        let active = leases.active();
        assert!(active.is_empty());
        assert_eq!(recorded.lock().unwrap().released, vec![first, second]);
        assert_eq!(leases.sweep_expired(), 0);
        assert_eq!(recorded.lock().unwrap().idle, 1);
    }

    #[test]
    fn active_orders_by_creation_time_and_reports_holdings() {
        let holdings = Holdings {
            devices: vec!["mcu".into()],
            pad_sessions: vec!["keyboard".into()],
        };
        let (leases, _, clock) = table(Duration::from_secs(60), Some(holdings), false, false);
        let first = leases.acquire(None).unwrap().owner_id;
        advance(&clock, 5);
        let second = leases.acquire(None).unwrap().owner_id;
        let active = leases.active();
        assert_eq!(active.len(), 2);
        assert_eq!(active[0].owner_id, first);
        assert_eq!(active[1].owner_id, second);
        assert_eq!(active[0].held_devices, Some(vec!["mcu".into()]));
        assert_eq!(active[0].held_pad_sessions, Some(vec!["keyboard".into()]));
        assert_eq!(active[0].ttl_ms, 55_000);
    }

    #[test]
    fn release_is_idempotent_and_updates_idle_once() {
        let (leases, recorded, _) = table(Duration::from_secs(60), None, false, false);
        let owner = leases.acquire(None).unwrap().owner_id;
        assert!(leases.release(&owner));
        assert!(!leases.release(&owner));
        assert_eq!(recorded.lock().unwrap().released, vec![owner]);
        assert_eq!(recorded.lock().unwrap().idle, 1);
        assert!(leases.active().is_empty());
    }

    #[test]
    fn shutting_down_blocks_new_and_reused_leases() {
        let (leases, _, _) = table(Duration::from_secs(60), None, false, false);
        let owner = leases.acquire(None).unwrap().owner_id;
        assert!(!leases.try_begin_shutdown());
        assert!(leases.release(&owner));
        assert!(leases.try_begin_shutdown());
        assert!(leases.is_closing());
        assert_eq!(leases.acquire(None), Err(AcquireError::Closing));
        assert_eq!(leases.acquire(Some(&owner)), Err(AcquireError::Closing));
    }

    #[test]
    fn panicking_hooks_do_not_break_release_accounting() {
        let (leases, recorded, _) = table(Duration::from_secs(60), None, true, true);
        let owner = leases.acquire(None).unwrap().owner_id;
        assert!(leases.release(&owner));
        assert_eq!(recorded.lock().unwrap().released, vec![owner]);
        assert_eq!(recorded.lock().unwrap().idle, 1);
        assert!(leases.try_begin_shutdown());
    }

    #[test]
    fn wire_shape_matches_the_contract() {
        let (leases, _, _) = table(Duration::from_secs(60), None, false, false);
        let lease = leases.acquire(None).unwrap();
        let json = serde_json::to_value(&lease).unwrap();
        assert_eq!(
            json.get("ownerId").and_then(|v| v.as_str()),
            Some(lease.owner_id.as_str())
        );
        assert!(
            json.get("createdAt")
                .and_then(|v| v.as_str())
                .unwrap()
                .ends_with('Z')
        );
        assert!(json.get("lastSeenAt").is_some());
        assert_eq!(json.get("ttlMs").and_then(|v| v.as_i64()), Some(60_000));
        assert!(json.get("heldDevices").is_none());
        assert!(json.get("heldPadSessions").is_none());

        let request: LeaseAcquireRequest = serde_json::from_str("{}").unwrap();
        assert_eq!(request.reuse, None);
        let request: LeaseAcquireRequest =
            serde_json::from_str(&format!("{{\"reuse\":\"{}\"}}", lease.owner_id)).unwrap();
        assert_eq!(request.reuse, Some(lease.owner_id.clone()));
        assert!(serde_json::from_str::<LeaseAcquireRequest>("{\"reuse\":\" \"}").is_err());

        let list = serde_json::to_value(LeaseList {
            active: vec![lease],
        })
        .unwrap();
        assert_eq!(list["active"].as_array().unwrap().len(), 1);
    }
}
