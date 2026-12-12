"""Threaded client library for the chat server.

The public API is blocking and safe to call from multiple threads::

    client = ChatClient(ClientConfig(port=5000), "alice")
    client.connect()
    client.send_chat("hello")
    result = client.upload_file("photo.jpg")
    path = client.download_file(result.transfer_id)
    client.close()

Incoming chat, presence, and ``file_available`` messages are delivered to
the optional ``on_event`` callback from the reader thread.  Keep that
callback fast: it must not block on the network or wait for another event
from the same client.
"""

from __future__ import annotations

import hashlib
import logging
import os
import queue
import socket
import threading
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable

from .config import ClientConfig
from .messages import (
    ERR_NOT_AUTHENTICATED,
    MSG_ERROR,
    MSG_FILE_BEGIN,
    MSG_FILE_CHUNK,
    MSG_FILE_END,
    MSG_FILE_READY,
    MSG_FILE_STORED,
    MSG_PONG,
    MSG_WELCOME,
    MessageError,
    make_chat,
    make_file_chunk,
    make_file_complete,
    make_file_get,
    make_file_offer,
    make_hello,
    make_ping,
    new_message_id,
    new_transfer_id,
    sanitize_filename,
    utc_now,
)
from .protocol import ProtocolError, recv_frame, send_frame

log = logging.getLogger(__name__)

EventHandler = Callable[[dict[str, Any], bytes], None]


class ClientError(Exception):
    """A local or server-reported client failure."""

    def __init__(self, code: str, detail: str) -> None:
        super().__init__(detail)
        self.code = code
        self.detail = detail


@dataclass(frozen=True, slots=True)
class UploadResult:
    transfer_id: str
    sha256: str
    size: int


@dataclass(slots=True)
class _Upload:
    path: Path
    size: int
    sha256: str
    ready: threading.Event = field(default_factory=threading.Event)
    stored: threading.Event = field(default_factory=threading.Event)
    error: ClientError | None = None
    ready_offset: int = 0
    stored_sha256: str = ""


@dataclass(slots=True)
class _Download:
    dest_dir: Path
    requested_name: str | None
    offset: int
    begin: threading.Event = field(default_factory=threading.Event)
    done: threading.Event = field(default_factory=threading.Event)
    lock: threading.Lock = field(default_factory=threading.Lock)
    error: ClientError | None = None
    result: Path | None = None
    filename: str = ""
    size: int = 0
    sha256: str = ""
    received: int = 0
    hasher: Any = None
    handle: Any = None
    part_path: Path | None = None


def _sha256_file(path: Path) -> str:
    hasher = hashlib.sha256()
    with path.open("rb") as handle:
        while True:
            block = handle.read(1024 * 1024)
            if not block:
                break
            hasher.update(block)
    return hasher.hexdigest()


def _unique_path(directory: Path, filename: str) -> Path:
    path = directory / filename
    if not path.exists():
        return path

    stem = path.stem
    suffix = path.suffix
    counter = 1
    while True:
        candidate = directory / f"{stem} ({counter}){suffix}"
        if not candidate.exists():
            return candidate
        counter += 1


def _resume_name(filename: str, offset: int) -> str:
    path = Path(filename)
    return f"{path.stem}.from-{offset}{path.suffix}"


class ChatClient:
    """One connection to the chat server, with upload and download helpers."""

    def __init__(
        self,
        config: ClientConfig | None = None,
        username: str = "",
        *,
        on_event: EventHandler | None = None,
        on_close: Callable[[ClientError], None] | None = None,
    ) -> None:
        self.config = config or ClientConfig()
        self.username = username
        self.on_event = on_event
        self.on_close = on_close
        self.conn: socket.socket | None = None
        self.welcome: dict[str, Any] | None = None

        self._lock = threading.RLock()
        self._closed = threading.Event()
        self._intentional_close = False
        self._close_notified = False
        self._send_queue: queue.Queue[
            tuple[dict[str, Any], bytes] | None
        ] = queue.Queue(maxsize=self.config.send_queue_maxsize)
        self._welcome_event = threading.Event()
        self._handshake_error: ClientError | None = None
        self._uploads: dict[str, _Upload] = {}
        self._downloads: dict[str, _Download] = {}
        self._ignored_downloads: dict[str, None] = {}
        self._last_pong: dict[str, Any] | None = None
        self._reader: threading.Thread | None = None
        self._writer: threading.Thread | None = None

    # ------------------------------------------------------------------
    # Lifecycle
    # ------------------------------------------------------------------

    @property
    def connected(self) -> bool:
        return not self._closed.is_set() and self._welcome_event.is_set()

    def connect(self, timeout: float | None = None) -> dict[str, Any]:
        """Connect, complete the handshake, and return the welcome header."""

        if self.conn is not None:
            raise RuntimeError("client is already connected")
        if self._closed.is_set():
            raise RuntimeError("client has already been closed")
        if not self.username:
            raise ClientError("bad_field", "a username is required")

        wait = timeout or self.config.socket_timeout
        try:
            conn = socket.create_connection(
                (self.config.host, self.config.port),
                timeout=wait,
            )
        except OSError as exc:
            raise ClientError("connect_failed", str(exc)) from exc

        try:
            conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            conn.settimeout(self.config.socket_timeout)
        except OSError:
            conn.close()
            raise

        self.conn = conn
        self._writer = threading.Thread(
            target=self._write_loop,
            name=f"client-writer-{self.username}",
            daemon=True,
        )
        self._reader = threading.Thread(
            target=self._read_loop,
            name=f"client-reader-{self.username}",
            daemon=True,
        )
        self._writer.start()
        self._reader.start()

        self._enqueue(make_hello(self.username))
        if not self._welcome_event.wait(wait):
            self.close()
            raise ClientError("timeout", "handshake timed out")
        if self._handshake_error is not None:
            error = self._handshake_error
            self.close()
            raise error

        return self.welcome or {}

    def close(self) -> None:
        """Stop the worker threads and close the socket."""

        if self._closed.is_set():
            return
        with self._lock:
            self._intentional_close = True
        self._closed.set()
        self._abort_connection()

        current = threading.current_thread()
        for thread in (self._reader, self._writer):
            if (
                thread is not None
                and thread is not current
                and thread.is_alive()
            ):
                thread.join(timeout=2.0)

        self._fail_all(ClientError("connection_lost", "client closed"))

    def _abort_connection(self) -> None:
        """Wake both worker threads and close the socket."""

        try:
            self._send_queue.put_nowait(None)
        except queue.Full:
            pass

        conn = self.conn
        if conn is None:
            return
        try:
            conn.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
        try:
            conn.close()
        except OSError:
            pass

    # ------------------------------------------------------------------
    # Chat and presence
    # ------------------------------------------------------------------

    def send_chat(self, text: str) -> None:
        if self._handshake_error is not None:
            raise self._handshake_error
        if not self.welcome:
            raise ClientError(ERR_NOT_AUTHENTICATED, "not connected")
        if not isinstance(text, str) or not text.strip():
            raise ClientError("bad_field", "text must be a non-empty string")
        if len(text) > self.config.max_chat_chars:
            raise ClientError(
                "too_large",
                f"text exceeds {self.config.max_chat_chars} characters",
            )

        self._enqueue(
            make_chat(
                msg_id=new_message_id(),
                sender=self.username,
                text=text,
                ts=utc_now(),
            )
        )

    def ping(self, timeout: float = 5.0) -> dict[str, Any]:
        """Send a ping and wait for the matching pong."""

        if not self.welcome:
            raise ClientError(ERR_NOT_AUTHENTICATED, "not connected")
        client_ts = int(time.time() * 1000)
        self._enqueue(make_ping(ts=client_ts))

        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            with self._lock:
                pong = self._last_pong
            if pong is not None and pong.get("ts") == client_ts:
                return pong
            time.sleep(0.01)
        raise ClientError("timeout", "pong not received")

    # ------------------------------------------------------------------
    # Uploads
    # ------------------------------------------------------------------

    def upload_file(
        self,
        path: str | Path,
        *,
        timeout: float | None = None,
    ) -> UploadResult:
        """Upload one file and wait until the server has stored it."""

        if not self.welcome:
            raise ClientError(ERR_NOT_AUTHENTICATED, "not connected")

        source = Path(path).expanduser()
        if not source.is_file():
            raise ClientError("bad_field", f"not a regular file: {source}")

        size = source.stat().st_size
        if size > self.config.max_file_size:
            raise ClientError(
                "too_large",
                f"file exceeds {self.config.max_file_size} bytes",
            )

        wait = timeout or self.config.socket_timeout
        sha256 = _sha256_file(source)
        transfer_id = new_transfer_id()
        upload = _Upload(path=source, size=size, sha256=sha256)

        with self._lock:
            self._uploads[transfer_id] = upload
        try:
            self._enqueue(
                make_file_offer(
                    transfer_id=transfer_id,
                    filename=source.name,
                    size=size,
                    sha256=sha256,
                )
            )

            if not upload.ready.wait(wait):
                raise ClientError("timeout", "server did not accept the offer")
            if upload.error is not None:
                raise upload.error
            if upload.ready_offset != 0:
                raise ClientError(
                    "bad_field",
                    "the server requested an unsupported upload offset",
                )

            with source.open("rb") as handle:
                position = 0
                while True:
                    block = handle.read(self.config.chunk_size)
                    if not block:
                        break
                    self._enqueue_wait(
                        make_file_chunk(
                            transfer_id=transfer_id,
                            offset=position,
                        ),
                        block,
                        timeout=wait,
                    )
                    position += len(block)

            self._enqueue(make_file_complete(transfer_id=transfer_id))
            if not upload.stored.wait(wait):
                raise ClientError("timeout", "server did not confirm the upload")
            if upload.error is not None:
                raise upload.error

            return UploadResult(
                transfer_id=transfer_id,
                sha256=upload.stored_sha256 or sha256,
                size=size,
            )
        finally:
            with self._lock:
                self._uploads.pop(transfer_id, None)

    # ------------------------------------------------------------------
    # Downloads
    # ------------------------------------------------------------------

    def download_file(
        self,
        transfer_id: str,
        *,
        dest_dir: str | Path | None = None,
        filename: str | None = None,
        offset: int = 0,
        timeout: float | None = None,
    ) -> Path:
        """Download a stored file (or a suffix of it) and return its path.

        With ``offset`` greater than zero only the byte range
        ``[offset, size)`` is transferred; the result is saved under a
        name such as ``report.from-1024.pdf``.
        """

        if not self.welcome:
            raise ClientError(ERR_NOT_AUTHENTICATED, "not connected")
        if not isinstance(offset, int) or offset < 0:
            raise ClientError("bad_field", "offset must be a non-negative integer")

        target_dir = Path(dest_dir or self.config.download_dir).expanduser()
        try:
            target_dir.mkdir(parents=True, exist_ok=True)
        except OSError as exc:
            raise ClientError("internal", f"cannot create {target_dir}: {exc}") from exc

        download = _Download(
            dest_dir=target_dir,
            requested_name=filename,
            offset=offset,
        )
        with self._lock:
            if transfer_id in self._downloads:
                raise ClientError(
                    "busy",
                    "a download for this transfer is already pending",
                )
            self._ignored_downloads.pop(transfer_id, None)
            self._downloads[transfer_id] = download
        try:
            self._enqueue(
                make_file_get(transfer_id=transfer_id, offset=offset)
            )
            wait = timeout or self.config.socket_timeout
            if not download.done.wait(wait):
                raise ClientError("timeout", "download did not complete")
            if download.error is not None:
                raise download.error
            if download.result is None:
                raise ClientError("internal", "download finished without a file")
            return download.result
        finally:
            with self._lock:
                self._downloads.pop(transfer_id, None)
                # Keep a small history so frames that were already in flight
                # when the download timed out or was abandoned are ignored
                # instead of surfacing as UI events.
                self._ignored_downloads[transfer_id] = None
                while len(self._ignored_downloads) > 64:
                    self._ignored_downloads.pop(
                        next(iter(self._ignored_downloads))
                    )
            self._close_download_files(download)

    # ------------------------------------------------------------------
    # Reader thread
    # ------------------------------------------------------------------

    def _read_loop(self) -> None:
        try:
            while not self._closed.is_set():
                header, payload = recv_frame(self.conn)  # type: ignore[arg-type]
                self._dispatch(header, payload)
        except (OSError, ProtocolError) as exc:
            if not self._closed.is_set():
                log.warning("client reader stopped: %s", exc)
        except Exception:
            log.exception("unexpected client reader error")
        finally:
            self._closed.set()
            self._abort_connection()
            self._fail_all(ClientError("connection_lost", "connection closed"))

    def _dispatch(self, header: dict[str, Any], payload: bytes) -> None:
        msg_type = header.get("type")

        if msg_type == MSG_WELCOME:
            self.welcome = header
            self._welcome_event.set()
            return

        if msg_type == MSG_PONG:
            with self._lock:
                self._last_pong = header
            return

        if msg_type == MSG_ERROR:
            error = ClientError(
                str(header.get("code") or "error"),
                str(header.get("detail") or ""),
            )
            ref = header.get("ref")
            if isinstance(ref, str):
                if self._fail_pending(ref, error):
                    return
                with self._lock:
                    ignored = ref in self._ignored_downloads
                if ignored:
                    return
            if not self._welcome_event.is_set():
                self._handshake_error = error
                self._welcome_event.set()
                return
            self._emit(header, payload)
            return

        if msg_type == MSG_FILE_READY:
            self._handle_ready(header)
        elif msg_type == MSG_FILE_STORED:
            self._handle_stored(header)
        elif msg_type == MSG_FILE_BEGIN:
            self._handle_begin(header)
        elif msg_type == MSG_FILE_CHUNK:
            self._handle_chunk(header, payload)
        elif msg_type == MSG_FILE_END:
            self._handle_end(header)
        else:
            self._emit(header, payload)

    def _emit(self, header: dict[str, Any], payload: bytes) -> None:
        if self.on_event is None:
            return
        try:
            self.on_event(header, payload)
        except Exception:
            log.exception("on_event callback failed")

    def _handle_ready(self, header: dict[str, Any]) -> None:
        transfer_id = header.get("transfer_id")
        with self._lock:
            upload = self._uploads.get(transfer_id) if isinstance(transfer_id, str) else None
        if upload is None:
            return
        offset = header.get("offset", 0)
        upload.ready_offset = offset if type(offset) is int else 0
        upload.ready.set()

    def _handle_stored(self, header: dict[str, Any]) -> None:
        transfer_id = header.get("transfer_id")
        with self._lock:
            upload = self._uploads.get(transfer_id) if isinstance(transfer_id, str) else None
        if upload is None:
            return
        digest = header.get("sha256")
        if isinstance(digest, str):
            upload.stored_sha256 = digest
        upload.stored.set()

    def _handle_begin(self, header: dict[str, Any]) -> None:
        transfer_id = header.get("transfer_id")
        with self._lock:
            download = self._downloads.get(transfer_id) if isinstance(transfer_id, str) else None
        if download is None:
            log.debug("ignoring file_begin for unknown transfer %r", transfer_id)
            return

        try:
            filename = sanitize_filename(header.get("filename"))
            size = header["size"]
            sha256 = header["sha256"]
            offset = header["offset"]
            if type(size) is not int or type(offset) is not int:
                raise ValueError("size and offset must be integers")
            if not isinstance(sha256, str):
                raise ValueError("sha256 must be a string")
            if offset != download.offset:
                raise ValueError(
                    f"server resumed at {offset}, expected {download.offset}"
                )
        except (KeyError, ValueError, MessageError) as exc:
            self._fail_download(
                download,
                ClientError("bad_frame", f"invalid file_begin: {exc}"),
            )
            return

        part_path = download.dest_dir / f".{transfer_id}.part"
        try:
            handle = part_path.open("wb")
        except OSError as exc:
            self._fail_download(
                download,
                ClientError("internal", f"cannot create {part_path}: {exc}"),
            )
            return

        with download.lock:
            download.filename = filename
            download.size = size
            download.sha256 = sha256
            download.received = offset
            download.hasher = hashlib.sha256()
            download.handle = handle
            download.part_path = part_path
        download.begin.set()

    def _handle_chunk(self, header: dict[str, Any], payload: bytes) -> None:
        transfer_id = header.get("transfer_id")
        with self._lock:
            download = self._downloads.get(transfer_id) if isinstance(transfer_id, str) else None
        if download is None:
            return

        failure: ClientError | None = None
        with download.lock:
            if download.handle is None or download.error is not None:
                return
            offset = header.get("offset")
            if type(offset) is not int or offset != download.received:
                failure = ClientError("bad_frame", "non-contiguous file chunk")
            elif download.received + len(payload) > download.size:
                failure = ClientError("bad_frame", "chunk exceeds declared size")
            else:
                try:
                    download.handle.write(payload)
                    download.hasher.update(payload)
                    download.received += len(payload)
                except OSError as exc:
                    failure = ClientError(
                        "internal",
                        f"cannot write download: {exc}",
                    )

        if failure is not None:
            self._fail_download(download, failure)

    def _handle_end(self, header: dict[str, Any]) -> None:
        transfer_id = header.get("transfer_id")
        with self._lock:
            download = self._downloads.get(transfer_id) if isinstance(transfer_id, str) else None
        if download is None:
            return

        with download.lock:
            if download.error is not None:
                return
            handle = download.handle
            download.handle = None
            received = download.received
            hasher = download.hasher
            expected_size = download.size
            expected_sha = download.sha256
            offset = download.offset
            filename = download.filename
            requested = download.requested_name
            part_path = download.part_path
            dest_dir = download.dest_dir

        failure: ClientError | None = None
        final: Path | None = None

        try:
            if handle is not None:
                handle.close()
            if header.get("sha256") != expected_sha:
                raise ClientError("hash_mismatch", "server reported a different hash")
            if received != expected_size:
                raise ClientError(
                    "bad_frame",
                    f"received {received} of {expected_size} bytes",
                )
            if offset == 0 and hasher.hexdigest() != expected_sha:
                raise ClientError("hash_mismatch", "downloaded file hash mismatch")

            name = sanitize_filename(requested) if requested else filename
            if offset:
                name = _resume_name(name, offset)
            if part_path is None:
                raise ClientError("internal", "missing temporary download file")

            final = _unique_path(dest_dir, name)
            os.replace(part_path, final)
        except ClientError as exc:
            failure = exc
        except OSError as exc:
            failure = ClientError("internal", f"cannot finish download: {exc}")

        if failure is not None:
            self._fail_download(download, failure)
            return

        download.result = final
        download.done.set()

    def _fail_download(self, download: _Download, error: ClientError) -> None:
        with download.lock:
            download.error = error
        self._close_download_files(download)
        download.done.set()

    def _close_download_files(self, download: _Download) -> None:
        """Close and remove any temporary files owned by a download."""

        with download.lock:
            handle = download.handle
            download.handle = None
            part_path = download.part_path

        if handle is not None:
            try:
                handle.close()
            except OSError:
                pass
        if part_path is not None:
            try:
                part_path.unlink(missing_ok=True)
            except OSError:
                pass

    def _fail_pending(self, ref: str, error: ClientError) -> bool:
        with self._lock:
            upload = self._uploads.get(ref)
            download = self._downloads.get(ref)

        if upload is not None:
            upload.error = error
            upload.ready.set()
            upload.stored.set()
            return True

        if download is not None:
            self._fail_download(download, error)
            return True

        return False

    def _fail_all(self, error: ClientError) -> None:
        with self._lock:
            uploads = list(self._uploads.values())
            downloads = list(self._downloads.values())

        for upload in uploads:
            upload.error = error
            upload.ready.set()
            upload.stored.set()

        for download in downloads:
            self._fail_download(download, error)

        if not self._welcome_event.is_set():
            self._handshake_error = error
            self._welcome_event.set()

        self._notify_close(error)

    def _notify_close(self, error: ClientError) -> None:
        with self._lock:
            if self._close_notified or self._intentional_close:
                return
            self._close_notified = True
            callback = self.on_close

        if callback is not None:
            try:
                callback(error)
            except Exception:
                log.exception("on_close callback failed")

    # ------------------------------------------------------------------
    # Writer thread
    # ------------------------------------------------------------------

    def _write_loop(self) -> None:
        try:
            while True:
                item = self._send_queue.get()
                if item is None:
                    break
                header, payload = item
                send_frame(self.conn, header, payload)  # type: ignore[arg-type]
        except (OSError, ProtocolError) as exc:
            if not self._closed.is_set():
                log.warning("client writer stopped: %s", exc)
        except Exception:
            log.exception("unexpected client writer error")
        finally:
            self._closed.set()
            self._abort_connection()
            self._fail_all(ClientError("connection_lost", "connection closed"))

    def _enqueue(
        self,
        header: dict[str, Any],
        payload: bytes = b"",
    ) -> None:
        if self._closed.is_set():
            raise ClientError("connection_lost", "client is closed")
        try:
            self._send_queue.put_nowait((header, payload))
        except queue.Full:
            raise ClientError("slow_consumer", "outgoing queue is full")

    def _enqueue_wait(
        self,
        header: dict[str, Any],
        payload: bytes = b"",
        *,
        timeout: float | None = None,
    ) -> None:
        if self._closed.is_set():
            raise ClientError("connection_lost", "client is closed")
        try:
            self._send_queue.put(
                (header, payload),
                timeout=timeout or self.config.socket_timeout,
            )
        except queue.Full:
            raise ClientError("slow_consumer", "outgoing queue is full")
