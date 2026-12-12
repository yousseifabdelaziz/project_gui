# Team Technical Guide

## TCP Chat and File Transfer Server

This guide explains how the system moves data, how file integrity is verified,
and how the implementation stays healthy when clients or transfers fail. It is
written for teammates who need to run, demo, debug, or extend the project.

---

## 1. What the system does

The project is a small TCP service with two client surfaces:

- an interactive terminal client (`src/Chat.Cli`)
- a WinForms desktop client (`src/Chat.Gui`)

Both use the same reusable client library (`src/Chat.Core/Client/ChatClient.cs`)
and the same server (`src/Chat.Core/Server/ChatServer.cs`). The server supports:

- unique usernames and presence updates
- ordered chat broadcasts
- store-and-forward file sharing
- SHA-256 verification of complete uploads
- resumable suffix downloads
- bounded queues, timeouts, quotas, and cleanup

The design target is a trusted LAN or classroom deployment. The runtime has no
third-party dependencies: it is C# 12 on .NET 8 using only the base class library.

---

## 2. Quick start

From the project directory (`D:\project_gui`):

```powershell
# Build once
& "$env:USERPROFILE\.dotnet\dotnet.exe" build Chat.sln

# Terminal 1: server
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project src/Chat.Server -- --host 127.0.0.1 --port 5000 --spool-dir spool

# Terminal 2: CLI client
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project src/Chat.Cli -- --host 127.0.0.1 --port 5000 --username alice --download-dir downloads

# Terminal 3: GUI client
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project src/Chat.Gui -- --host 127.0.0.1 --port 5000 --username bob --download-dir downloads
```

Run the verification application (all six suites, 57 checks):

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project tests/Chat.Verification -- all
```

It starts each server on a free localhost port and uses temporary directories,
so it does not interfere with a running demo. Individual suites are `unit`,
`module2`, `module3`, `cli`, `gui`, and `robustness`.

---

## 3. Component map

| Component | Role |
|---|---|
| `Chat.Core/Config/ChatLimits.cs`, `ServerConfig.cs` | Shared limits and immutable settings |
| `Chat.Core/Protocol/FrameCodec.cs` | Frame encoding/decoding |
| `Chat.Core/Messages/*` | Message constants, validation, constructors |
| `Chat.Core/Hub/Hub.cs` | Client registry, username claims, ordered broadcast |
| `Chat.Core/Files/FileStore.cs` | Upload spool, committed catalog, SHA-256, cleanup |
| `Chat.Core/Server/ChatServer.cs` | Listening socket, dispatch, reaper, shutdown |
| `Chat.Core/Client/ChatClient.cs` | Threaded client library and transfer helpers |
| `Chat.Cli/*` | Terminal presentation layer |
| `Chat.Gui/*` | WinForms presentation layer |
| `tests/Chat.Verification/*` | End-to-end verification suites |

The important separation is:

- `ChatClient` knows the protocol and file transfer state machine.
- The CLI and GUI only collect input, render events, and call client methods.
- The server never trusts a client-supplied path, size, or digest.

---

## 4. End-to-end data flow

### 4.1 Connect and handshake

```text
client                                  server
  | ---- TCP connect -------------------> |
  | ---- hello {v, type, user} ---------> |
  |                                       | validate username
  |                                       | claim it in Hub
  | <--- welcome {user, users, time} ---- |
  | <--- presence join (others) --------- |
```

1. The client opens a TCP connection.
2. It sends a `hello` frame with the requested username.
3. The server validates the username and tries to claim it atomically.
4. On success it queues `welcome` first and only then makes the session
   visible to broadcast fan-out, so no chat or presence frame can overtake the
   handshake reply. It then broadcasts `presence` to the other authenticated
   clients.
5. On failure it sends `error` (`name_taken` or `bad_field`) and closes that
   connection only.

The server records `connected_at` and `last_seen` using a monotonic clock. A
reaper thread disconnects clients that do not finish the handshake within
10 seconds or go silent for longer than the heartbeat timeout.

### 4.2 Chat and presence

```text
alice sends chat
  -> server validates text
  -> Hub.broadcast assigns seq under the hub lock
  -> every authenticated client's send queue receives the frame
  -> each client's writer thread sends it on its own socket
```

The server owns the timestamp and sequence number. This prevents clients from
forging ordering and ensures all recipients see the same broadcast order.
`Hub.Broadcast` hands the frame to every authenticated session with a
non-blocking `TryEnqueueBroadcast`; if a client queue is full, that client is
collected as a slow consumer and closed after the lock is released.

### 4.3 Upload

```text
sender                                  server
  | ---- file_offer {id, name, size, sha256} ---> |
  | <--- file_ready {id, offset=0} -------------- |
  | ---- file_chunk {id, offset} + bytes --------> |
  | ---- ... -----------------------------------> |
  | ---- file_complete {id} ---------------------> |
  | <--- file_stored {id, sha256} ---------------- |
  | <--- file_available (broadcast) ------------- |
```

1. The sender computes the file size and SHA-256 locally.
2. `file_offer` is validated:
   - transfer id is 32 lowercase hex characters;
   - filename is sanitized and length-limited;
   - size is within `MAX_FILE_SIZE` and the spool quota;
   - digest is 64 lowercase hex characters;
   - the transfer id is not already in use.
3. `FileStore` creates `spool/<id>.part` and returns offset 0.
4. Each chunk must be non-empty, no larger than 64 KiB, and at the exact
   expected offset. The server writes it and updates a running SHA-256.
5. `file_complete` checks that the received byte count equals the declared
   size and that the digest matches. Only then does it flush to disk, close, and
   atomically rename `.part` to `.bin`.
6. The file enters the catalog. The sender receives `file_stored`, and all
   authenticated clients receive `file_available` with metadata and a `seq`.

If the sender disconnects mid-upload, the server aborts the transfer and
deletes the partial file.

### 4.4 Download

```text
receiver                                server
  | ---- file_get {id, offset} ----------------> |
  | <--- file_begin {name, size, sha256, offset} |
  | <--- file_chunk {id, offset} + bytes ------- |
  | <--- ... ----------------------------------- |
  | <--- file_end {id, sha256} ----------------- |
```

1. The receiver asks for a transfer id, optionally with an offset.
2. The server checks the catalog and the offset.
3. A per-client download worker pins the catalog entry, then streams
   `file_begin`, the requested chunks, and `file_end` through the client's
   bounded send queue. The pin keeps retention cleanup from unlinking the
   spool file mid-transfer. If the queue is full, the downloader waits with a
   timeout and eventually closes a stalled client.
4. The client writes to a temporary `.part` file in its download directory.
5. On `file_end`, the client checks size and digest, closes the file, and
   renames it to a sanitized, non-conflicting name. A timeout or abandoned
   download closes the handle, removes the `.part` file, and ignores frames
   that arrive late for that transfer id.

For a full download (`offset == 0`), the client re-hashes the complete file and
compares it with the server's digest. For a resumed suffix download, only the
suffix is transferred; the client verifies the byte count and the digest
reported by the server, but it cannot re-hash the missing prefix.

---

## 5. Wire framing

Every frame is:

```text
+----------------+----------------+----------------+----------------+
| header_len     | payload_len    | JSON header    | binary payload |
| 4 bytes, !I    | 4 bytes, !I    | UTF-8          | raw bytes      |
+----------------+----------------+----------------+----------------+
```

- Prefix: two unsigned 32-bit integers written with
  `BinaryPrimitives.WriteUInt32BigEndian`, network byte order.
- Header: UTF-8 JSON object with `v` and `type`; it may contain metadata.
- Payload: empty for control messages, raw bytes for `file_chunk`.
- Limits: 64 KiB header, 1 MiB payload, 64 KiB file chunk.
- `FrameCodec.ReadFrame` validates lengths, UTF-8/JSON, protocol version `1`,
  and a non-empty string `type` before returning a header.

Why JSON plus binary? JSON is easy to inspect and extend for control data;
raw bytes avoid base64 expansion and keep file transfer efficient.

Common message types:

```text
hello, welcome, chat, presence, ping, pong, error, server_shutdown
file_offer, file_ready, file_chunk, file_complete, file_stored,
file_available, file_get, file_begin, file_end
```

Errors include a machine-readable `code` and, for file operations, a `ref`
containing the transfer id. The client uses `ref` to fail the correct pending
upload or download instead of showing an unrelated error.

---

## 6. SHA-256 verification

SHA-256 is the integrity backbone of file transfer.

**Sender side**

1. Read the file once to compute its digest.
2. Send the digest in `file_offer`.
3. Send the bytes in `file_chunk` frames.

**Server side**

1. Start an `IncrementalHash` (SHA-256) when the offer is accepted.
2. Update it with every accepted chunk.
3. On `file_complete`, compare:
   - received byte count vs. declared size;
   - computed digest vs. offered digest.
4. On mismatch, delete the `.part` file and return `hash_mismatch`.
5. On success, flush, close, and atomically rename to `.bin`.

**Receiver side**

1. Hash each chunk while writing the temporary download file.
2. On `file_end`, compare the computed digest with the digest from
   `file_begin`/`file_end`.
3. Delete the temporary file on mismatch or incomplete transfer.
4. Only rename to the final name after verification.

**What this protects against**

- accidental corruption in transit
- truncated uploads
- a client claiming a different file than it sent
- a stored file being replaced or corrupted before download (full download)

**What it does not protect against**

- a malicious server (the server sees the plaintext)
- a man-in-the-middle (there is no TLS)
- a sender who intentionally shares a malicious file (digest is not a
  reputation or antivirus check)

For a resumed download, the client cannot verify the full digest because it
does not have the prefix. It still checks the received length and the digest
metadata reported by the server. If full integrity is required, download from
offset 0.

---

## 7. Error resiliency

### Validation layers

1. **Frame layer** — size limits, valid JSON, protocol version, message type.
2. **Message layer** — field types, username syntax, chat length, transfer id,
   digest format, size/offset ranges, chunk size.
3. **Server layer** — authentication state, username uniqueness, transfer
   ownership, catalog state, quotas.
4. **Storage layer** — contiguous offsets, declared-size bounds, digest match,
   disk errors.

A failure at one layer produces a specific error code. Protocol errors close
the offending connection; ordinary file errors leave the session alive so the
client can retry.

### Connection isolation

- Each client has its own reader, writer, and download worker.
- An exception in one reader is logged and closes only that session.
- The accept loop continues after a failed connection setup.
- The hub lock is not held during socket writes or slow-consumer cleanup.

### Timeouts and liveness

| Setting | Default | Effect |
|---|---|---|
| Handshake timeout | 10 s | Unauthenticated connections are closed |
| Heartbeat interval | 10 s | Client liveness expectation |
| Heartbeat timeout | 30 s | Silent authenticated clients are closed |
| Socket timeout | 60 s | Bounds blocking socket operations |
| Slow-consumer timeout | 5 s | Bounds a full-queue enqueue |

The server answers `ping` with `pong`. Both client surfaces send an automatic
keepalive ping every heartbeat interval (10 s) while connected: the GUI from its
UI timer and the CLI from a background thread. The Ping button and `/ping`
command send an extra ping on demand. Idle sessions therefore stay connected,
while the server still reaps clients that genuinely stop responding.

### Backpressure and slow consumers

- Server send queues are bounded (`ChatLimits.SendQueueMaxSize`, default 64).
- Broadcast uses non-blocking enqueue; a full queue marks the client slow.
- File streaming uses blocking enqueue with a timeout, so a large download
  applies backpressure instead of growing memory without limit.
- A client that cannot keep up is disconnected; other clients are unaffected.

### Partial uploads and atomic commit

- Uploads write to `<transfer-id>.part`.
- A partial upload is never visible in the catalog.
- Disconnect, hash mismatch, incomplete size, and disk errors all trigger
  discard.
- Commit uses a durable flush plus atomic `File.Move`, so a crash cannot expose
  a half-written `.bin` as a valid file.
- The reaper periodically removes expired catalog entries and orphaned spool
  files. Entries pinned by an active download are skipped and reconsidered on
  a later cleanup pass.

### Server shutdown

`ChatServer.Shutdown()`:

1. Sets the stop event.
2. Closes the listener.
3. Closes all client sessions.
4. Joins accept, reaper, and session threads with timeouts.
5. Aborts in-progress uploads.
6. Leaves committed files in the spool directory.

The current protocol has a `server_shutdown` message type, but the server does
not broadcast it during shutdown; clients observe a disconnect instead.

### Client-side resiliency

- `ChatClient` routes errors by `ref` to the correct pending transfer.
- Reader/writer failures wake pending uploads/downloads with a
  `connection_lost` error.
- The CLI/GUI run transfers on worker threads so the input/UI stays alive.
- The CLI redraws its prompt after events; the GUI marshals callbacks onto the
  WinForms UI thread through a bounded queue polled by a timer.

---

## 8. Operational notes

- **Spool directory:** `spool/` by default; override with `--spool-dir`.
- **Download directory:** `downloads/` by default; override with
  `--download-dir` or the GUI field.
- **Limits:** 50 MiB per file, 500 MiB spool, 50 clients, 2 concurrent
  uploads and downloads per client.
- **Retention:** committed files expire after 1 hour by default; cleanup runs
  every 60 seconds.
- **Logging:** server logs session lifecycle and cleanup at INFO; use
  `--log-level DEBUG` for detail.
- **Ports:** the verification harness reserves a free localhost port before
  starting each server; the normal server validates 1–65535.

---

## 9. Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| `connect failed` (connection refused) | Server not running or wrong port | Start server; check `--host`/`--port` |
| `name_taken` | Username already connected | Choose another name |
| `not_authenticated` | Chat/file message before `hello` | Reconnect; client sends hello automatically |
| `hash_mismatch` | File changed during upload or bad digest | Retry with a stable file |
| `not_found` on download | File expired or wrong id | Use the id from a current file event |
| `busy` | Transfer id in use, spool full, or too many transfers | Wait, free space, or retry |
| `too_large` | File or chunk over limit | Check `ChatLimits` and config values |
| Client disappears after idling | Heartbeat timeout | Send a ping periodically or raise timeout |
| GUI freezes during transfer | Work accidentally moved to the UI thread | Keep transfers in worker threads and marshal updates via the queue |

---

## 10. Extension points

- **TLS:** wrap the listening and client sockets with `SslStream`; framing stays
  the same, but the handshake gains certificate verification.
- **Authentication:** replace or extend `hello` with a token/password proof;
  keep username claims in the hub.
- **Upload resume:** persist received offsets/digests for `.part` files and
  return a non-zero offset from `file_ready`.
- **Async server:** replace thread-per-connection with `async`/`await` socket
  loops while preserving the frame codec and message handlers.
- **Persistent catalog:** move `FileStore` metadata to SQLite; keep the same
  API for the server.
- **GUI improvements:** progress bars, transfer cancellation, per-user file
  lists, and a reconnect button.
- **Observability:** structured logs, connection counters, transfer metrics,
  and an admin status command.
