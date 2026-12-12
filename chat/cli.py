"""Interactive command-line client for the chat server.

Examples
--------
Start the server in one terminal::

    python -m chat.server --host 127.0.0.1 --port 5000

Join from another terminal::

    python -m chat.cli --host 127.0.0.1 --port 5000 \
        --username alice --download-dir downloads

Commands::

    /help                 show this help
    /quit                 leave the chat
    /upload <path>        upload a file
    /download <id> [name] download a shared file
    /ping                 measure a round trip to the server

Anything else is sent as a chat message.  Prefix a message with ``//`` to
send a literal leading slash.
"""

from __future__ import annotations

import argparse
import logging
import os
import queue
import re
import sys
import threading
import time
import unicodedata
from datetime import datetime
from pathlib import Path
from typing import Any, Callable, TextIO

from .client import ChatClient, ClientError
from .config import (
    DEFAULT_CLIENT_HOST,
    DEFAULT_DOWNLOAD_DIR,
    DEFAULT_PORT,
    ClientConfig,
)
from .messages import (
    MSG_CHAT,
    MSG_ERROR,
    MSG_FILE_AVAILABLE,
    MSG_PRESENCE,
    MSG_SERVER_SHUTDOWN,
    PRESENCE_JOIN,
    PRESENCE_LEAVE,
)

log = logging.getLogger(__name__)

HELP_TEXT = """\
Commands:
  /help                    show this help
  /quit                    leave the chat
  /upload <path>           upload a file
  /download <id> [name]    download a shared file (id prefix is accepted)
  /ping                    measure a round trip to the server

Anything else is sent as a chat message.  Use //text to send a literal /text.
"""


# ---------------------------------------------------------------------------
# Formatting helpers
# ---------------------------------------------------------------------------


def _safe_display(value: object) -> str:
    """Replace terminal control characters in untrusted text."""

    text = str(value)
    output: list[str] = []
    for char in text:
        if char == "\t":
            output.append("    ")
        elif char == "\r" or char == "\n":
            output.append(" ")
        elif ord(char) < 32 or ord(char) == 127:
            output.append(" ")
        else:
            output.append(char)
    return "".join(output)


def _display_width(text: str) -> int:
    width = 0
    for char in text:
        if unicodedata.combining(char):
            continue
        width += 2 if unicodedata.east_asian_width(char) in ("W", "F") else 1
    return width


def _format_size(size: object) -> str:
    try:
        value = float(size)  # type: ignore[arg-type]
    except (TypeError, ValueError):
        return "?"
    if value < 0:
        return "?"
    for unit in ("B", "KiB", "MiB", "GiB", "TiB"):
        if value < 1024 or unit == "TiB":
            if unit == "B":
                return f"{int(value)} B"
            return f"{value:.1f} {unit}"
        value /= 1024
    return f"{int(value)} B"


def _format_timestamp(value: object) -> str:
    if not isinstance(value, str) or not value:
        return ""
    try:
        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError:
        return _safe_display(value)
    return parsed.astimezone().strftime("%H:%M:%S")


def _unquote(value: str) -> str:
    value = value.strip()
    if len(value) >= 2 and value[0] == value[-1] and value[0] in "\"'":
        return value[1:-1]
    return value


def _enable_windows_ansi() -> bool:
    """Best-effort enable VT100 sequences for console redraws."""

    if os.name != "nt":
        return True
    try:
        import ctypes

        kernel32 = ctypes.windll.kernel32
        handle = kernel32.GetStdHandle(-11)
        mode = ctypes.c_uint32()
        if not kernel32.GetConsoleMode(handle, ctypes.byref(mode)):
            return False
        return bool(kernel32.SetConsoleMode(handle, mode.value | 0x0004))
    except Exception:
        return False


# ---------------------------------------------------------------------------
# Prompt-safe console
# ---------------------------------------------------------------------------


class Console:
    """Thread-safe output that can redraw an active input line."""

    def __init__(
        self,
        prompt: str,
        *,
        stream: TextIO | None = None,
        tty: bool | None = None,
        ansi: bool | None = None,
    ) -> None:
        self.stream = stream or sys.stdout
        self.prompt = prompt
        self.tty = self.stream.isatty() if tty is None else tty
        if ansi is None:
            ansi = self.tty and (os.name != "nt" or _enable_windows_ansi())
        self.ansi = bool(ansi)
        self._lock = threading.RLock()
        self._buffer = ""
        self._active = False
        self._closed = False

    def print_line(self, text: object = "") -> None:
        lines = [_safe_display(line) for line in str(text).splitlines()] or [""]
        with self._lock:
            if self._closed:
                return
            if self._active:
                self._clear_line_locked()
                for line in lines:
                    self._write_locked(line + "\n")
                self._redraw_locked()
            else:
                for line in lines:
                    self._write_locked(line + "\n")
            self._flush_locked()

    def begin_input(self) -> None:
        with self._lock:
            if self._closed:
                return
            self._active = True
            self._buffer = ""
            self._redraw_locked()
            self._flush_locked()

    def append(self, char: str) -> None:
        with self._lock:
            if self._closed or not self._active:
                return
            self._clear_line_locked()
            self._buffer += char
            self._redraw_locked()
            self._flush_locked()

    def backspace(self) -> None:
        with self._lock:
            if self._closed or not self._active or not self._buffer:
                return
            self._clear_line_locked()
            self._buffer = self._buffer[:-1]
            self._redraw_locked()
            self._flush_locked()

    def submit_line(self) -> str:
        with self._lock:
            if not self._active:
                return ""
            line = self._buffer
            self._buffer = ""
            self._active = False
            self._write_locked("\n")
            self._flush_locked()
            return line

    def cancel_input(self) -> None:
        with self._lock:
            if not self._active:
                return
            self._buffer = ""
            self._active = False
            self._write_locked("\n")
            self._flush_locked()

    def close(self) -> None:
        with self._lock:
            if self._closed:
                return
            if self._active:
                self._buffer = ""
                self._active = False
                self._write_locked("\n")
                self._flush_locked()
            self._closed = True

    def _clear_line_locked(self) -> None:
        if self.ansi:
            self._write_locked("\r\x1b[2K")
        else:
            width = _display_width(self.prompt + self._buffer)
            self._write_locked("\r" + (" " * max(width, 1)) + "\r")

    def _redraw_locked(self) -> None:
        self._write_locked(self.prompt + self._buffer)

    def _write_locked(self, text: str) -> None:
        if self._closed:
            return
        try:
            self.stream.write(text)
        except (OSError, ValueError):
            self._closed = True

    def _flush_locked(self) -> None:
        try:
            self.stream.flush()
        except (OSError, ValueError):
            self._closed = True


class RawLineReader:
    """Small line editor so events can redraw the prompt without losing text."""

    def __init__(self, console: Console, stop: threading.Event) -> None:
        self.console = console
        self.stop = stop
        self._windows = os.name == "nt"
        if self._windows:
            import msvcrt

            self._msvcrt = msvcrt
        else:
            self._fd = sys.stdin.fileno()

    def read_line(self) -> str:
        if self._windows:
            return self._read_windows()
        return self._read_posix()

    def _read_windows(self) -> str:
        msvcrt = self._msvcrt
        self.console.begin_input()
        try:
            while not self.stop.is_set():
                if not msvcrt.kbhit():
                    time.sleep(0.03)
                    continue
                char = msvcrt.getwch()
                if char in ("\x00", "\xe0"):
                    msvcrt.getwch()
                    continue
                if char == "\r":
                    return self.console.submit_line()
                if char == "\x03":
                    raise KeyboardInterrupt
                if char == "\x1a":
                    raise EOFError
                if char in ("\x08", "\x7f"):
                    self.console.backspace()
                elif char == "\t":
                    continue
                elif char >= " ":
                    self.console.append(char)
            raise EOFError
        finally:
            self.console.cancel_input()

    def _read_posix(self) -> str:
        import select
        import termios
        import tty

        fd = self._fd
        old_settings = termios.tcgetattr(fd)
        self.console.begin_input()
        try:
            tty.setcbreak(fd)
            while not self.stop.is_set():
                ready, _, _ = select.select([fd], [], [], 0.1)
                if not ready:
                    continue
                char = sys.stdin.read(1)
                if char == "":
                    raise EOFError
                if char in ("\r", "\n"):
                    return self.console.submit_line()
                if char == "\x03":
                    raise KeyboardInterrupt
                if char == "\x04":
                    raise EOFError
                if char in ("\x7f", "\b"):
                    self.console.backspace()
                elif char == "\t":
                    continue
                elif char == "\x1b":
                    # Discard a CSI/SS3 sequence such as an arrow key.
                    while select.select([fd], [], [], 0.01)[0]:
                        extra = sys.stdin.read(1)
                        if extra.isalpha() or extra == "~":
                            break
                elif char >= " ":
                    self.console.append(char)
            raise EOFError
        finally:
            termios.tcsetattr(fd, termios.TCSADRAIN, old_settings)
            self.console.cancel_input()


# ---------------------------------------------------------------------------
# Background jobs
# ---------------------------------------------------------------------------


class JobRunner:
    """Run uploads/downloads without blocking the input prompt."""

    def __init__(self, console: Console) -> None:
        self.console = console
        self._lock = threading.Lock()
        self._jobs: set[threading.Thread] = set()

    def start(self, label: str, function: Callable[[], None]) -> None:
        def run() -> None:
            try:
                function()
            except ClientError as exc:
                self.console.print_line(f"[{label}] failed: {exc.detail}")
            except Exception as exc:
                self.console.print_line(f"[{label}] failed: {exc}")
            finally:
                with self._lock:
                    self._jobs.discard(threading.current_thread())

        thread = threading.Thread(
            target=run,
            name=f"cli-{label}",
            daemon=True,
        )
        with self._lock:
            self._jobs.add(thread)
        thread.start()

    def wait(self, timeout: float) -> bool:
        deadline = time.monotonic() + timeout
        while True:
            with self._lock:
                jobs = list(self._jobs)
            if not jobs:
                return True
            for job in jobs:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    return False
                job.join(remaining)
            if time.monotonic() >= deadline:
                with self._lock:
                    return not self._jobs


# ---------------------------------------------------------------------------
# Session
# ---------------------------------------------------------------------------


class CliSession:
    def __init__(
        self,
        config: ClientConfig,
        username: str,
        console: Console,
    ) -> None:
        self.username = username
        self.console = console
        self.client = ChatClient(
            config,
            username,
            on_event=self._on_event,
            on_close=self._on_close,
        )
        self.jobs = JobRunner(console)
        self.stop = threading.Event()
        self._files_lock = threading.Lock()
        self._available: dict[str, dict[str, Any]] = {}

    # -- lifecycle -----------------------------------------------------

    def connect(self) -> dict[str, Any]:
        welcome = self.client.connect()
        user = welcome.get("user", self.username)
        self.console.print_line(
            f"connected as {user} to "
            f"{self.client.config.host}:{self.client.config.port}"
        )
        users = welcome.get("users")
        if isinstance(users, list) and users:
            self.console.print_line(
                "online: " + ", ".join(_safe_display(name) for name in users)
            )
        self.console.print_line("type /help for commands, /quit to exit")
        return welcome

    def close(self) -> None:
        if not self.jobs.wait(10.0):
            self.console.print_line(
                "[quit] closing with transfers still running"
            )
        self.client.close()

    def run(self) -> None:
        if sys.stdin.isatty():
            self._run_interactive()
        else:
            self._run_piped()

    def _run_interactive(self) -> None:
        reader = RawLineReader(self.console, self.stop)
        while not self.stop.is_set():
            try:
                line = reader.read_line()
            except EOFError:
                break
            except KeyboardInterrupt:
                self.console.print_line("")
                break
            if not self.handle_line(line):
                break

    def _run_piped(self) -> None:
        lines: queue.Queue[str | None] = queue.Queue()

        def read_stdin() -> None:
            try:
                for line in sys.stdin:
                    lines.put(line)
            finally:
                lines.put(None)

        threading.Thread(
            target=read_stdin,
            name="cli-stdin",
            daemon=True,
        ).start()

        while not self.stop.is_set():
            try:
                item = lines.get(timeout=0.2)
            except queue.Empty:
                continue
            if item is None:
                break
            if not self.handle_line(item.rstrip("\r\n")):
                break

    # -- events --------------------------------------------------------

    def _on_event(self, header: dict[str, Any], payload: bytes) -> None:
        msg_type = header.get("type")

        if msg_type == MSG_CHAT:
            stamp = _format_timestamp(header.get("ts"))
            prefix = f"[{stamp}] " if stamp else ""
            self.console.print_line(
                f"{prefix}{header.get('from', '?')}: {header.get('text', '')}"
            )
        elif msg_type == MSG_PRESENCE:
            event = header.get("event")
            if event == PRESENCE_JOIN:
                verb = "joined"
            elif event == PRESENCE_LEAVE:
                verb = "left"
            else:
                verb = _safe_display(event)
            self.console.print_line(f"* {header.get('user', '?')} {verb}")
        elif msg_type == MSG_FILE_AVAILABLE:
            transfer_id = str(header.get("transfer_id", ""))
            with self._files_lock:
                self._available[transfer_id] = dict(header)
            short = transfer_id[:8]
            self.console.print_line(
                f"[file] {header.get('from', '?')} shared "
                f"{header.get('filename', '?')!r} "
                f"({_format_size(header.get('size'))}) id={short}"
            )
            self.console.print_line(
                f"       /download {short} [name]"
            )
        elif msg_type == MSG_ERROR:
            self.console.print_line(
                f"[error] {header.get('code', 'error')}: "
                f"{header.get('detail', '')}"
            )
        elif msg_type == MSG_SERVER_SHUTDOWN:
            self.console.print_line(
                f"[server] shutting down: {header.get('reason', '')}"
            )
            self.stop.set()
        else:
            self.console.print_line(f"[{msg_type}] {header}")

    def _on_close(self, error: ClientError) -> None:
        self.console.print_line(f"[disconnected] {error.detail}")
        self.stop.set()

    # -- commands ------------------------------------------------------

    def handle_line(self, raw: str) -> bool:
        line = raw.strip()
        if not line:
            return True

        if line.startswith("//"):
            self._send_chat(line[1:])
            return True

        if not line.startswith("/"):
            self._send_chat(line)
            return True

        command, _, rest = line.partition(" ")
        command = command.lower()
        rest = rest.strip()

        if command in ("/quit", "/exit"):
            return False
        if command == "/help":
            self.console.print_line(HELP_TEXT)
        elif command == "/upload":
            self._cmd_upload(rest)
        elif command == "/download":
            self._cmd_download(rest)
        elif command == "/ping":
            self._cmd_ping()
        else:
            self.console.print_line(
                f"unknown command {command!r}; type /help"
            )
        return True

    def _send_chat(self, text: str) -> None:
        try:
            self.client.send_chat(text)
        except ClientError as exc:
            self.console.print_line(f"[chat] failed: {exc.detail}")

    def _cmd_upload(self, rest: str) -> None:
        if not rest:
            self.console.print_line("usage: /upload <path>")
            return

        path = Path(_unquote(rest)).expanduser()
        if not path.is_file():
            self.console.print_line(f"[upload] not a file: {path}")
            return

        try:
            size = path.stat().st_size
        except OSError as exc:
            self.console.print_line(f"[upload] cannot read {path}: {exc}")
            return

        self.console.print_line(
            f"[upload] sending {path.name} ({_format_size(size)}) ..."
        )

        def job() -> None:
            result = self.client.upload_file(path)
            self.console.print_line(
                f"[upload] stored {path.name} id={result.transfer_id[:8]}"
            )

        self.jobs.start("upload", job)

    def _cmd_download(self, rest: str) -> None:
        if not rest:
            self.console.print_line("usage: /download <id> [name]")
            return

        token, _, name = rest.partition(" ")
        token = token.strip()
        filename = _unquote(name) if name.strip() else None
        if not token:
            self.console.print_line("usage: /download <id> [name]")
            return

        try:
            transfer_id = self._resolve_transfer(token)
        except ValueError as exc:
            self.console.print_line(f"[download] {exc}")
            return

        self.console.print_line(
            f"[download] requesting {transfer_id[:8]} ..."
        )

        def job() -> None:
            path = self.client.download_file(
                transfer_id,
                filename=filename,
            )
            self.console.print_line(
                f"[download] saved {path} "
                f"({_format_size(path.stat().st_size)})"
            )

        self.jobs.start("download", job)

    def _cmd_ping(self) -> None:
        started = time.monotonic()
        try:
            pong = self.client.ping(timeout=5.0)
        except ClientError as exc:
            self.console.print_line(f"[ping] failed: {exc.detail}")
            return
        elapsed = (time.monotonic() - started) * 1000.0
        server_time = pong.get("server_time", "")
        suffix = f" (server {server_time})" if server_time else ""
        self.console.print_line(f"[pong] {elapsed:.1f} ms{suffix}")

    def _resolve_transfer(self, token: str) -> str:
        token = token.lower()
        with self._files_lock:
            known = list(self._available)

        if token in known:
            return token

        matches = [transfer_id for transfer_id in known if transfer_id.startswith(token)]
        if len(matches) == 1:
            return matches[0]
        if len(matches) > 1:
            shown = ", ".join(item[:8] for item in matches[:5])
            raise ValueError(f"ambiguous id prefix {token!r}: {shown}")

        if re.fullmatch(r"[0-9a-f]{32}", token):
            return token

        raise ValueError(
            f"unknown transfer {token!r}; wait for a file event "
            "or use the full 32-character id"
        )


# ---------------------------------------------------------------------------
# Entry point
# ---------------------------------------------------------------------------


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Interactive terminal client for the threaded chat server",
    )
    parser.add_argument("--host", default=DEFAULT_CLIENT_HOST)
    parser.add_argument("--port", type=int, default=DEFAULT_PORT)
    parser.add_argument("--username", required=True)
    parser.add_argument(
        "--download-dir",
        type=Path,
        default=DEFAULT_DOWNLOAD_DIR,
        help="directory for downloaded files (default: downloads)",
    )
    parser.add_argument(
        "--log-level",
        default="WARNING",
        choices=("DEBUG", "INFO", "WARNING", "ERROR"),
        help="logging verbosity on stderr (default: WARNING)",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    logging.basicConfig(
        level=getattr(logging, args.log_level),
        format="%(asctime)s %(levelname)-8s %(name)s: %(message)s",
    )

    console = Console(prompt=f"{args.username}> ")
    try:
        config = ClientConfig(
            host=args.host,
            port=args.port,
            download_dir=args.download_dir,
        )
    except ValueError as exc:
        console.print_line(f"invalid configuration: {exc}")
        console.close()
        return 2

    session = CliSession(config, args.username, console)
    try:
        session.connect()
    except (ClientError, OSError) as exc:
        console.print_line(f"connect failed: {exc}")
        session.client.close()
        console.close()
        return 1

    try:
        session.run()
    except KeyboardInterrupt:
        console.print_line("")
    finally:
        session.close()
        console.print_line("bye")
        console.close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
