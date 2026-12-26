"""easycon: Python scripting surface for EasyCon, projected from the host capability ports.

Only runs inside an EasyCon Python session (``ezcon py`` / server / GUI script run).
"""

import ast as _ast
import json as _json
import types as _types

from . import _bridge, timers
from .errors import CancelledError, _ScriptQuit

__all__ = [
    "pad",
    "capture",
    "vision",
    "ocr",
    "inference",
    "audio",
    "console",
    "timers",
    "delay",
    "sleep",
    "check_cancel",
    "quit",
    "run",
    "CancelledError",
]


def delay(seconds):
    """Sleep for ``seconds`` while pumping due timers and honoring cancellation."""
    seconds = float(seconds)
    if seconds < 0:
        raise ValueError("delay duration must be >= 0")
    if seconds == 0:
        timers._pump()
        check_cancel()
        return

    import time

    deadline = time.monotonic() + seconds
    while True:
        timers._pump()
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            break
        slice_ms = max(1, min(int(remaining * 1000), 50))
        _bridge.call_bridge(_bridge._get_bridge().Delay, slice_ms, context="delay")
    timers._pump()
    check_cancel()


sleep = delay


def check_cancel():
    """Raise CancelledError immediately if the host cancelled this script."""
    bridge = _bridge._get_bridge()
    _bridge.call_bridge(bridge.CheckCancel, context="check_cancel")


def quit():
    """Quit the script immediately (also stops ``easycon.run()`` loops and timer drain)."""
    timers._request_quit()
    raise _ScriptQuit()


def run():
    """Block until there are no active timers left or ``easycon.quit()`` is called."""
    timers._reset_quit()
    while timers._has_active():
        timers._pump()
        if not timers._has_active():
            break
        bridge = _bridge._get_bridge()
        _bridge.call_bridge(bridge.Delay, 20, context="run")
        if getattr(timers._registry(), "timer_quit", False):
            break


def _make_invoker(port_name, method_name, params_meta):
    param_names = [p["name"] for p in params_meta]
    defaults = {}
    for p in params_meta:
        if p.get("default") is not None:
            try:
                defaults[p["name"]] = _ast.literal_eval(p["default"])
            except Exception:
                defaults[p["name"]] = None

    def fn(self, *args, **kwargs):
        return _call_port(port_name, method_name, args, kwargs, param_names, defaults)
    fn.__name__ = method_name
    return fn


def _call_port(port_name, method_name, args, kwargs, param_names, defaults):
    if len(args) > len(param_names):
        raise TypeError(f"{port_name}.{method_name}() takes {len(param_names)} arguments ({len(args)} given)")
    bound = dict(zip(param_names, args))
    for k, v in kwargs.items():
        if k not in param_names:
            raise TypeError(f"{port_name}.{method_name}() got an unexpected keyword argument '{k}'")
        if k in bound:
            raise TypeError(f"{port_name}.{method_name}() got multiple values for argument '{k}'")
        bound[k] = v
    missing = [n for n in param_names if n not in bound and n not in defaults]
    if missing:
        raise TypeError(f"{port_name}.{method_name}() missing required arguments: {', '.join(missing)}")

    bridge = _bridge._get_bridge()
    ordered = [bound[n] if n in bound else defaults[n] for n in param_names]
    payload = tuple(ordered)
    raw = _bridge.call_bridge(bridge.Invoke, port_name, method_name, id(payload), context=f"{port_name}.{method_name}")
    del payload
    return None if raw is None else _json.loads(raw)


def _make_property(port_name, prop_name):
    def getter(self):
        bridge = _bridge._get_bridge()
        payload = ()
        raw = _bridge.call_bridge(bridge.Invoke, port_name, prop_name, id(payload), context=f"{port_name}.{prop_name}")
        return None if raw is None else _json.loads(raw)
    return property(getter)


def _build_api_types(descriptor_json):
    g = globals()
    for port_info in _json.loads(descriptor_json):
        port_name = port_info["port"]
        attrs = {}
        for constant in port_info.get("constants", ()):
            attrs[constant["name"]] = constant["value"]
        for member in port_info["members"]:
            if member["kind"] == "property":
                attrs[member["name"]] = _make_property(port_name, member["name"])
            else:
                fn = _make_invoker(port_name, member["name"], member["params"])
                fn.__doc__ = member["summary"]
                attrs[member["name"]] = fn

        cls = type(f"Easycon_{port_name}_api", (), attrs)
        g[port_name] = cls()


def _init_bridge():
    bridge = _bridge._get_bridge()
    _build_api_types(bridge.DescribePorts())


# Populate placeholder namespaces at import time; refreshed per run on bridge bind.
for _p in ("pad", "capture", "vision", "ocr", "inference", "audio", "console"):
    globals()[_p] = _types.SimpleNamespace()


def _bind(bridge):
    _bridge._bind_bridge(bridge)
    _init_bridge()
    timers._registry()


def _unbind():
    timers.unregister_all()
    _bridge._unbind_bridge()