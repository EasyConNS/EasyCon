import threading

from .errors import CancelledError

_local = threading.local()


def _state():
    return _local


def _bind_bridge(bridge):
    _local.bridge = bridge


def _get_bridge():
    bridge = getattr(_local, "bridge", None)
    if bridge is None:
        raise RuntimeError("easycon is not bound to an active script session (run scripts via EasyCon).")
    return bridge


def _unbind_bridge():
    if hasattr(_local, "bridge"):
        del _local.bridge


def _clean_message(exc, fallback):
    try:
        text = str(exc)
    except Exception:
        return fallback
    first = text.splitlines()[0].strip() if text else ""
    return first or fallback


def call_bridge(fn, *args, context=""):
    try:
        return fn(*args)
    except Exception as exc:  # noqa: BLE001 - translates .NET bridge exceptions to native Python ones
        kind = type(exc).__name__
        if kind in ("PythonCancelledException", "OperationCanceledException", "TaskCanceledException"):
            raise CancelledError("script run was cancelled") from None
        if kind == "ObjectDisposedException":
            raise ReferenceError(_clean_message(exc, "easycon session capabilities have been released.")) from None
        if kind in ("PythonBridgeArgumentException", "ArgumentException", "ArgumentOutOfRangeException"):
            raise ValueError(_clean_message(exc, str(exc))) from None
        prefix = (context + ": ") if context else ""
        raise RuntimeError(prefix + _clean_message(exc, kind)) from None


class LineWriter:
    """Python text-stream wrapper forwarding complete lines to the host console."""

    encoding = "utf-8"

    def __init__(self, bridge, is_error):
        self._bridge = bridge
        self._is_error = is_error
        self._buf = ""

    def write(self, text):
        s = str(text)
        if not s:
            return 0
        self._buf += s
        while True:
            idx = self._buf.find("\n")
            if idx < 0:
                break
            line = self._buf[:idx].rstrip("\r")
            self._buf = self._buf[idx + 1:]
            try:
                self._bridge.WriteLine(line, self._is_error)
            except Exception:
                pass
        return len(s)

    def flush(self):
        if self._buf:
            remainder = self._buf
            self._buf = ""
            try:
                self._bridge.WriteRaw(remainder, self._is_error)
            except Exception:
                pass

    def isatty(self):
        return False

    def fileno(self):
        return 2 if self._is_error else 1