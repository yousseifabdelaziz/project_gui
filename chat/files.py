"""Server-side spool and catalog for store-and-forward file transfer."""

from __future__ import annotations

import hashlib
import logging
import os
import threading
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, BinaryIO

from .config import ServerConfig
from .messages import (
    ERR_BAD_FIELD,
    ERR_BUSY,
    ERR_HASH_MISMATCH,
    ERR_INTERNAL,
    ERR_NOT_FOUND,
    ERR_TOO_LARGE,
    FileOffer,
)

log = logging.getLogger(__name__)


class FileStoreError(Exception):
    """A file-transfer failure that can be reported to the client."""

    def __init__(self, code: str, detail: str) -> None:
        super().__init__(detail)
        self.code = code
        self.detail = detail


@dataclass(frozen=True, slots=True)
class FileMeta:
    transfer_id: str
    filename: str
    size: int
    sha256: str
    owner: str
    path: Path
    created_at: float


@dataclass(slots=True)
class _Incoming:
    offer: FileOffer
    owner_id: int
    owner_name: str
    part_path: Path
    handle: BinaryIO
    hasher: Any
    received: int
    created_at: float
    lock: threading.Lock = field(default_factory=threading.Lock)


class FileStore:
    """Owns in-progress uploads and the committed file catalog."""

    def __init__(self, config: ServerConfig) -> None:
        self.spool_dir = Path(config.spool_dir)
        self.spool_dir.mkdir(parents=True, exist_ok=True)
        self.max_file_size = config.max_file_size
        self.max_spool_bytes = config.max_spool_bytes
        self.chunk_size = config.chunk_size
        self.spool_ttl = config.spool_ttl_seconds
        self._lock = threading.RLock()
        self._incoming: dict[str, _Incoming] = {}
        self._catalog: dict[str, FileMeta] = {}
        self._pins: dict[str, int] = {}

    def begin_offer(
        self,
        owner_id: int,
        owner_name: str,
        offer: FileOffer,
    ) -> int:
        """Create a .part file for an upload and return its start offset."""

        with self._lock:
            if offer.transfer_id in self._incoming or offer.transfer_id in self._catalog:
                raise FileStoreError(ERR_BUSY, "transfer id is already in use")
            if offer.size > self.max_file_size:
                raise FileStoreError(ERR_TOO_LARGE, "file is too large")

            used = sum(meta.size for meta in self._catalog.values())
            used += sum(item.offer.size for item in self._incoming.values())
            if used + offer.size > self.max_spool_bytes:
                raise FileStoreError(ERR_BUSY, "spool is full")

            part_path = self.spool_dir / f"{offer.transfer_id}.part"
            try:
                handle = part_path.open("wb")
            except OSError as exc:
                raise FileStoreError(
                    ERR_INTERNAL,
                    f"cannot create spool file: {exc}",
                ) from exc

            self._incoming[offer.transfer_id] = _Incoming(
                offer=offer,
                owner_id=owner_id,
                owner_name=owner_name,
                part_path=part_path,
                handle=handle,
                hasher=hashlib.sha256(),
                received=0,
                created_at=time.monotonic(),
            )
            return 0

    def incoming_count(self, owner_id: int) -> int:
        with self._lock:
            return sum(
                1 for item in self._incoming.values()
                if item.owner_id == owner_id
            )

    def write_chunk(
        self,
        transfer_id: str,
        owner_id: int,
        offset: int,
        payload: bytes,
    ) -> None:
        with self._lock:
            transfer = self._incoming.get(transfer_id)
            if transfer is None or transfer.owner_id != owner_id:
                raise FileStoreError(ERR_NOT_FOUND, "unknown transfer")

        with transfer.lock:
            with self._lock:
                if self._incoming.get(transfer_id) is not transfer:
                    raise FileStoreError(ERR_NOT_FOUND, "unknown transfer")

            if offset != transfer.received:
                raise FileStoreError(ERR_BAD_FIELD, "non-contiguous file chunk")
            if not payload:
                raise FileStoreError(ERR_BAD_FIELD, "empty file chunk")
            if len(payload) > self.chunk_size:
                raise FileStoreError(ERR_TOO_LARGE, "file chunk is too large")
            if transfer.received + len(payload) > transfer.offer.size:
                raise FileStoreError(
                    ERR_BAD_FIELD,
                    "file chunk exceeds declared size",
                )

            try:
                transfer.handle.write(payload)
            except (OSError, ValueError) as exc:
                raise FileStoreError(
                    ERR_INTERNAL,
                    f"spool write failed: {exc}",
                ) from exc

            transfer.hasher.update(payload)
            transfer.received += len(payload)

    def complete(self, transfer_id: str, owner_id: int) -> FileMeta:
        """Verify an upload, commit it atomically, and return its metadata."""

        with self._lock:
            transfer = self._incoming.get(transfer_id)
            if transfer is None or transfer.owner_id != owner_id:
                raise FileStoreError(ERR_NOT_FOUND, "unknown transfer")

        with transfer.lock:
            with self._lock:
                if self._incoming.get(transfer_id) is not transfer:
                    raise FileStoreError(ERR_NOT_FOUND, "unknown transfer")

            if transfer.received != transfer.offer.size:
                self._discard(transfer)
                raise FileStoreError(ERR_BAD_FIELD, "file is incomplete")

            digest = transfer.hasher.hexdigest()
            if digest != transfer.offer.sha256:
                self._discard(transfer)
                raise FileStoreError(ERR_HASH_MISMATCH, "sha256 mismatch")

            try:
                transfer.handle.flush()
                os.fsync(transfer.handle.fileno())
            except OSError as exc:
                self._discard(transfer)
                raise FileStoreError(
                    ERR_INTERNAL,
                    f"spool flush failed: {exc}",
                ) from exc

            try:
                transfer.handle.close()
            except OSError:
                pass

            final_path = self.spool_dir / f"{transfer_id}.bin"
            try:
                os.replace(transfer.part_path, final_path)
            except OSError as exc:
                self._discard(transfer)
                raise FileStoreError(
                    ERR_INTERNAL,
                    f"cannot commit file: {exc}",
                ) from exc

            meta = FileMeta(
                transfer_id=transfer_id,
                filename=transfer.offer.filename,
                size=transfer.offer.size,
                sha256=digest,
                owner=transfer.owner_name,
                path=final_path,
                created_at=time.monotonic(),
            )

            with self._lock:
                self._incoming.pop(transfer_id, None)
                self._catalog[transfer_id] = meta
            return meta

    def abort(
        self,
        transfer_id: str,
        owner_id: int,
        *,
        reason: str = "",
    ) -> None:
        with self._lock:
            transfer = self._incoming.get(transfer_id)
            if transfer is None or transfer.owner_id != owner_id:
                return

        with transfer.lock:
            with self._lock:
                if self._incoming.get(transfer_id) is not transfer:
                    return
            self._discard(transfer)
            log.info(
                "aborted upload %s (%s)",
                transfer_id,
                reason or "client request",
            )

    def abort_owner(self, owner_id: int, *, reason: str = "session closed") -> None:
        with self._lock:
            transfers = [
                item for item in self._incoming.values()
                if item.owner_id == owner_id
            ]
        for transfer in transfers:
            self.abort(
                transfer.offer.transfer_id,
                owner_id,
                reason=reason,
            )

    def get(self, transfer_id: str) -> FileMeta | None:
        with self._lock:
            return self._catalog.get(transfer_id)

    def pin(self, transfer_id: str) -> FileMeta | None:
        """Protect a catalog entry from cleanup while it is being streamed.

        Returns ``None`` when the file is unknown or already expired and
        removed.  Every successful pin must be paired with :meth:`unpin`.
        """

        with self._lock:
            meta = self._catalog.get(transfer_id)
            if meta is None:
                return None
            self._pins[transfer_id] = self._pins.get(transfer_id, 0) + 1
            return meta

    def unpin(self, transfer_id: str) -> None:
        """Release one pin taken by :meth:`pin`."""

        with self._lock:
            count = self._pins.get(transfer_id, 0)
            if count <= 1:
                self._pins.pop(transfer_id, None)
            else:
                self._pins[transfer_id] = count - 1

    def list_files(self) -> list[FileMeta]:
        with self._lock:
            return sorted(
                self._catalog.values(),
                key=lambda meta: meta.created_at,
            )

    def cleanup_expired(self) -> None:
        """Remove expired catalog entries, uploads, and orphan spool files."""

        now = time.monotonic()
        with self._lock:
            expired_catalog = [
                meta for meta in self._catalog.values()
                if now - meta.created_at > self.spool_ttl
                and not self._pins.get(meta.transfer_id)
            ]
            expired_incoming = [
                item for item in self._incoming.values()
                if now - item.created_at > self.spool_ttl
            ]

        for meta in expired_catalog:
            with self._lock:
                if self._catalog.get(meta.transfer_id) is not meta:
                    continue
                # A download may have started after the snapshot above.
                if self._pins.get(meta.transfer_id):
                    continue
                self._catalog.pop(meta.transfer_id, None)
            try:
                meta.path.unlink(missing_ok=True)
                log.info("removed expired file %s", meta.transfer_id)
            except OSError as exc:
                log.warning("could not remove %s: %s", meta.path, exc)

        for transfer in expired_incoming:
            self.abort(
                transfer.offer.transfer_id,
                transfer.owner_id,
                reason="spool TTL",
            )

        with self._lock:
            known = set(self._catalog) | set(self._incoming)
        cutoff = time.time() - self.spool_ttl
        try:
            for path in self.spool_dir.iterdir():
                if path.suffix not in (".part", ".bin"):
                    continue
                if path.stem in known:
                    continue
                try:
                    if path.stat().st_mtime < cutoff:
                        path.unlink()
                        log.info("removed orphan spool file %s", path)
                except OSError:
                    pass
        except OSError as exc:
            log.warning("could not scan spool directory: %s", exc)

    def shutdown(self) -> None:
        """Abort all in-progress uploads; committed files remain on disk."""

        with self._lock:
            transfers = list(self._incoming.values())
        for transfer in transfers:
            self.abort(
                transfer.offer.transfer_id,
                transfer.owner_id,
                reason="server shutdown",
            )

    def _discard(self, transfer: _Incoming) -> None:
        try:
            transfer.handle.close()
        except OSError:
            pass
        try:
            transfer.part_path.unlink(missing_ok=True)
        except OSError as exc:
            log.warning("could not remove %s: %s", transfer.part_path, exc)
        with self._lock:
            if self._incoming.get(transfer.offer.transfer_id) is transfer:
                del self._incoming[transfer.offer.transfer_id]
