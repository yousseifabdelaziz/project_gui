"""Message types, field validation, and header constructors.

Broadcast messages (``chat`` and ``presence``) do not include a ``seq``
field until :meth:`chat.hub.Hub.broadcast` assigns one under its lock.
"""

from __future__ import annotations

import re
import uuid
from collections.abc import Iterable, Mapping
from dataclasses import dataclass
from datetime import datetime, timezone
from typing import Any

from .config import (
    CHUNK_SIZE,
    MAX_CHAT_CHARS,
    MAX_FILENAME_CHARS,
    MAX_FILE_SIZE,
    MAX_USERNAME_CHARS,
    PROTOCOL_VERSION,
    SHA256_HEX_CHARS,
    TRANSFER_ID_HEX_CHARS,
)

# ---------------------------------------------------------------------------
# Message types
# ---------------------------------------------------------------------------

MSG_HELLO = "hello"
MSG_WELCOME = "welcome"
MSG_CHAT = "chat"
MSG_PRESENCE = "presence"
MSG_ERROR = "error"
MSG_PING = "ping"
MSG_PONG = "pong"
MSG_SERVER_SHUTDOWN = "server_shutdown"

# File-transfer message types
MSG_FILE_OFFER = "file_offer"
MSG_FILE_READY = "file_ready"
MSG_FILE_CHUNK = "file_chunk"
MSG_FILE_COMPLETE = "file_complete"
MSG_FILE_STORED = "file_stored"
MSG_FILE_AVAILABLE = "file_available"
MSG_FILE_GET = "file_get"
MSG_FILE_BEGIN = "file_begin"
MSG_FILE_END = "file_end"

# ---------------------------------------------------------------------------
# Error codes
# ---------------------------------------------------------------------------

ERR_BAD_FRAME = "bad_frame"
ERR_BAD_JSON = "bad_json"
ERR_BAD_TYPE = "bad_type"
ERR_BAD_FIELD = "bad_field"
ERR_NOT_AUTHENTICATED = "not_authenticated"
ERR_NAME_TAKEN = "name_taken"
ERR_TOO_LARGE = "too_large"
ERR_NOT_FOUND = "not_found"
ERR_BUSY = "busy"
ERR_HASH_MISMATCH = "hash_mismatch"
ERR_SLOW_CONSUMER = "slow_consumer"
ERR_INTERNAL = "internal"

# ---------------------------------------------------------------------------
# Presence events
# ---------------------------------------------------------------------------

PRESENCE_JOIN = "join"
PRESENCE_LEAVE = "leave"

_USERNAME_RE = re.compile(r"[A-Za-z0-9_.-]+")
_TRANSFER_ID_RE = re.compile(rf"[0-9a-f]{{{TRANSFER_ID_HEX_CHARS}}}")
_SHA256_RE = re.compile(rf"[0-9a-f]{{{SHA256_HEX_CHARS}}}")
_INVALID_FILENAME_CHARS_RE = re.compile(r'[\x00-\x1f<>:"/\\|?*]')
_RESERVED_WINDOWS_NAMES = {
    "CON", "PRN", "AUX", "NUL",
    "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
    "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
}


class MessageError(ValueError):
    """A validation failure that can be reported to the client."""

    def __init__(self, code: str, detail: str) -> None:
        super().__init__(detail)
        self.code = code
        self.detail = detail


@dataclass(frozen=True, slots=True)
class FileOffer:
    """Validated metadata for an incoming file transfer."""

    transfer_id: str
    filename: str
    size: int
    sha256: str


def _base(message_type: str) -> dict[str, Any]:
    return {"v": PROTOCOL_VERSION, "type": message_type}


def utc_now() -> str:
    """Return the current UTC time as an ISO-8601 string with milliseconds."""

    return (
        datetime.now(timezone.utc)
        .isoformat(timespec="milliseconds")
        .replace("+00:00", "Z")
    )


def new_message_id() -> str:
    """Return a fresh message identifier."""

    return uuid.uuid4().hex


def new_transfer_id() -> str:
    """Return a fresh 32-character lowercase hex transfer identifier."""

    return uuid.uuid4().hex


# ---------------------------------------------------------------------------
# Validation
# ---------------------------------------------------------------------------


def validate_username(
    value: object,
    *,
    max_chars: int = MAX_USERNAME_CHARS,
) -> str:
    """Validate and return a username."""

    if not isinstance(value, str):
        raise MessageError(ERR_BAD_FIELD, "user must be a string")
    if not 1 <= len(value) <= max_chars:
        raise MessageError(
            ERR_BAD_FIELD,
            f"user must be 1..{max_chars} characters",
        )
    if _USERNAME_RE.fullmatch(value) is None:
        raise MessageError(
            ERR_BAD_FIELD,
            "user may contain only letters, digits, '.', '_' and '-'",
        )
    return value


def validate_hello(
    header: Mapping[str, Any],
    *,
    max_username_chars: int = MAX_USERNAME_CHARS,
) -> str:
    """Extract and validate the username from a ``hello`` header."""

    return validate_username(header.get("user"), max_chars=max_username_chars)


def validate_chat(
    header: Mapping[str, Any],
    *,
    max_chat_chars: int = MAX_CHAT_CHARS,
) -> str:
    """Extract and validate the text from a ``chat`` header."""

    text = header.get("text")
    if not isinstance(text, str):
        raise MessageError(ERR_BAD_FIELD, "text must be a string")
    if not text.strip():
        raise MessageError(ERR_BAD_FIELD, "text must not be empty")
    if len(text) > max_chat_chars:
        raise MessageError(
            ERR_TOO_LARGE,
            f"text exceeds {max_chat_chars} characters",
        )
    if "\x00" in text:
        raise MessageError(ERR_BAD_FIELD, "text must not contain NUL")
    return text


def sanitize_filename(
    value: object,
    *,
    max_chars: int = MAX_FILENAME_CHARS,
) -> str:
    """Return a safe display/download filename.

    The server never uses this value as a path; it stores files under the
    transfer id.  The client uses it for the final download name.
    """

    if not isinstance(value, str):
        raise MessageError(ERR_BAD_FIELD, "filename must be a string")

    name = value.replace("\\", "/").rsplit("/", 1)[-1].strip()
    name = _INVALID_FILENAME_CHARS_RE.sub("_", name).strip(" .")
    if not name or name in {".", ".."}:
        name = "download"

    stem = name.split(".", 1)[0]
    if stem.upper() in _RESERVED_WINDOWS_NAMES:
        name = f"_{name}"

    if len(name) > max_chars:
        base, dot, suffix = name.rpartition(".")
        if dot and len(suffix) <= 10:
            keep = max(1, max_chars - len(suffix) - 1)
            name = f"{base[:keep]}.{suffix}"
        else:
            name = name[:max_chars]

    return name or "download"


def validate_transfer_id(value: object) -> str:
    if not isinstance(value, str) or _TRANSFER_ID_RE.fullmatch(value) is None:
        raise MessageError(
            ERR_BAD_FIELD,
            "transfer_id must be 32 lowercase hex characters",
        )
    return value


def validate_sha256(value: object) -> str:
    if not isinstance(value, str) or _SHA256_RE.fullmatch(value) is None:
        raise MessageError(
            ERR_BAD_FIELD,
            "sha256 must be 64 lowercase hex characters",
        )
    return value


def _require_int(
    header: Mapping[str, Any],
    field: str,
    *,
    minimum: int = 0,
    maximum: int | None = None,
) -> int:
    value = header.get(field)
    if type(value) is not int:
        raise MessageError(ERR_BAD_FIELD, f"{field} must be an integer")
    if value < minimum:
        raise MessageError(ERR_BAD_FIELD, f"{field} must be >= {minimum}")
    if maximum is not None and value > maximum:
        raise MessageError(ERR_TOO_LARGE, f"{field} must be <= {maximum}")
    return value


def validate_file_offer(
    header: Mapping[str, Any],
    *,
    max_file_size: int = MAX_FILE_SIZE,
    max_filename_chars: int = MAX_FILENAME_CHARS,
) -> FileOffer:
    return FileOffer(
        transfer_id=validate_transfer_id(header.get("transfer_id")),
        filename=sanitize_filename(
            header.get("filename"),
            max_chars=max_filename_chars,
        ),
        size=_require_int(header, "size", minimum=0, maximum=max_file_size),
        sha256=validate_sha256(header.get("sha256")),
    )


def validate_file_chunk(
    header: Mapping[str, Any],
    payload: bytes,
    *,
    chunk_size: int = CHUNK_SIZE,
) -> tuple[str, int]:
    transfer_id = validate_transfer_id(header.get("transfer_id"))
    offset = _require_int(header, "offset", minimum=0)
    if not payload:
        raise MessageError(ERR_BAD_FIELD, "file chunk payload is empty")
    if len(payload) > chunk_size:
        raise MessageError(
            ERR_TOO_LARGE,
            f"file chunk exceeds {chunk_size} bytes",
        )
    return transfer_id, offset


def validate_file_complete(header: Mapping[str, Any]) -> str:
    return validate_transfer_id(header.get("transfer_id"))


def validate_file_get(header: Mapping[str, Any]) -> tuple[str, int]:
    transfer_id = validate_transfer_id(header.get("transfer_id"))
    offset = (
        0
        if "offset" not in header
        else _require_int(header, "offset", minimum=0)
    )
    return transfer_id, offset


# ---------------------------------------------------------------------------
# Constructors
# ---------------------------------------------------------------------------


def make_hello(user: str) -> dict[str, Any]:
    return {**_base(MSG_HELLO), "user": user}


def make_welcome(
    *,
    user: str,
    server_time: str,
    users: Iterable[str],
) -> dict[str, Any]:
    return {
        **_base(MSG_WELCOME),
        "user": user,
        "server_time": server_time,
        "users": list(users),
    }


def make_chat(
    *,
    msg_id: str,
    sender: str,
    text: str,
    ts: str,
    seq: int | None = None,
) -> dict[str, Any]:
    header: dict[str, Any] = {
        **_base(MSG_CHAT),
        "msg_id": msg_id,
        "from": sender,
        "text": text,
        "ts": ts,
    }
    if seq is not None:
        header["seq"] = seq
    return header


def make_presence(
    *,
    event: str,
    user: str,
    ts: str,
    seq: int | None = None,
) -> dict[str, Any]:
    if event not in (PRESENCE_JOIN, PRESENCE_LEAVE):
        raise ValueError(f"invalid presence event: {event!r}")
    header: dict[str, Any] = {
        **_base(MSG_PRESENCE),
        "event": event,
        "user": user,
        "ts": ts,
    }
    if seq is not None:
        header["seq"] = seq
    return header


def make_error(
    *,
    code: str,
    detail: str,
    ref: str | None = None,
) -> dict[str, Any]:
    header: dict[str, Any] = {
        **_base(MSG_ERROR),
        "code": code,
        "detail": detail,
    }
    if ref is not None:
        header["ref"] = ref
    return header


def make_pong(
    *,
    client_ts: Any,
    server_time: str,
) -> dict[str, Any]:
    return {
        **_base(MSG_PONG),
        "ts": client_ts,
        "server_time": server_time,
    }


def make_ping(*, ts: Any) -> dict[str, Any]:
    return {**_base(MSG_PING), "ts": ts}


def make_server_shutdown(*, reason: str) -> dict[str, Any]:
    return {**_base(MSG_SERVER_SHUTDOWN), "reason": reason}


def make_file_offer(
    *,
    transfer_id: str,
    filename: str,
    size: int,
    sha256: str,
) -> dict[str, Any]:
    return {
        **_base(MSG_FILE_OFFER),
        "transfer_id": transfer_id,
        "filename": filename,
        "size": size,
        "sha256": sha256,
    }


def make_file_ready(*, transfer_id: str, offset: int) -> dict[str, Any]:
    return {
        **_base(MSG_FILE_READY),
        "transfer_id": transfer_id,
        "offset": offset,
    }


def make_file_chunk(*, transfer_id: str, offset: int) -> dict[str, Any]:
    return {
        **_base(MSG_FILE_CHUNK),
        "transfer_id": transfer_id,
        "offset": offset,
    }


def make_file_complete(*, transfer_id: str) -> dict[str, Any]:
    return {**_base(MSG_FILE_COMPLETE), "transfer_id": transfer_id}


def make_file_stored(*, transfer_id: str, sha256: str) -> dict[str, Any]:
    return {
        **_base(MSG_FILE_STORED),
        "transfer_id": transfer_id,
        "sha256": sha256,
    }


def make_file_available(
    *,
    transfer_id: str,
    sender: str,
    filename: str,
    size: int,
    sha256: str,
    ts: str,
    seq: int | None = None,
) -> dict[str, Any]:
    header: dict[str, Any] = {
        **_base(MSG_FILE_AVAILABLE),
        "transfer_id": transfer_id,
        "from": sender,
        "filename": filename,
        "size": size,
        "sha256": sha256,
        "ts": ts,
    }
    if seq is not None:
        header["seq"] = seq
    return header


def make_file_get(
    *,
    transfer_id: str,
    offset: int = 0,
) -> dict[str, Any]:
    return {
        **_base(MSG_FILE_GET),
        "transfer_id": transfer_id,
        "offset": offset,
    }


def make_file_begin(
    *,
    transfer_id: str,
    filename: str,
    size: int,
    sha256: str,
    offset: int,
) -> dict[str, Any]:
    return {
        **_base(MSG_FILE_BEGIN),
        "transfer_id": transfer_id,
        "filename": filename,
        "size": size,
        "sha256": sha256,
        "offset": offset,
    }


def make_file_end(*, transfer_id: str, sha256: str) -> dict[str, Any]:
    return {
        **_base(MSG_FILE_END),
        "transfer_id": transfer_id,
        "sha256": sha256,
    }
