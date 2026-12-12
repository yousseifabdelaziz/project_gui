"""Central configuration for the chat server and client.

All tunable limits live here so the server, client, and tests share one
source of truth.  The defaults target a small LAN teaching deployment, not
an internet-scale service.
"""

from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path

# ---------------------------------------------------------------------------
# Wire protocol
# ---------------------------------------------------------------------------

PROTOCOL_VERSION = 1

# A frame is: 4-byte header length + 4-byte payload length + header + payload.
MAX_HEADER_BYTES = 64 * 1024          # 64 KiB of UTF-8 JSON
MAX_PAYLOAD_BYTES = 1024 * 1024       # 1 MiB of raw binary data
CHUNK_SIZE = 64 * 1024                # file-transfer chunk size

# ---------------------------------------------------------------------------
# Network defaults
# ---------------------------------------------------------------------------

DEFAULT_SERVER_HOST = "0.0.0.0"
DEFAULT_CLIENT_HOST = "127.0.0.1"
DEFAULT_PORT = 5000

# ---------------------------------------------------------------------------
# Capacity and message limits
# ---------------------------------------------------------------------------

MAX_CLIENTS = 50
MAX_FILE_SIZE = 50 * 1024 * 1024      # 50 MiB
MAX_SPOOL_BYTES = 500 * 1024 * 1024   # 500 MiB
SEND_QUEUE_MAXSIZE = 64
DOWNLOAD_QUEUE_MAXSIZE = 2
MAX_UPLOADS_PER_CLIENT = 2
MAX_DOWNLOADS_PER_CLIENT = 2
MAX_CHAT_CHARS = 2_000
MAX_USERNAME_CHARS = 32
MAX_FILENAME_CHARS = 255
TRANSFER_ID_HEX_CHARS = 32
SHA256_HEX_CHARS = 64

# ---------------------------------------------------------------------------
# Liveness and housekeeping
# ---------------------------------------------------------------------------

HEARTBEAT_INTERVAL = 10.0
HEARTBEAT_TIMEOUT = 30.0
HANDSHAKE_TIMEOUT = 10.0
SOCKET_TIMEOUT = 60.0
SLOW_CONSUMER_TIMEOUT = 5.0
SPOOL_TTL_SECONDS = 60 * 60
CLEANUP_INTERVAL = 60.0

# ---------------------------------------------------------------------------
# Default directories
# ---------------------------------------------------------------------------

DEFAULT_SPOOL_DIR = Path("spool")
DEFAULT_DOWNLOAD_DIR = Path("downloads")


def _require_positive(**values: float) -> None:
    """Raise ``ValueError`` if any named value is zero or negative."""

    for name, value in values.items():
        if value <= 0:
            raise ValueError(f"{name} must be positive")


@dataclass(frozen=True, slots=True)
class ServerConfig:
    """Runtime settings for the chat server."""

    host: str = DEFAULT_SERVER_HOST
    port: int = DEFAULT_PORT
    spool_dir: Path = DEFAULT_SPOOL_DIR
    max_clients: int = MAX_CLIENTS
    max_file_size: int = MAX_FILE_SIZE
    max_spool_bytes: int = MAX_SPOOL_BYTES
    chunk_size: int = CHUNK_SIZE
    send_queue_maxsize: int = SEND_QUEUE_MAXSIZE
    download_queue_maxsize: int = DOWNLOAD_QUEUE_MAXSIZE
    max_uploads_per_client: int = MAX_UPLOADS_PER_CLIENT
    max_downloads_per_client: int = MAX_DOWNLOADS_PER_CLIENT
    max_chat_chars: int = MAX_CHAT_CHARS
    max_username_chars: int = MAX_USERNAME_CHARS
    max_filename_chars: int = MAX_FILENAME_CHARS
    heartbeat_interval: float = HEARTBEAT_INTERVAL
    heartbeat_timeout: float = HEARTBEAT_TIMEOUT
    handshake_timeout: float = HANDSHAKE_TIMEOUT
    socket_timeout: float = SOCKET_TIMEOUT
    slow_consumer_timeout: float = SLOW_CONSUMER_TIMEOUT
    spool_ttl_seconds: int = SPOOL_TTL_SECONDS
    cleanup_interval: float = CLEANUP_INTERVAL

    def __post_init__(self) -> None:
        if not 0 < self.port < 65_536:
            raise ValueError("port must be between 1 and 65535")

        _require_positive(
            max_clients=self.max_clients,
            max_file_size=self.max_file_size,
            max_spool_bytes=self.max_spool_bytes,
            chunk_size=self.chunk_size,
            send_queue_maxsize=self.send_queue_maxsize,
            download_queue_maxsize=self.download_queue_maxsize,
            max_uploads_per_client=self.max_uploads_per_client,
            max_downloads_per_client=self.max_downloads_per_client,
            max_chat_chars=self.max_chat_chars,
            max_username_chars=self.max_username_chars,
            max_filename_chars=self.max_filename_chars,
            heartbeat_interval=self.heartbeat_interval,
            heartbeat_timeout=self.heartbeat_timeout,
            handshake_timeout=self.handshake_timeout,
            socket_timeout=self.socket_timeout,
            slow_consumer_timeout=self.slow_consumer_timeout,
            spool_ttl_seconds=self.spool_ttl_seconds,
            cleanup_interval=self.cleanup_interval,
        )

        if self.chunk_size > MAX_PAYLOAD_BYTES:
            raise ValueError("chunk_size cannot exceed MAX_PAYLOAD_BYTES")
        if self.heartbeat_timeout <= self.heartbeat_interval:
            raise ValueError(
                "heartbeat_timeout must be greater than heartbeat_interval"
            )
        if self.max_file_size > self.max_spool_bytes:
            raise ValueError("max_file_size cannot exceed max_spool_bytes")


@dataclass(frozen=True, slots=True)
class ClientConfig:
    """Runtime settings for a chat client."""

    host: str = DEFAULT_CLIENT_HOST
    port: int = DEFAULT_PORT
    download_dir: Path = DEFAULT_DOWNLOAD_DIR
    send_queue_maxsize: int = SEND_QUEUE_MAXSIZE
    socket_timeout: float = SOCKET_TIMEOUT
    heartbeat_interval: float = HEARTBEAT_INTERVAL
    max_chat_chars: int = MAX_CHAT_CHARS
    max_file_size: int = MAX_FILE_SIZE
    max_filename_chars: int = MAX_FILENAME_CHARS
    chunk_size: int = CHUNK_SIZE

    def __post_init__(self) -> None:
        if not 0 < self.port < 65_536:
            raise ValueError("port must be between 1 and 65535")

        _require_positive(
            send_queue_maxsize=self.send_queue_maxsize,
            socket_timeout=self.socket_timeout,
            heartbeat_interval=self.heartbeat_interval,
            max_chat_chars=self.max_chat_chars,
            max_file_size=self.max_file_size,
            max_filename_chars=self.max_filename_chars,
            chunk_size=self.chunk_size,
        )

        if self.chunk_size > MAX_PAYLOAD_BYTES:
            raise ValueError("chunk_size cannot exceed MAX_PAYLOAD_BYTES")
