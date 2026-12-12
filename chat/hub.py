"""Thread-safe client registry and broadcast fan-out."""

from __future__ import annotations

import logging
import queue
import threading
from typing import Any, Protocol

log = logging.getLogger(__name__)


class HubClient(Protocol):
    """The small part of a client session that the hub needs."""

    client_id: int
    username: str | None
    authenticated: bool
    closed: threading.Event
    connected_at: float
    last_seen: float
    send_queue: queue.Queue[tuple[dict[str, Any], bytes] | None]

    def close(self, reason: str) -> None: ...


class Hub:
    """Registry of connected clients plus an ordered broadcast primitive."""

    def __init__(self) -> None:
        self._lock = threading.RLock()
        self._sessions: dict[int, HubClient] = {}
        self._usernames: dict[str, HubClient] = {}
        self._seq = 0

    def add(
        self,
        session: HubClient,
        *,
        max_clients: int | None = None,
    ) -> bool:
        """Add a session, optionally enforcing a connection limit."""

        with self._lock:
            if max_clients is not None and len(self._sessions) >= max_clients:
                return False
            self._sessions[session.client_id] = session
            return True

    def remove(self, session: HubClient) -> bool:
        """Remove a session and release its username, if it owned one."""

        with self._lock:
            removed = self._sessions.pop(session.client_id, None) is not None
            if session.username is not None:
                if self._usernames.get(session.username) is session:
                    del self._usernames[session.username]
            return removed

    def register_username(self, session: HubClient, username: str) -> bool:
        """Claim *username* for *session*.

        Returns ``False`` when the name is already in use.  The check and
        the claim happen under one lock, so two clients cannot both win.

        The session is not visible to broadcasts until :meth:`activate` is
        called, which the server does only after queueing ``welcome``.
        """

        with self._lock:
            if self._sessions.get(session.client_id) is not session:
                raise ValueError("session must be added to the hub first")
            if username in self._usernames:
                return False
            self._usernames[username] = session
            session.username = username
            return True

    def activate(self, session: HubClient) -> None:
        """Make an authenticated session visible to broadcast fan-out.

        The caller must queue ``welcome`` before calling this so the first
        frame any broadcast can add to the session's queue is ordered after
        the handshake reply.
        """

        with self._lock:
            if self._sessions.get(session.client_id) is not session:
                raise ValueError("session must be added to the hub first")
            if (
                session.username is None
                or self._usernames.get(session.username) is not session
            ):
                raise ValueError("session must register a username first")
            session.authenticated = True

    def snapshot(self) -> list[HubClient]:
        """Return a point-in-time list of all sessions."""

        with self._lock:
            return list(self._sessions.values())

    def usernames(self) -> list[str]:
        """Return the authenticated usernames in sorted order."""

        with self._lock:
            return sorted(self._usernames)

    def count(self) -> int:
        with self._lock:
            return len(self._sessions)

    def broadcast(
        self,
        header: dict[str, Any],
        payload: bytes = b"",
        *,
        exclude: HubClient | None = None,
    ) -> list[HubClient]:
        """Assign a sequence number and enqueue the frame for every client.

        Sequence assignment and enqueueing happen under the same lock, so
        all clients observe broadcast messages in the same order.  Clients
        whose bounded queue is full are collected and closed after the lock
        is released.
        """

        slow: list[HubClient] = []

        with self._lock:
            self._seq += 1
            frame = {**header, "seq": self._seq}
            for session in self._sessions.values():
                if session is exclude or not session.authenticated:
                    continue
                try:
                    session.send_queue.put_nowait((frame, payload))
                except queue.Full:
                    slow.append(session)

        for session in slow:
            log.warning(
                "closing slow consumer %s (%s)",
                session.client_id,
                session.username or "-",
            )
            try:
                session.close("slow consumer")
            except Exception:
                log.exception(
                    "failed to close slow consumer %s",
                    session.client_id,
                )

        return slow
