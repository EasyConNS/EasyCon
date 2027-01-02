class CancelledError(Exception):
    """Raised cooperatively when the host cancels the running script."""


class _ScriptQuit(BaseException):
    """Internal signal raised by easycon.quit() to exit the script cleanly (not an Exception so user except-blocks do not swallow it)."""
