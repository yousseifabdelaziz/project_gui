"""Length-prefixed frame codec for the chat protocol.

Wire format (all integers are unsigned and big-endian)::

    +-----------+-----------+----------------------+------------------+
    | hlen: u32 | plen: u32 | header (UTF-8 JSON)  | payload (bytes)  |
    +-----------+-----------+----------------------+------------------+

``hlen`` is the byte length of the JSON header and ``plen`` is the byte
length of the binary payload.  Both are bounded by the limits in
:mod:`chat.config`, so a hostile peer cannot make the receiver allocate an
unbounded amount of memory.

The codec never assumes that one ``recv`` returns one message:
:func:`recv_exact` loops until it has read the requested number of bytes.
"""

from __future__ import annotations

import json
import socket
import struct
from typing import Any, Final

from .config import MAX_HEADER_BYTES, MAX_PAYLOAD_BYTES, PROTOCOL_VERSION

__all__ = [
    "ProtocolError",
    "PREFIX",
    "PREFIX_SIZE",
    "MAX_FRAME_BYTES",
    "recv_exact",
    "recv_frame",
    "encode_frame",
    "send_frame",
]

#: Two unsigned 32-bit values: (header length, payload length).
PREFIX: Final = struct.Struct("!II")
PREFIX_SIZE: Final = PREFIX.size
MAX_FRAME_BYTES: Final = PREFIX_SIZE + MAX_HEADER_BYTES + MAX_PAYLOAD_BYTES


class ProtocolError(Exception):
    """Raised when a frame cannot be decoded or encoded safely."""

    def __init__(self, message: str, code: str = "bad_frame") -> None:
        super().__init__(message)
        self.code = code


def _validate_header(header: object) -> dict[str, Any]:
    """Validate the fields every frame header must contain."""

    if not isinstance(header, dict):
        raise ProtocolError("header must be a JSON object", code="bad_type")

    version = header.get("v")
    if type(version) is not int or version != PROTOCOL_VERSION:
        raise ProtocolError(
            f"unsupported protocol version {version!r}",
            code="bad_frame",
        )

    message_type = header.get("type")
    if not isinstance(message_type, str) or not message_type:
        raise ProtocolError(
            "header.type must be a non-empty string",
            code="bad_type",
        )

    return header


def recv_exact(sock: socket.socket, n: int) -> bytes:
    """Read exactly *n* bytes from *sock*.

    A single ``recv`` may return fewer bytes than requested, so this helper
    loops until the buffer is full.  It raises :class:`ConnectionError` if
    the peer closes the connection before all bytes arrive.
    """

    if n < 0:
        raise ValueError("n must be non-negative")
    if n == 0:
        return b""

    buf = bytearray(n)
    view = memoryview(buf)
    received = 0
    while received < n:
        chunk = sock.recv_into(view[received:], n - received)
        if chunk == 0:
            raise ConnectionError("peer closed the connection")
        received += chunk

    return bytes(buf)


def recv_frame(sock: socket.socket) -> tuple[dict[str, Any], bytes]:
    """Read and validate one frame from *sock*.

    Returns ``(header, payload)``.  Raises :class:`ProtocolError` for
    malformed headers or out-of-range lengths, and :class:`ConnectionError`
    if the peer closes the connection in the middle of a frame.
    """

    raw_prefix = recv_exact(sock, PREFIX_SIZE)
    header_len, payload_len = PREFIX.unpack(raw_prefix)

    if not 0 < header_len <= MAX_HEADER_BYTES:
        raise ProtocolError(
            f"header length {header_len} outside 1..{MAX_HEADER_BYTES}"
        )
    if payload_len > MAX_PAYLOAD_BYTES:
        raise ProtocolError(
            f"payload length {payload_len} exceeds {MAX_PAYLOAD_BYTES}"
        )

    raw_header = recv_exact(sock, header_len)
    try:
        header = json.loads(raw_header.decode("utf-8"))
    except UnicodeDecodeError as exc:
        raise ProtocolError(
            "header is not valid UTF-8", code="bad_json"
        ) from exc
    except json.JSONDecodeError as exc:
        raise ProtocolError(
            f"header is not valid JSON: {exc.msg}", code="bad_json"
        ) from exc

    header = _validate_header(header)
    payload = recv_exact(sock, payload_len) if payload_len else b""
    return header, payload


def encode_frame(header: dict[str, Any], payload: bytes = b"") -> bytes:
    """Serialize one frame to bytes.

    Kept separate from :func:`send_frame` so tests can exercise the codec
    without opening a socket.
    """

    if not isinstance(payload, (bytes, bytearray, memoryview)):
        raise TypeError("payload must be bytes-like")
    payload = bytes(payload)

    header = _validate_header(header)
    header_bytes = json.dumps(
        header,
        ensure_ascii=False,
        separators=(",", ":"),
        allow_nan=False,
    ).encode("utf-8")

    if not 0 < len(header_bytes) <= MAX_HEADER_BYTES:
        raise ProtocolError(
            f"header length {len(header_bytes)} outside 1..{MAX_HEADER_BYTES}"
        )
    if len(payload) > MAX_PAYLOAD_BYTES:
        raise ProtocolError(
            f"payload length {len(payload)} exceeds {MAX_PAYLOAD_BYTES}"
        )

    return PREFIX.pack(len(header_bytes), len(payload)) + header_bytes + payload


def send_frame(
    sock: socket.socket,
    header: dict[str, Any],
    payload: bytes = b"",
) -> None:
    """Serialize and send one frame.

    Only the session's writer thread should call this function.  Other
    threads must enqueue frames instead, so bytes from two frames never
    interleave on the wire.
    """

    sock.sendall(encode_frame(header, payload))
