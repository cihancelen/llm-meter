class EvalError(Exception):
    """Something the user can fix. The CLI prints the message without a traceback."""


class StopRun(Exception):
    """No further call should start. What has been recorded so far is kept.

    `code` is stored with the results, so a report can say why a run is incomplete.
    """

    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = code
        self.message = message


class CallFailed(Exception):
    """One call gave no usable answer, but others may still work."""

    def __init__(self, kind: str, message: str, *, maybe_billed: bool) -> None:
        super().__init__(message)
        self.kind = kind
        self.message = message
        self.maybe_billed = maybe_billed
