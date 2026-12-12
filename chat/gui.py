"""Tkinter desktop client for the chat and file-transfer server.

Run it with::

    python -m chat.gui --host 127.0.0.1 --port 5000 \
        --username alice --download-dir downloads

The GUI is a thin presentation layer over :class:`chat.client.ChatClient`.
All network and file work happens on background threads; Tk widgets are only
touched from the main thread through a bounded queue polled with ``after``.
Frame decoding and validation stay in :mod:`chat.protocol`; network
backpressure stays in the client and server send queues.  The GUI only renders
headers that have already passed the shared codec.
"""

from __future__ import annotations

import argparse
import logging
import queue
import sys
import threading
import time
import tkinter as tk
from pathlib import Path
from tkinter import filedialog, messagebox, ttk
from typing import Any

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

#: Maximum number of pending UI events.  This queue is a local handoff, not
#: the network backpressure boundary; it is bounded so a stalled UI cannot
#: grow memory without limit.
UI_EVENT_QUEUE_MAXSIZE = 4096


# ---------------------------------------------------------------------------
# Small formatting helpers
# ---------------------------------------------------------------------------


def _one_line(value: object) -> str:
    """Flatten untrusted text so it cannot break the chat layout."""

    text = str(value)
    output: list[str] = []
    for char in text:
        if char == "\t":
            output.append("    ")
        elif char in ("\r", "\n"):
            output.append(" ")
        elif ord(char) < 32 or ord(char) == 127:
            output.append(" ")
        else:
            output.append(char)
    return "".join(output)


def _format_size(value: object) -> str:
    try:
        size = float(value)  # type: ignore[arg-type]
    except (TypeError, ValueError):
        return "?"
    if size < 0:
        return "?"
    for unit in ("B", "KiB", "MiB", "GiB", "TiB"):
        if size < 1024 or unit == "TiB":
            if unit == "B":
                return f"{int(size)} B"
            return f"{size:.1f} {unit}"
        size /= 1024
    return f"{int(size)} B"


def _format_timestamp(value: object) -> str:
    if not isinstance(value, str) or not value:
        return ""
    try:
        from datetime import datetime

        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError:
        return _one_line(value)
    return parsed.astimezone().strftime("%H:%M:%S")


def _error_text(exc: BaseException) -> str:
    if isinstance(exc, ClientError):
        return exc.detail
    return str(exc)


# ---------------------------------------------------------------------------
# Application
# ---------------------------------------------------------------------------


class ChatApp:
    """Tkinter widgets plus the shared ChatClient backend."""

    def __init__(
        self,
        root: tk.Tk,
        *,
        host: str = DEFAULT_CLIENT_HOST,
        port: int = DEFAULT_PORT,
        username: str = "",
        download_dir: str | Path = DEFAULT_DOWNLOAD_DIR,
    ) -> None:
        self.root = root
        self.root.title("Chat & File Transfer")
        self.root.geometry("1040x680")
        self.root.minsize(860, 540)

        self._closing = False
        self._state = "disconnected"
        self._username = username
        self.client: ChatClient | None = None
        self._events: queue.Queue[tuple[str, Any]] = queue.Queue(
            maxsize=UI_EVENT_QUEUE_MAXSIZE
        )
        self._users: set[str] = set()
        self._files: dict[str, dict[str, Any]] = {}
        self._keepalive_job: str | None = None
        self._keepalive_in_flight = False

        self.host_var = tk.StringVar(value=host)
        self.port_var = tk.StringVar(value=str(port))
        self.username_var = tk.StringVar(value=username)
        self.download_var = tk.StringVar(value=str(download_dir))
        self.message_var = tk.StringVar()
        self.status_var = tk.StringVar(value="Disconnected")

        self._build_ui()
        self._set_state("disconnected")
        self._append(
            "system",
            "Welcome. Enter a server and username, then click Connect.",
        )
        self.root.protocol("WM_DELETE_WINDOW", self._on_window_close)
        self.root.after(50, self._poll_events)

    # ------------------------------------------------------------------
    # Layout
    # ------------------------------------------------------------------

    def _build_ui(self) -> None:
        self.root.columnconfigure(0, weight=1)
        self.root.rowconfigure(1, weight=1)

        connection = ttk.LabelFrame(
            self.root,
            text="Connection",
            padding=8,
        )
        connection.grid(row=0, column=0, sticky="ew", padx=8, pady=(8, 4))
        connection.columnconfigure(0, weight=1)

        row1 = ttk.Frame(connection)
        row1.grid(row=0, column=0, sticky="ew")
        row1.columnconfigure(5, weight=1)

        ttk.Label(row1, text="Host").grid(row=0, column=0, sticky="w")
        self.host_entry = ttk.Entry(
            row1,
            textvariable=self.host_var,
            width=18,
        )
        self.host_entry.grid(row=0, column=1, sticky="w", padx=(4, 12))

        ttk.Label(row1, text="Port").grid(row=0, column=2, sticky="w")
        self.port_entry = ttk.Entry(
            row1,
            textvariable=self.port_var,
            width=7,
        )
        self.port_entry.grid(row=0, column=3, sticky="w", padx=(4, 12))

        ttk.Label(row1, text="Username").grid(row=0, column=4, sticky="w")
        self.username_entry = ttk.Entry(
            row1,
            textvariable=self.username_var,
        )
        self.username_entry.grid(row=0, column=5, sticky="ew", padx=(4, 0))

        row2 = ttk.Frame(connection)
        row2.grid(row=1, column=0, sticky="ew", pady=(6, 0))
        row2.columnconfigure(1, weight=1)

        ttk.Label(row2, text="Download folder").grid(
            row=0,
            column=0,
            sticky="w",
        )
        self.download_entry = ttk.Entry(
            row2,
            textvariable=self.download_var,
        )
        self.download_entry.grid(
            row=0,
            column=1,
            sticky="ew",
            padx=(4, 6),
        )
        self.browse_button = ttk.Button(
            row2,
            text="Browse...",
            command=self._browse_download_dir,
        )
        self.browse_button.grid(row=0, column=2, padx=(0, 6))
        self.connect_button = ttk.Button(
            row2,
            text="Connect",
            command=self._toggle_connection,
        )
        self.connect_button.grid(row=0, column=3)

        main = ttk.Panedwindow(self.root, orient=tk.HORIZONTAL)
        main.grid(row=1, column=0, sticky="nsew", padx=8, pady=4)

        left = ttk.Frame(main)
        right = ttk.Frame(main)
        main.add(left, weight=3)
        main.add(right, weight=1)

        self._build_chat(left)
        self._build_side_panel(right)

        status = ttk.Label(
            self.root,
            textvariable=self.status_var,
            relief=tk.SUNKEN,
            anchor=tk.W,
            padding=(6, 3),
        )
        status.grid(row=2, column=0, sticky="ew")

    def _build_chat(self, parent: ttk.Frame) -> None:
        chat_frame = ttk.LabelFrame(parent, text="Chat", padding=6)
        chat_frame.pack(fill=tk.BOTH, expand=True)
        chat_frame.rowconfigure(0, weight=1)
        chat_frame.columnconfigure(0, weight=1)

        self.chat_text = tk.Text(
            chat_frame,
            wrap=tk.WORD,
            state=tk.DISABLED,
            height=20,
            width=70,
            borderwidth=1,
            relief=tk.SOLID,
            padx=6,
            pady=6,
        )
        scrollbar = ttk.Scrollbar(
            chat_frame,
            orient=tk.VERTICAL,
            command=self.chat_text.yview,
        )
        self.chat_text.configure(yscrollcommand=scrollbar.set)
        self.chat_text.grid(row=0, column=0, sticky="nsew")
        scrollbar.grid(row=0, column=1, sticky="ns")

        self.chat_text.tag_configure("chat", foreground="#111111")
        self.chat_text.tag_configure("self_chat", foreground="#0b5394")
        self.chat_text.tag_configure("presence", foreground="#666666")
        self.chat_text.tag_configure("file", foreground="#0b6e4f")
        self.chat_text.tag_configure("error", foreground="#b00020")
        self.chat_text.tag_configure("system", foreground="#555555")

        input_frame = ttk.Frame(parent)
        input_frame.pack(fill=tk.X, pady=(6, 0))

        self.message_entry = ttk.Entry(
            input_frame,
            textvariable=self.message_var,
        )
        self.message_entry.pack(side=tk.LEFT, fill=tk.X, expand=True)
        self.message_entry.bind("<Return>", self._on_send)

        self.send_button = ttk.Button(
            input_frame,
            text="Send",
            command=self._on_send,
        )
        self.send_button.pack(side=tk.LEFT, padx=(6, 0))

    def _build_side_panel(self, parent: ttk.Frame) -> None:
        online_frame = ttk.LabelFrame(parent, text="Online", padding=6)
        online_frame.pack(fill=tk.X, expand=False)

        users_scroll = ttk.Scrollbar(online_frame, orient=tk.VERTICAL)
        self.users_list = tk.Listbox(
            online_frame,
            height=6,
            activestyle="none",
            yscrollcommand=users_scroll.set,
        )
        users_scroll.configure(command=self.users_list.yview)
        self.users_list.pack(side=tk.LEFT, fill=tk.BOTH, expand=True)
        users_scroll.pack(side=tk.RIGHT, fill=tk.Y)

        files_frame = ttk.LabelFrame(
            parent,
            text="Shared files",
            padding=6,
        )
        files_frame.pack(fill=tk.BOTH, expand=True, pady=(8, 0))
        files_frame.rowconfigure(0, weight=1)
        files_frame.columnconfigure(0, weight=1)

        columns = ("name", "from", "size", "id")
        self.files_tree = ttk.Treeview(
            files_frame,
            columns=columns,
            show="headings",
            selectmode="browse",
            height=12,
        )
        self.files_tree.heading("name", text="Name")
        self.files_tree.heading("from", text="From")
        self.files_tree.heading("size", text="Size")
        self.files_tree.heading("id", text="ID")
        self.files_tree.column("name", width=150, anchor=tk.W)
        self.files_tree.column("from", width=70, anchor=tk.W)
        self.files_tree.column("size", width=70, anchor=tk.E)
        self.files_tree.column("id", width=75, anchor=tk.W)

        files_scroll = ttk.Scrollbar(
            files_frame,
            orient=tk.VERTICAL,
            command=self.files_tree.yview,
        )
        self.files_tree.configure(yscrollcommand=files_scroll.set)
        self.files_tree.grid(row=0, column=0, sticky="nsew")
        files_scroll.grid(row=0, column=1, sticky="ns")
        self.files_tree.bind(
            "<<TreeviewSelect>>",
            lambda event: self._update_buttons(),
        )
        self.files_tree.bind(
            "<Double-1>",
            lambda event: self._download_selected(),
        )

        buttons = ttk.Frame(files_frame)
        buttons.grid(
            row=1,
            column=0,
            columnspan=2,
            sticky="ew",
            pady=(6, 0),
        )
        buttons.columnconfigure(0, weight=1)
        buttons.columnconfigure(1, weight=1)
        buttons.columnconfigure(2, weight=1)

        self.upload_button = ttk.Button(
            buttons,
            text="Upload...",
            command=self._upload,
        )
        self.upload_button.grid(row=0, column=0, sticky="ew", padx=(0, 3))

        self.download_button = ttk.Button(
            buttons,
            text="Download",
            command=self._download_selected,
        )
        self.download_button.grid(
            row=0,
            column=1,
            sticky="ew",
            padx=(3, 3),
        )

        self.ping_button = ttk.Button(
            buttons,
            text="Ping",
            command=self._ping,
        )
        self.ping_button.grid(row=0, column=2, sticky="ew", padx=(3, 0))

    # ------------------------------------------------------------------
    # State and controls
    # ------------------------------------------------------------------

    def _set_state(self, state: str) -> None:
        self._state = state
        connected = state == "connected"
        connecting = state == "connecting"

        entry_state = "disabled" if connected or connecting else "normal"
        for entry in (
            self.host_entry,
            self.port_entry,
            self.username_entry,
            self.download_entry,
        ):
            entry.configure(state=entry_state)
        self.browse_button.configure(state=entry_state)

        if connecting:
            self.connect_button.configure(text="Connecting...", state="disabled")
        elif connected:
            self.connect_button.configure(text="Disconnect", state="normal")
        else:
            self.connect_button.configure(text="Connect", state="normal")

        self.message_entry.configure(state="normal" if connected else "disabled")
        self.send_button.configure(state="normal" if connected else "disabled")
        self._update_buttons()

        if connecting:
            self.status_var.set("Connecting...")
        elif connected:
            self.status_var.set(f"Connected as {self._username}")
        else:
            self.status_var.set("Disconnected")

    def _update_buttons(self) -> None:
        connected = self._state == "connected" and self.client is not None
        self.upload_button.configure(
            state="normal" if connected else "disabled"
        )
        self.ping_button.configure(
            state="normal" if connected else "disabled"
        )
        has_selection = bool(self.files_tree.selection())
        self.download_button.configure(
            state="normal" if connected and has_selection else "disabled"
        )

    def _refresh_users(self) -> None:
        self.users_list.delete(0, tk.END)
        for name in sorted(self._users, key=str.lower):
            self.users_list.insert(tk.END, name)

    def _clear_files(self) -> None:
        children = self.files_tree.get_children()
        if children:
            self.files_tree.delete(*children)

    def _append(self, tag: str, text: str) -> None:
        line = _one_line(text)
        self.chat_text.configure(state=tk.NORMAL)
        self.chat_text.insert(tk.END, line + "\n", (tag,))
        self.chat_text.see(tk.END)
        self.chat_text.configure(state=tk.DISABLED)

    # ------------------------------------------------------------------
    # Connection lifecycle
    # ------------------------------------------------------------------

    def _toggle_connection(self) -> None:
        if self._state == "connected":
            self._disconnect()
        elif self._state == "disconnected":
            self._connect()

    def _connect(self) -> None:
        host = self.host_var.get().strip()
        username = self.username_var.get().strip()
        port_text = self.port_var.get().strip()
        download_text = self.download_var.get().strip()

        if not host:
            messagebox.showerror("Connection", "Host is required.")
            return
        if not username:
            messagebox.showerror("Connection", "Username is required.")
            return
        try:
            port = int(port_text)
        except ValueError:
            messagebox.showerror("Connection", "Port must be an integer.")
            return
        try:
            config = ClientConfig(
                host=host,
                port=port,
                download_dir=Path(download_text or DEFAULT_DOWNLOAD_DIR),
            )
        except ValueError as exc:
            messagebox.showerror("Connection", str(exc))
            return

        self._username = username
        self._users.clear()
        self._refresh_users()
        self._files.clear()
        self._clear_files()

        client = ChatClient(
            config,
            username,
            on_event=self._enqueue_event,
            on_close=self._enqueue_close,
        )
        self.client = client
        self._set_state("connecting")
        self._append("system", f"Connecting to {host}:{port} ...")

        def worker() -> None:
            try:
                welcome = client.connect(timeout=10.0)
            except Exception as exc:
                self._post("connect_error", exc)
            else:
                self._post("connected", welcome)

        threading.Thread(
            target=worker,
            name="gui-connect",
            daemon=True,
        ).start()

    def _disconnect(self) -> None:
        self._cancel_keepalive()
        client = self.client
        self.client = None
        if client is not None:
            try:
                client.close()
            except Exception:
                log.exception("could not close client")
        self._users.clear()
        self._refresh_users()
        self._files.clear()
        self._clear_files()
        self._set_state("disconnected")
        self._append("system", "Disconnected.")

    def _on_window_close(self) -> None:
        if self._closing:
            return
        self._closing = True
        self._cancel_keepalive()
        client = self.client
        self.client = None
        if client is not None:
            try:
                client.close()
            except Exception:
                log.exception("could not close client during shutdown")
        self.root.destroy()

    # ------------------------------------------------------------------
    # Keepalive
    # ------------------------------------------------------------------

    def _schedule_keepalive(self) -> None:
        """Ping periodically so an idle GUI session is not reaped."""

        self._cancel_keepalive()
        client = self.client
        if client is None:
            return
        interval = max(1.0, float(client.config.heartbeat_interval))
        self._keepalive_job = self.root.after(
            int(interval * 1000),
            self._keepalive_tick,
        )

    def _cancel_keepalive(self) -> None:
        job = self._keepalive_job
        self._keepalive_job = None
        self._keepalive_in_flight = False
        if job is not None:
            try:
                self.root.after_cancel(job)
            except tk.TclError:
                pass

    def _keepalive_tick(self) -> None:
        self._keepalive_job = None
        if self._closing or self._state != "connected" or self.client is None:
            return

        client = self.client
        if not self._keepalive_in_flight:
            self._keepalive_in_flight = True

            def worker() -> None:
                try:
                    client.ping(timeout=5.0)
                except Exception as exc:
                    log.debug("keepalive ping failed: %s", exc)
                finally:
                    self._post("keepalive_done")

            threading.Thread(
                target=worker,
                name="gui-keepalive",
                daemon=True,
            ).start()

        interval = max(1.0, float(client.config.heartbeat_interval))
        self._keepalive_job = self.root.after(
            int(interval * 1000),
            self._keepalive_tick,
        )

    # ------------------------------------------------------------------
    # Background events and worker results
    # ------------------------------------------------------------------

    def _enqueue_event(self, header: dict[str, Any], payload: bytes) -> None:
        self._post("message", header)

    def _enqueue_close(self, error: ClientError) -> None:
        self._post("closed", error)

    def _post(self, kind: str, payload: Any = None) -> None:
        item = (kind, payload)
        try:
            self._events.put_nowait(item)
        except queue.Full:
            # The Tk thread is not keeping up.  Drop the oldest pending event
            # so the latest state is still rendered and memory stays bounded.
            try:
                self._events.get_nowait()
            except queue.Empty:
                pass
            try:
                self._events.put_nowait(item)
            except queue.Full:
                pass
            log.warning(
                "GUI event queue full; dropped oldest event for %s",
                kind,
            )

    def _poll_events(self) -> None:
        if self._closing:
            return
        try:
            for _ in range(100):
                kind, payload = self._events.get_nowait()
                self._handle_event(kind, payload)
        except queue.Empty:
            pass
        except Exception:
            log.exception("GUI event handling failed")
        finally:
            if not self._closing:
                self.root.after(50, self._poll_events)

    def _handle_event(self, kind: str, payload: Any) -> None:
        if kind == "message":
            self._handle_message(payload)
        elif kind == "connected":
            self._handle_connected(payload)
        elif kind == "connect_error":
            self._handle_connect_error(payload)
        elif kind == "closed":
            self._handle_closed(payload)
        elif kind == "keepalive_done":
            self._keepalive_in_flight = False
        elif kind == "status":
            self._append("system", str(payload))
            self.status_var.set(_one_line(payload))
        elif kind == "error":
            self._append("error", str(payload))
            self.status_var.set(_one_line(payload))
        else:
            log.warning("unknown GUI event %r", kind)

    def _handle_connected(self, welcome: dict[str, Any]) -> None:
        if self.client is None or self._closing:
            return
        self._set_state("connected")
        user = str(welcome.get("user", self._username))
        self._username = user
        self._append("system", f"Connected as {user}.")
        users = welcome.get("users")
        if isinstance(users, list):
            self._users.update(str(name) for name in users)
            self._refresh_users()
        self.status_var.set(f"Connected as {user}")
        self.message_entry.focus_set()
        self._schedule_keepalive()

    def _handle_connect_error(self, exc: BaseException) -> None:
        if self.client is None:
            return
        self._cancel_keepalive()
        client = self.client
        self.client = None
        if client is not None:
            try:
                client.close()
            except Exception:
                log.exception("could not close failed client")
        self._set_state("disconnected")
        message = _error_text(exc)
        self._append("error", f"Connect failed: {message}")
        self.status_var.set("Connection failed")
        messagebox.showerror("Connection failed", message)

    def _handle_closed(self, error: ClientError) -> None:
        if self.client is None:
            return
        self._cancel_keepalive()
        client = self.client
        self.client = None
        if client is not None:
            try:
                client.close()
            except Exception:
                log.exception("could not close disconnected client")
        self._users.clear()
        self._refresh_users()
        self._files.clear()
        self._clear_files()
        self._set_state("disconnected")
        self._append("error", f"Disconnected: {_error_text(error)}")
        self.status_var.set("Disconnected")

    # ------------------------------------------------------------------
    # Incoming protocol messages
    # ------------------------------------------------------------------

    def _handle_message(self, header: dict[str, Any]) -> None:
        if self.client is None:
            return
        msg_type = header.get("type")

        if msg_type == MSG_CHAT:
            stamp = _format_timestamp(header.get("ts"))
            prefix = f"[{stamp}] " if stamp else ""
            sender = _one_line(header.get("from", "?"))
            text = _one_line(header.get("text", ""))
            tag = "self_chat" if sender == self._username else "chat"
            self._append(tag, f"{prefix}{sender}: {text}")

        elif msg_type == MSG_PRESENCE:
            user = _one_line(header.get("user", "?"))
            event = header.get("event")
            if event == PRESENCE_JOIN:
                self._users.add(user)
                verb = "joined"
            elif event == PRESENCE_LEAVE:
                self._users.discard(user)
                verb = "left"
            else:
                verb = _one_line(event)
            self._refresh_users()
            self._append("presence", f"* {user} {verb}")

        elif msg_type == MSG_FILE_AVAILABLE:
            transfer_id = str(header.get("transfer_id", ""))
            filename = _one_line(header.get("filename", "?"))
            sender = _one_line(header.get("from", "?"))
            size = _format_size(header.get("size"))
            short = transfer_id[:8]
            if transfer_id:
                self._files[transfer_id] = header
                values = (filename, sender, size, short)
                if self.files_tree.exists(transfer_id):
                    self.files_tree.item(transfer_id, values=values)
                else:
                    self.files_tree.insert(
                        "",
                        tk.END,
                        iid=transfer_id,
                        values=values,
                    )
            self._append(
                "file",
                f"[file] {sender} shared {filename!r} ({size}) id={short}",
            )
            self.status_var.set(f"File available: {filename}")

        elif msg_type == MSG_ERROR:
            self._append(
                "error",
                f"[error] {header.get('code', 'error')}: "
                f"{header.get('detail', '')}",
            )

        elif msg_type == MSG_SERVER_SHUTDOWN:
            self._append(
                "system",
                f"[server] shutting down: {header.get('reason', '')}",
            )

        else:
            self._append("system", f"[{msg_type}]")

    # ------------------------------------------------------------------
    # Commands
    # ------------------------------------------------------------------

    def _on_send(self, event: tk.Event | None = None) -> str:
        if self._state != "connected" or self.client is None:
            return "break"
        text = self.message_var.get().strip()
        if not text:
            return "break"
        try:
            self.client.send_chat(text)
        except ClientError as exc:
            self._append("error", f"[chat] failed: {exc.detail}")
            return "break"
        self.message_var.set("")
        return "break"

    def _browse_download_dir(self) -> None:
        current = self.download_var.get().strip() or "."
        chosen = filedialog.askdirectory(
            title="Choose download folder",
            initialdir=current,
        )
        if chosen:
            self.download_var.set(chosen)

    def _upload(self) -> None:
        if self._state != "connected" or self.client is None:
            return
        chosen = filedialog.askopenfilename(title="Upload file")
        if not chosen:
            return

        source = Path(chosen)
        try:
            size = source.stat().st_size
        except OSError as exc:
            messagebox.showerror("Upload", f"Cannot read {source}: {exc}")
            return

        client = self.client
        self._append(
            "system",
            f"[upload] sending {source.name} ({_format_size(size)}) ...",
        )
        self.status_var.set(f"Uploading {source.name} ...")

        def worker() -> None:
            try:
                result = client.upload_file(source)
            except Exception as exc:
                self._post("error", f"[upload] failed: {_error_text(exc)}")
            else:
                self._post(
                    "status",
                    f"[upload] stored {source.name} "
                    f"id={result.transfer_id[:8]}",
                )

        threading.Thread(
            target=worker,
            name="gui-upload",
            daemon=True,
        ).start()

    def _download_selected(self) -> None:
        if self._state != "connected" or self.client is None:
            return
        selection = self.files_tree.selection()
        if not selection:
            self.status_var.set("Select a shared file first")
            return

        transfer_id = selection[0]
        values = self.files_tree.item(transfer_id, "values")
        filename = str(values[0]) if values else None
        dest_dir = self.download_var.get().strip() or str(DEFAULT_DOWNLOAD_DIR)
        client = self.client

        self._append(
            "system",
            f"[download] requesting {filename or transfer_id[:8]} ...",
        )
        self.status_var.set("Downloading ...")

        def worker() -> None:
            try:
                path = client.download_file(
                    transfer_id,
                    dest_dir=dest_dir,
                    filename=filename or None,
                )
            except Exception as exc:
                self._post("error", f"[download] failed: {_error_text(exc)}")
            else:
                self._post("status", f"[download] saved {path}")

        threading.Thread(
            target=worker,
            name="gui-download",
            daemon=True,
        ).start()

    def _ping(self) -> None:
        if self._state != "connected" or self.client is None:
            return
        client = self.client
        self.status_var.set("Pinging ...")

        def worker() -> None:
            started = time.monotonic()
            try:
                client.ping(timeout=5.0)
            except Exception as exc:
                self._post("error", f"[ping] failed: {_error_text(exc)}")
            else:
                elapsed = (time.monotonic() - started) * 1000.0
                self._post("status", f"[pong] {elapsed:.1f} ms")

        threading.Thread(
            target=worker,
            name="gui-ping",
            daemon=True,
        ).start()


# ---------------------------------------------------------------------------
# Entry point
# ---------------------------------------------------------------------------


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Tkinter desktop client for the threaded chat server",
    )
    parser.add_argument("--host", default=DEFAULT_CLIENT_HOST)
    parser.add_argument("--port", type=int, default=DEFAULT_PORT)
    parser.add_argument("--username", default="")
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
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    logging.basicConfig(
        level=getattr(logging, args.log_level),
        format="%(asctime)s %(levelname)-8s %(name)s: %(message)s",
    )

    try:
        root = tk.Tk()
    except tk.TclError as exc:
        print(f"cannot start Tkinter: {exc}", file=sys.stderr)
        return 1

    ChatApp(
        root,
        host=args.host,
        port=args.port,
        username=args.username,
        download_dir=args.download_dir,
    )
    root.mainloop()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
