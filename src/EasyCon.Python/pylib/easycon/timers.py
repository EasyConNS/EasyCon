import time

from . import _bridge

_NextId = 0


def _registry():
    st = _bridge._state()
    if not hasattr(st, "timer_registry"):
        st.timer_registry = {}
        st.timer_quit = False
        st.timer_pumping = False
    return st


def register(fn, interval, *args, persistent=False, repeat=True):
    """Register a callback fired on the script thread every interval seconds.

    Return False from the callback to unregister it, or a positive number to
    reschedule after that many seconds. Timers are scoped to the current session.
    """
    global _NextId
    if not callable(fn):
        raise TypeError("timer callback must be callable")
    interval = float(interval)
    if interval < 0:
        raise ValueError("interval must be >= 0")

    st = _registry()
    _NextId += 1
    timer_id = _NextId
    st.timer_registry[timer_id] = {
        "fn": fn,
        "interval": interval,
        "next": time.monotonic() + interval,
        "args": tuple(args),
        "repeat": bool(repeat),
        "persistent": bool(persistent),
    }
    return timer_id


def unregister(timer_id):
    st = _registry()
    st.timer_registry.pop(timer_id, None)


def unregister_all():
    st = _registry()
    st.timer_registry.clear()


def _request_quit():
    st = _registry()
    st.timer_quit = True


def _reset_quit():
    st = _registry()
    st.timer_quit = False


def _has_active():
    st = _registry()
    return bool(st.timer_registry)


def _pump():
    st = _registry()
    if st.timer_pumping or not st.timer_registry:
        return
    st.timer_pumping = True
    try:
        from . import _bridge as _b
        bridge = _b._get_bridge()
        bridge.CheckCancel()
        now = time.monotonic()
        for timer_id in list(st.timer_registry.keys()):
            item = st.timer_registry.get(timer_id)
            if item is None or now < item["next"]:
                continue
            try:
                result = item["fn"](*item["args"])
            except Exception:
                st.timer_registry.pop(timer_id, None)
                raise
            if result is False:
                st.timer_registry.pop(timer_id, None)
            elif isinstance(result, (int, float)) and not isinstance(result, bool) and result > 0:
                item["next"] = time.monotonic() + float(result)
            elif item["repeat"]:
                item["next"] = time.monotonic() + item["interval"]
            else:
                st.timer_registry.pop(timer_id, None)
            if st.timer_quit:
                break
    finally:
        st.timer_pumping = False

def _has_non_persistent():
    return any(not item.get("persistent") for item in _registry().timer_registry.values())


def _drain():
    """Pump timers on the script thread until non-persistent timers finish or quit() is called."""
    st = _registry()
    _reset_quit()
    while _has_non_persistent() and not st.timer_quit:
        now = time.monotonic()
        soonest = min(item["next"] for item in st.timer_registry.values())
        wait = soonest - now
        if wait > 0:
            time.sleep(min(wait, 0.05))
        _pump()
    _reset_quit()
