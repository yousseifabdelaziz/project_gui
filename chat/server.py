"""Threaded TCP chat server: accept loop, sessions, and message dispatch."""

from __future__ import annotations

import argparse
import itertools
import logging
import queue
import socket
import threading
import time
from pathlib import Path
from typing import Any

from .config import (
    DEFAULT_PORT,
    DEFAULT_SERVER_HOST,
    DEFAULT_SPOOL_DIR,
    MAX_CLIENTS,
    ServerConfig,
)
from .files import FileMeta, FileStore, FileStoreError
from .hub import Hub
from .messages import (
    ERR_BAD_FIELD,
    ERR_BUSY,
    ERR_INTERNAL,
    ERR_NAME_TAKEN,
    ERR_NOT_AUTHENTICATED,
    ERR_NOT_FOUND,
    MSG_CHAT,
    MSG_FILE_CHUNK,
    MSG_FILE_COMPLETE,
    MSG_FILE_GET,
    MSG_FILE_OFFER,
    MSG_HELLO,
    MSG_PING,
    PRESENCE_JOIN,
    PRESENCE_LEAVE,
    MessageError,
    make_chat,
    make_error,
    make_file_available,
    make_file_begin,
    make_file_chunk,
    make_file_end,
    make_file_ready,
    make_file_stored,
    make_pong,
    make_presence,
    make_welcome,
    new_message_id,
    utc_now,
    validate_chat,
    validate_file_chunk,
    validate_file_complete,
    validate_file_get,
    validate_file_offer,
    validate_hello,
)
from .protocol import ProtocolError, recv_frame, send_frame

log = logging.getLogger(__name__)
_CLIENT_IDS = itertools.count(1)


class ClientSession:
    """One connected client and its reader/writer threads.

    ``close(graceful=True)`` lets the writer drain already-queued frames
    (for example a final ``error`` reply) before the socket is closed.
    Forceful close is used for dead, stalled, or slow clients.
    """

    def __init__(
        self,
        server: ChatServer,
        conn: socket.socket,
        addr: tuple[str, int],
    ) -> None:
        self.client_id = next(_CLIENT_IDS)
        self.server = server
        self.conn = conn
        self.addr = addr
        self.username: str | None = None
        self.authenticated = False
        self.last_seen = time.monotonic()
        self.connected_at = self.last_seen
        self.closed = threading.Event()
        self._closing = threading.Event()
        self._close_lock = threading.Lock()
        self.send_queue: queue.Queue[
            tuple[dict[str, Any], bytes] | None
        ] = queue.Queue(maxsize=server.config.send_queue_maxsize)
        self.download_queue: queue.Queue[
            tuple[str, int] | None
        ] = queue.Queue(maxsize=server.config.download_queue_maxsize)
        self._download_lock = threading.Lock()
        self._reserved_downloads = 0
        self._reader = threading.Thread(
            target=self._read_loop,
            name=f"reader-{self.client_id}",
            daemon=True,
        )
        self._writer = threading.Thread(
            target=self._write_loop,
            name=f"writer-{self.client_id}",
            daemon=True,
        )
        self._downloader = threading.Thread(
            target=self._download_loop,
            name=f"downloader-{self.client_id}",
            daemon=True,
        )

    @property
    def closing(self) -> bool:
        return self._closing.is_set()

    def reserve_download(self, limit: int) -> bool:
        """Reserve one of the client's limited concurrent download slots."""

        with self._download_lock:
            if self._reserved_downloads >= limit:
                return False
            self._reserved_downloads += 1
            return True

    def release_download(self) -> None:
        with self._download_lock:
            if self._reserved_downloads > 0:
                self._reserved_downloads -= 1

    def start(self) -> None:
        self._writer.start()
        self._downloader.start()
        self._reader.start()

    def join(self, timeout: float = 2.0) -> None:
        current = threading.current_thread()
        for thread in (self._reader, self._writer, self._downloader):
            if thread is not current and thread.is_alive():
                thread.join(timeout)

    def enqueue(self, header: dict[str, Any], payload: bytes = b"") -> bool:
        if self.closed.is_set():
            return False
        try:
            self.send_queue.put_nowait((header, payload))
            return True
        except queue.Full:
            self.close("slow consumer")
            return False

    def enqueue_wait(
        self,
        header: dict[str, Any],
        payload: bytes = b"",
        timeout: float | None = None,
    ) -> bool:
        if self.closed.is_set() or self._closing.is_set():
            return False
        if timeout is None:
            timeout = self.server.config.slow_consumer_timeout
        try:
            self.send_queue.put((header, payload), timeout=timeout)
            return True
        except queue.Full:
            self.close("slow consumer")
            return False

    def send_error(
        self,
        code: str,
        detail: str,
        *,
        ref: str | None = None,
    ) -> None:
        self.enqueue(make_error(code=code, detail=detail, ref=ref))

    def close(self, reason: str, *, graceful: bool = False) -> None:
        with self._close_lock:
            if self.closed.is_set():
                return

            if self._closing.is_set():
                if graceful:
                    return
                self._force_close_locked(reason)
                return

            self._closing.set()
            self.server.hub.remove(self)
            try:
                self.download_queue.put_nowait(None)
            except queue.Full:
                pass

            # Stop reading, but leave the write side open so a final error
            # frame can be flushed by the writer thread.
            try:
                self.conn.shutdown(socket.SHUT_RD)
            except OSError:
                pass

            if graceful:
                try:
                    self.send_queue.put_nowait(None)
                    log.info(
                        "client %s (%s) closing gracefully: %s",
                        self.client_id,
                        self.username or "-",
                        reason,
                    )
                    return
                except queue.Full:
                    pass

            self._force_close_locked(reason)

    def _force_close(self, reason: str) -> None:
        with self._close_lock:
            self._force_close_locked(reason)

    def _force_close_locked(self, reason: str) -> None:
        if self.closed.is_set():
            return

        self.closed.set()
        self._closing.set()
        self.server.hub.remove(self)
        try:
            self.download_queue.put_nowait(None)
        except queue.Full:
            pass

        try:
            self.server.files.abort_owner(
                self.client_id,
                reason=f"client disconnected: {reason}",
            )
        except Exception:
            log.exception(
                "could not abort uploads for client %s",
                self.client_id,
            )

        if self.authenticated and self.username is not None:
            try:
                self.server.hub.broadcast(
                    make_presence(
                        event=PRESENCE_LEAVE,
                        user=self.username,
                        ts=utc_now(),
                    )
                )
            except Exception:
                log.exception(
                    "failed to announce leave for %s",
                    self.username,
                )

        try:
            self.conn.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
        try:
            self.conn.close()
        except OSError:
            pass

        try:
            self.send_queue.put_nowait(None)
        except queue.Full:
            pass

        log.info(
            "client %s (%s) disconnected: %s",
            self.client_id,
            self.username or "-",
            reason,
        )

    def _read_loop(self) -> None:
        try:
            while not self.closed.is_set() and not self._closing.is_set():
                header, payload = recv_frame(self.conn)
                self.last_seen = time.monotonic()
                self.server.dispatch(self, header, payload)
        except ProtocolError as exc:
            if not self._closing.is_set():
                self.send_error(exc.code, str(exc))
                self.close(f"protocol error: {exc}", graceful=True)
        except OSError as exc:
            if not self._closing.is_set():
                self.close(f"reader: {exc}")
        except Exception:
            log.exception(
                "unexpected reader error for client %s",
                self.client_id,
            )
            if not self._closing.is_set():
                self.send_error(ERR_INTERNAL, "internal server error")
                self.close("internal error", graceful=True)
        finally:
            if not self._closing.is_set():
                self.close("reader stopped")

    def _write_loop(self) -> None:
        try:
            while not self.closed.is_set():
                try:
                    item = self.send_queue.get(timeout=0.5)
                except queue.Empty:
                    continue
                if item is None:
                    break
                header, payload = item
                send_frame(self.conn, header, payload)
        except OSError as exc:
            self._force_close(f"writer: {exc}")
        except Exception:
            log.exception(
                "unexpected writer error for client %s",
                self.client_id,
            )
            self._force_close("writer error")
        finally:
            self._force_close("writer stopped")

    def _download_loop(self) -> None:
        while not self.closed.is_set() and not self._closing.is_set():
            try:
                job = self.download_queue.get(timeout=0.5)
            except queue.Empty:
                continue
            if job is None:
                break
            transfer_id, offset = job
            try:
                self.server.stream_file(self, transfer_id, offset)
            except Exception:
                log.exception(
                    "file download failed for client %s",
                    self.client_id,
                )
                self.send_error(
                    ERR_INTERNAL,
                    "file download failed",
                    ref=transfer_id,
                )
            finally:
                self.release_download()
        log.debug("download loop stopped for client %s", self.client_id)


class ChatServer:
    """Listening socket, accept loop, reaper, and message handlers."""

    def __init__(self, config: ServerConfig | None = None) -> None:
        self.config = config or ServerConfig()
        self.hub = Hub()
        self.files = FileStore(self.config)
        self.address: tuple[str, int] | None = None
        self._listener: socket.socket | None = None
        self._stop = threading.Event()
        self._shutdown_lock = threading.Lock()
        self._accept_thread: threading.Thread | None = None
        self._reaper_thread: threading.Thread | None = None

    def start(self) -> tuple[str, int]:
        if self._listener is not None:
            raise RuntimeError("server is already running")
        if self._stop.is_set():
            raise RuntimeError("server has already been shut down")

        listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        try:
            listener.bind((self.config.host, self.config.port))
            listener.listen(max(1, self.config.max_clients))
            listener.settimeout(0.5)
        except OSError:
            listener.close()
            raise

        self._listener = listener
        self.address = listener.getsockname()
        self._accept_thread = threading.Thread(
            target=self._accept_loop,
            name="chat-accept",
            daemon=True,
        )
        self._accept_thread.start()
        self._reaper_thread = threading.Thread(
            target=self._reaper_loop,
            name="chat-reaper",
            daemon=True,
        )
        self._reaper_thread.start()

        log.info(
            "chat server listening on %s:%s",
            self.address[0],
            self.address[1],
        )
        return self.address

    def serve_forever(self) -> None:
        if self._listener is None:
            self.start()
        try:
            while not self._stop.wait(0.5):
                pass
        except KeyboardInterrupt:
            log.info("keyboard interrupt received")
        finally:
            self.shutdown()

    def shutdown(self) -> None:
        with self._shutdown_lock:
            if self._stop.is_set():
                return
            self._stop.set()

            listener = self._listener
            self._listener = None
            sessions = self.hub.snapshot()

            if listener is not None:
                try:
                    listener.close()
                except OSError:
                    pass

            for session in sessions:
                session.close("server shutdown")

            for thread in (self._accept_thread, self._reaper_thread):
                if thread is not None and thread is not threading.current_thread():
                    thread.join(timeout=2.0)

            for session in sessions:
                session.join(timeout=2.0)

            self.files.shutdown()
            log.info("chat server stopped")

    def _accept_loop(self) -> None:
        listener = self._listener
        if listener is None:
            return

        while not self._stop.is_set():
            try:
                conn, addr = listener.accept()
            except socket.timeout:
                continue
            except OSError as exc:
                if self._stop.is_set():
                    break
                log.warning("accept failed: %s", exc)
                continue

            try:
                conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                conn.settimeout(self.config.socket_timeout)
            except OSError as exc:
                log.warning("could not configure connection from %s: %s", addr, exc)
                conn.close()
                continue

            session = ClientSession(self, conn, addr)
            if not self.hub.add(session, max_clients=self.config.max_clients):
                self._reject(conn, ERR_BUSY, "server is full")
                continue

            try:
                session.start()
            except Exception:
                log.exception("failed to start session for %s", addr)
                session.close("start failed")

        log.debug("accept loop stopped")

    @staticmethod
    def _reject(conn: socket.socket, code: str, detail: str) -> None:
        try:
            conn.settimeout(2.0)
            send_frame(conn, make_error(code=code, detail=detail))
        except (OSError, ProtocolError):
            pass
        finally:
            try:
                conn.close()
            except OSError:
                pass

    def _reaper_loop(self) -> None:
        interval = max(0.2, min(5.0, self.config.heartbeat_timeout / 3.0))
        next_cleanup = time.monotonic() + self.config.cleanup_interval
        while not self._stop.wait(interval):
            now = time.monotonic()
            if now >= next_cleanup:
                try:
                    self.files.cleanup_expired()
                except Exception:
                    log.exception("file cleanup failed")
                next_cleanup = now + self.config.cleanup_interval

            for session in self.hub.snapshot():
                if session.closed.is_set():
                    continue
                try:
                    if not session.authenticated:
                        if now - session.connected_at > self.config.handshake_timeout:
                            session.close("handshake timeout")
                    elif now - session.last_seen > self.config.heartbeat_timeout:
                        session.close("heartbeat timeout")
                except Exception:
                    log.exception(
                        "reaper failed for client %s",
                        session.client_id,
                    )
        log.debug("reaper stopped")

    def dispatch(
        self,
        session: ClientSession,
        header: dict[str, Any],
        payload: bytes,
    ) -> None:
        msg_type = header["type"]

        if payload and msg_type != MSG_FILE_CHUNK:
            raise ProtocolError("unexpected binary payload", code="bad_frame")

        if not session.authenticated and msg_type != MSG_HELLO:
            session.send_error(ERR_NOT_AUTHENTICATED, "send hello first")
            session.close("not authenticated", graceful=True)
            return

        try:
            if msg_type == MSG_HELLO:
                self._handle_hello(session, header)
            elif msg_type == MSG_CHAT:
                self._handle_chat(session, header)
            elif msg_type == MSG_PING:
                self._handle_ping(session, header)
            elif msg_type == MSG_FILE_OFFER:
                self._handle_file_offer(session, header)
            elif msg_type == MSG_FILE_CHUNK:
                self._handle_file_chunk(session, header, payload)
            elif msg_type == MSG_FILE_COMPLETE:
                self._handle_file_complete(session, header)
            elif msg_type == MSG_FILE_GET:
                self._handle_file_get(session, header)
            else:
                raise ProtocolError(
                    f"unsupported message type {msg_type!r}",
                    code="bad_type",
                )
        except (MessageError, FileStoreError) as exc:
            ref = header.get("transfer_id")
            session.send_error(
                exc.code,
                exc.detail,
                ref=ref if isinstance(ref, str) else None,
            )
            if msg_type == MSG_HELLO or not session.authenticated:
                session.close(f"rejected: {exc.detail}", graceful=True)

    def _handle_hello(
        self,
        session: ClientSession,
        header: dict[str, Any],
    ) -> None:
        if session.authenticated:
            raise MessageError(
                ERR_BAD_FIELD,
                "hello has already been completed",
            )

        username = validate_hello(
            header,
            max_username_chars=self.config.max_username_chars,
        )
        if not self.hub.register_username(session, username):
            raise MessageError(
                ERR_NAME_TAKEN,
                f"username {username!r} is already in use",
            )

        now = utc_now()
        if not session.enqueue(
            make_welcome(
                user=username,
                server_time=now,
                users=self.hub.usernames(),
            )
        ):
            return

        # Only now may other broadcasts reach this session, so ``welcome``
        # is guaranteed to be first in its send queue.
        self.hub.activate(session)

        self.hub.broadcast(
            make_presence(
                event=PRESENCE_JOIN,
                user=username,
                ts=now,
            ),
            exclude=session,
        )

    def _handle_chat(
        self,
        session: ClientSession,
        header: dict[str, Any],
    ) -> None:
        text = validate_chat(
            header,
            max_chat_chars=self.config.max_chat_chars,
        )
        if session.username is None:
            raise MessageError(ERR_NOT_AUTHENTICATED, "send hello first")

        self.hub.broadcast(
            make_chat(
                msg_id=new_message_id(),
                sender=session.username,
                text=text,
                ts=utc_now(),
            )
        )

    def _handle_ping(
        self,
        session: ClientSession,
        header: dict[str, Any],
    ) -> None:
        session.enqueue(
            make_pong(
                client_ts=header.get("ts"),
                server_time=utc_now(),
            )
        )

    def _handle_file_offer(
        self,
        session: ClientSession,
        header: dict[str, Any],
    ) -> None:
        if session.username is None:
            raise MessageError(ERR_NOT_AUTHENTICATED, "send hello first")

        offer = validate_file_offer(
            header,
            max_file_size=self.config.max_file_size,
            max_filename_chars=self.config.max_filename_chars,
        )
        if (
            self.files.incoming_count(session.client_id)
            >= self.config.max_uploads_per_client
        ):
            raise FileStoreError(ERR_BUSY, "too many concurrent uploads")

        offset = self.files.begin_offer(
            session.client_id,
            session.username,
            offer,
        )
        if not session.enqueue(
            make_file_ready(
                transfer_id=offer.transfer_id,
                offset=offset,
            )
        ):
            self.files.abort(
                offer.transfer_id,
                session.client_id,
                reason="client gone",
            )

    def _handle_file_chunk(
        self,
        session: ClientSession,
        header: dict[str, Any],
        payload: bytes,
    ) -> None:
        transfer_id, offset = validate_file_chunk(
            header,
            payload,
            chunk_size=self.config.chunk_size,
        )
        self.files.write_chunk(
            transfer_id,
            session.client_id,
            offset,
            payload,
        )

    def _handle_file_complete(
        self,
        session: ClientSession,
        header: dict[str, Any],
    ) -> None:
        transfer_id = validate_file_complete(header)
        meta = self.files.complete(transfer_id, session.client_id)

        session.enqueue(
            make_file_stored(
                transfer_id=transfer_id,
                sha256=meta.sha256,
            )
        )
        self.hub.broadcast(
            make_file_available(
                transfer_id=meta.transfer_id,
                sender=meta.owner,
                filename=meta.filename,
                size=meta.size,
                sha256=meta.sha256,
                ts=utc_now(),
            )
        )

    def _handle_file_get(
        self,
        session: ClientSession,
        header: dict[str, Any],
    ) -> None:
        transfer_id, offset = validate_file_get(header)
        meta = self.files.get(transfer_id)
        if meta is None:
            raise FileStoreError(ERR_NOT_FOUND, "file is not available")
        if offset > meta.size:
            raise FileStoreError(
                ERR_BAD_FIELD,
                "offset is past the end of the file",
            )
        if not session.reserve_download(self.config.max_downloads_per_client):
            raise FileStoreError(ERR_BUSY, "too many concurrent downloads")

        try:
            session.download_queue.put_nowait((transfer_id, offset))
        except queue.Full:
            session.release_download()
            raise FileStoreError(ERR_BUSY, "too many concurrent downloads")

    def stream_file(
        self,
        session: ClientSession,
        transfer_id: str,
        offset: int,
    ) -> None:
        """Queue ``file_begin``, chunks, and ``file_end`` for one download."""

        # Pin the catalog entry before the first frame so the cleanup thread
        # cannot unlink the spool file while it is being read.
        meta = self.files.pin(transfer_id)
        if meta is None:
            session.send_error(
                ERR_NOT_FOUND,
                "file is no longer available",
                ref=transfer_id,
            )
            return

        try:
            self._stream_pinned_file(session, meta, offset)
        finally:
            self.files.unpin(transfer_id)

    def _stream_pinned_file(
        self,
        session: ClientSession,
        meta: FileMeta,
        offset: int,
    ) -> None:
        transfer_id = meta.transfer_id
        if offset > meta.size:
            session.send_error(
                ERR_BAD_FIELD,
                "offset is past the end of the file",
                ref=transfer_id,
            )
            return

        if not session.enqueue_wait(
            make_file_begin(
                transfer_id=meta.transfer_id,
                filename=meta.filename,
                size=meta.size,
                sha256=meta.sha256,
                offset=offset,
            )
        ):
            return

        try:
            with meta.path.open("rb") as handle:
                handle.seek(offset)
                position = offset
                while position < meta.size:
                    data = handle.read(self.config.chunk_size)
                    if not data:
                        raise FileStoreError(
                            ERR_INTERNAL,
                            "file is truncated on disk",
                        )
                    if not session.enqueue_wait(
                        make_file_chunk(
                            transfer_id=transfer_id,
                            offset=position,
                        ),
                        data,
                    ):
                        return
                    position += len(data)
        except OSError as exc:
            session.send_error(
                ERR_INTERNAL,
                f"cannot read stored file: {exc}",
                ref=transfer_id,
            )
            return

        session.enqueue_wait(
            make_file_end(
                transfer_id=transfer_id,
                sha256=meta.sha256,
            )
        )


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Threaded TCP chat server")
    parser.add_argument("--host", default=DEFAULT_SERVER_HOST)
    parser.add_argument("--port", type=int, default=DEFAULT_PORT)
    parser.add_argument("--max-clients", type=int, default=MAX_CLIENTS)
    parser.add_argument(
        "--spool-dir",
        default=str(DEFAULT_SPOOL_DIR),
        help="directory for in-progress and stored files",
    )
    parser.add_argument(
        "--log-level",
        default="INFO",
        choices=("DEBUG", "INFO", "WARNING", "ERROR"),
    )
    args = parser.parse_args(argv)

    logging.basicConfig(
        level=getattr(logging, args.log_level),
        format="%(asctime)s %(levelname)-8s %(threadName)s %(message)s",
    )

    config = ServerConfig(
        host=args.host,
        port=args.port,
        max_clients=args.max_clients,
        spool_dir=Path(args.spool_dir),
    )
    server = ChatServer(config)
    server.start()
    host, port = server.address or (args.host, args.port)
    print(
        f"Chat server listening on {host}:{port} (Ctrl+C to stop)",
        flush=True,
    )
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
