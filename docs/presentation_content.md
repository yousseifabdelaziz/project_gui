# Distributed Systems Project — Presentation Content

## Threaded TCP Chat and File-Transfer System

**Audience:** professor / project reviewers  
**Suggested length:** 18–20 minutes plus Q&A  
**Deck size:** 15 slides plus appendix  
**Implementation:** C# 12 on .NET 8 (base class library only)  
**Test environment:** .NET SDK 8.0.428 on Windows 11 (build 26200)

> **Thesis to open with:** This project turns a raw TCP byte stream into an
> ordered, fault-isolated multi-client service with verified file transfer,
> using only the .NET base class library.

**Short version (10–12 minutes):** use slides 1, 2, 4, 6, 7, 9, 11, 13,
and 15; keep the demo to two minutes or replace it with the verifier output.

---

## Slide 1 — Title

### On slide

**A Threaded TCP Chat and File-Transfer System**

Distributed systems project

- C# 12 / .NET 8 · TCP · threads · SHA-256
- CLI and WinForms desktop clients
- Store-and-forward file sharing

Presenter name / course / date

### Speaker notes

Open with the one-sentence thesis above. Say that the interesting part is not
the chat feature itself, but making independent clients share state safely over
a byte stream: framing, ordering, backpressure, integrity, and partial failure.
The implementation is intentionally small and dependency-free so every design
decision can be inspected.

### Visual

Clean title slide with a small client–server–client diagram behind the title.

---

## Slide 2 — Problem Statement

### On slide

**Build a multi-client TCP service for chat and file sharing.**

The hard parts:

- TCP delivers a **byte stream**, not messages.
- Multiple clients mutate shared state concurrently.
- Every client must observe chat and presence in the **same order**.
- Usernames must be unique without a race.
- Files must not become visible until they are complete and correct.
- One slow, malformed, or disconnected client must not stop the server.

**Scope:** trusted LAN / classroom deployment, not internet scale.

### Speaker notes

This is the slide that frames the project as a distributed-systems problem
rather than a GUI exercise. There is no shared memory between clients; all
coordination goes through the server. The server is a single process, but it
contains many concurrent sessions, so race conditions and partial failures are
real. The constraints are deliberate: base class library only, understandable
code, and observable failure behavior.

### Visual

Two client boxes and one server box; label the links “TCP byte stream” and the
server’s shared state “Hub + FileStore.”

---

## Slide 3 — Goals, Non-Goals, and Success Criteria

### On slide

| Goals | Non-goals |
|---|---|
| Unique usernames and presence | Internet-scale fan-out |
| Ordered chat broadcast | Durable message history |
| Upload once, download by any member | Federation or replication |
| SHA-256 verification | TLS / password accounts |
| Resumable suffix downloads | Per-user ACLs |
| Bounded queues and timeouts | Upload resume |
| Clean, correlated errors | Virus scanning |

**Success criteria**

- Two or more clients can chat and see the same event order.
- A file is downloadable only after size and SHA-256 verification.
- A malformed or slow client is isolated; the server keeps serving.
- All end-to-end verifiers pass with no tracebacks.

### Speaker notes

Be explicit about what the project does *not* claim. The goal is correctness and
fault isolation at LAN scale, not production-grade security or horizontal
scaling. This scope discipline is why the codebase stays auditable. The success
criteria map directly to the verifier checks later in the deck.

---

## Slide 4 — Architecture at a Glance

### On slide

```text
+-------------+        TCP         +--------------------------------------+
| CLI client  |<------------------>|              ChatServer              |
| GUI client  |                    |  accept loop                         |
| ChatClient  |                    |  +-------------------------------+   |
+-------------+                    |  | ClientSession                 |   |
                                   |  | reader | writer | downloader |   |
                                   |  +-------------------------------+   |
                                   |  Hub: registry, usernames, seq       |
                                   |  FileStore: spool + catalog          |
                                   +--------------------------------------+
```

- **Control plane:** handshake, presence, chat, ping/pong, errors.
- **Data plane:** file chunks stream over the same framed TCP connection.
- **Shared state:** `Hub` owns clients and ordering; `FileStore` owns files.
- **No external broker or database:** one process, many threads.

### Speaker notes

Walk the diagram left to right. Each client has one TCP connection and a
reusable `ChatClient` that owns the reader and writer threads. On the server,
the accept loop creates a `ClientSession`; each session has a reader, a writer,
and a download worker. `Hub` is the registry and ordered broadcast primitive.
`FileStore` is the server-owned spool and catalog. The GUI and CLI are thin
presentation layers over the same client library.

### Visual

Use the ASCII diagram as-is, or redraw it with three columns: clients, session
threads, shared server state.

---

## Slide 5 — Key Components and Responsibilities

### On slide

| Module | Responsibility | Key design point |
|---|---|---|
| `Chat.Core/Config` | Limits, timeouts, immutable settings | One source of truth |
| `Chat.Core/Protocol` | Frame encode/decode | Length-prefixed JSON + bytes |
| `Chat.Core/Messages` | Message types, validation, constructors | Strict field checks |
| `Chat.Core/Hub` | Registry, username claims, broadcast | Sequence assigned under lock |
| `Chat.Core/Files` | Spool, catalog, SHA-256, cleanup | Verify before commit |
| `Chat.Core/Server` | Sockets, sessions, dispatch, reaper | Per-session thread isolation |
| `Chat.Core/Client` | Reusable threaded client and transfers | Shared by CLI and GUI |
| `Chat.Cli` | Prompt-safe terminal client | Raw line editor on TTY |
| `Chat.Gui` | WinForms desktop client | Bounded queue marshals events to the UI |

### Speaker notes

The important architectural split is between the protocol/state layer and the
presentation layer. `ChatClient` knows the wire protocol and the file-transfer
state machine; the CLI and GUI only collect input, render events, and call
client methods. On the server, the protocol and validation rules are shared by
every message path. This is why the CLI and GUI can behave consistently without
duplicating network logic.

### Visual

Module map with arrows: protocol/messages → hub/files/server; client → CLI/GUI.

---

## Slide 6 — Wire Protocol and Framing

### On slide

```text
0        4        8                8+hlen          8+hlen+plen
+--------+--------+----------------+----------------+
| hlen   | plen   | JSON header    | binary payload |
| uint32 | uint32 | UTF-8          | raw bytes      |
+--------+--------+----------------+----------------+
```

- Prefix is two big-endian 32-bit lengths: header length + payload length.
- `recv_exact()` loops until the requested bytes arrive; one `recv()` is not one
  message.
- `recv_frame()` validates length bounds, UTF-8/JSON, protocol version, and a
  non-empty message type before dispatch.
- Limits: **64 KiB header**, **1 MiB payload**, **64 KiB file chunk**.
- JSON for control data; raw bytes for file data to avoid base64 expansion.

### Speaker notes

This is the core distributed-systems lesson of the project: TCP gives no
message boundaries. The length prefix is what turns the stream into frames.
The receiver never trusts the sender’s lengths; it rejects anything outside the
configured bounds before allocating or dispatching. JSON is convenient for
control messages, while raw payload bytes keep file transfer efficient. The
same codec is used by the server, the client library, the CLI, the GUI, and the
tests.

### Visual

Show the byte layout and a short `hello` frame example.

---

## Slide 7 — Concurrency and Connection Lifecycle

### On slide

**Server threads**

- One accept thread.
- Per client: one reader, one writer, one download worker.
- One reaper for handshake/heartbeat timeouts and file cleanup.

**Client threads**

- One reader and one writer inside `ChatClient`.
- CLI/GUI transfer commands run on short-lived worker threads.

**Invariants**

- Only the writer calls `send_frame`; all other code enqueues frames.
- `Hub.broadcast` assigns `seq` and enqueues under the hub lock.
- Slow consumers are collected under the lock and closed **after** it is
  released.
- Bounded queues provide backpressure instead of unbounded memory growth.

### Speaker notes

The single-writer rule prevents two frames from interleaving on the wire. The
hub lock covers sequence assignment and enqueueing, so every authenticated
client observes broadcasts in the same order. Network I/O never happens while
the hub lock is held; slow-consumer cleanup happens after release to avoid
deadlocks and long critical sections. Thread-per-connection is a deliberate
teaching-scale trade-off: simple and readable, but not the right choice for
thousands of connections.

### Visual

Thread map: accept → sessions; each session has reader/writer/downloader;
shared Hub/FileStore below.

---

## Slide 8 — Chat and Presence Execution Flow

### On slide

```text
alice                         server                         bob
  | ---- hello {user} --------> |                              |
  | <--- welcome {users,time} -- |                              |
  |                             | ---- presence join --------> |
  | ---- chat {text} ----------> |                              |
  | <--- chat {from,text,ts,seq} | ---- chat {same seq} ------> |
  |                             |                              |
  |                             | <--- disconnect ------------- |
  | <--- presence leave -------- |                              |
```

- Username claim is atomic inside `Hub.register_username`.
- Duplicate name → `name_taken` and that connection is closed.
- Unauthenticated clients may only send `hello`.
- The server owns `ts` and `seq`; clients cannot forge ordering.
- Broadcast includes the sender, so every participant sees the same stream.

### Speaker notes

The key point is consistency: the server assigns the sequence number, not the
client. All authenticated recipients get the same `seq` for the same event.
Presence join/leave uses the same broadcast path, so the roster and chat share
one ordered event stream. A duplicate username is rejected before the session
becomes authenticated. If a client sends chat before `hello`, it receives
`not_authenticated` and is closed.

---

## Slide 9 — File Upload Execution Flow

### On slide

```text
sender                                      server
  | ---- file_offer {id,name,size,sha256} ----> |
  | <--- file_ready {id, offset=0} ------------ |
  | ---- file_chunk {id, offset} + bytes ------> |
  | ---- ... ----------------------------------> |
  | ---- file_complete {id} -------------------> |
  | <--- file_stored {id, sha256} -------------- |
  | <--- file_available {metadata, seq} -------- |  (broadcast)
```

**Server checks**

- Transfer id format and uniqueness.
- Filename sanitization and length.
- Declared size within per-file and spool quotas.
- Contiguous offsets, non-empty chunks, chunk-size limit.
- Final byte count and SHA-256 match the offer.

**Commit rule:** write `<id>.part` → hash while writing → verify → flush →
atomic `File.Move` to `<id>.bin` → add to catalog.

### Speaker notes

The file is never visible to other clients until it is complete and verified.
The `.part` file is the isolation boundary: a failed, incomplete, or
disconnected upload is deleted and never enters the catalog. Hashing while
writing avoids a second full read. The atomic rename means a crash cannot expose
a half-written `.bin` as a valid file. This is “verify before publish.”

### Visual

Show the `.part` → verify → `.bin` promotion, with a red “discard” path.

---

## Slide 10 — File Download and Resume Flow

### On slide

```text
receiver                                    server
  | ---- file_get {id, offset} ----------------> |
  | <--- file_begin {name,size,sha256,offset} -- |
  | <--- file_chunk {id, offset} + bytes ------- |
  | <--- ... ----------------------------------- |
  | <--- file_end {id, sha256} ----------------- |
```

- Downloads stream from the committed catalog, never from `.part` files.
- Each client has a download worker and a bounded queue.
- The receiver writes a temporary `.part`, verifies size and digest, then
  renames it to a sanitized, unique name.
- Full download (`offset=0`) re-hashes the entire file.
- Suffix download verifies the received range and server digest, but cannot
  re-hash the missing prefix.
- Unknown id → `not_found`; offset past end → `bad_field`.

### Speaker notes

This slide explains the resume trade-off honestly. Resuming a suffix is useful
for large files, but the client no longer has the prefix, so it cannot recompute
the full SHA-256. It still checks the received byte count and the digest
metadata reported by the server. If full end-to-end integrity is required, the
client downloads from offset zero. The download worker uses blocking enqueue
with a timeout, so a slow receiver applies backpressure instead of growing
memory without limit.

---

## Slide 11 — Security, Validation, and Integrity

### On slide

**Four validation layers**

1. **Frame:** size bounds, UTF-8/JSON, protocol version, message type.
2. **Message:** field types, username syntax, chat length, transfer-id/digest
   formats, integer ranges, chunk size.
3. **Server:** authentication state, unique username, transfer ownership,
   catalog state, quotas.
4. **Storage:** contiguous offsets, declared-size bounds, SHA-256, disk errors.

**Other protections**

- Filename sanitization strips directory components and reserved names; the
  server stores files by transfer id, never by client filename.
- Errors carry a machine-readable `code` and, for transfers, a `ref` so the
  client can correlate the failure.
- Spool quotas and bounded queues limit resource exhaustion.

**Threat model:** integrity and fault isolation, not confidentiality.

- No TLS, passwords, ACLs, or audit log in this version.

### Speaker notes

Be precise about the security claim. The project implements input validation,
integrity checking, and fault isolation. It does not provide confidentiality:
traffic is plaintext on the LAN, any authenticated user can download any shared
file, and there is no account authentication. For production, add TLS, token or
password authentication, per-user authorization, rate limiting, and malware
scanning. Saying this clearly is stronger than overclaiming.

---

## Slide 12 — Failure Handling and Resiliency

### On slide

| Failure | Response |
|---|---|
| Malformed frame / JSON | `error`, close that client |
| Bad field / oversized chunk | `error` with `ref`, keep session |
| Duplicate username | `name_taken`, close handshake |
| Chat before `hello` | `not_authenticated`, close |
| Silent client | handshake or heartbeat timeout |
| Slow consumer | close after failed bounded enqueue |
| Disconnect mid-upload | abort and delete `.part` |
| Incomplete upload | delete `.part`, return error |
| SHA-256 mismatch | delete `.part`, `hash_mismatch` |
| Unknown transfer id | `not_found` |
| Disk error | `internal`, discard partial file |
| Server shutdown | stop accepting, close sessions, abort uploads |

**Key idea:** failures are scoped to one client or one transfer. The accept
loop, hub, and committed catalog remain available.

### Speaker notes

This is the resilience story. A malformed protocol frame closes only that
connection; ordinary file errors keep the session alive so the client can retry.
The reaper enforces handshake and heartbeat timeouts. Slow consumers are closed
instead of blocking the broadcaster. Upload cleanup runs on disconnect, hash
mismatch, incomplete size, disk error, TTL expiry, and shutdown. The server is
still a single process, so this is fault isolation, not high availability.

### Visual

Two-column diagram: “session-local failure” vs “transfer-local failure,” with
the accept loop and catalog shown as surviving.

---

## Slide 13 — Testing Strategy and Results

### On slide

**Six suites · 57 named PASS checks · 0 failures**

| Suite | Focus | Checks |
|---|---|---:|
| `unit` | Framing, strict validation, config, hub ordering, slow consumers | 20 |
| `module2` | Handshake, presence, ordered chat, ping, duplicate name, pre-auth rejection, malformed-client isolation, leave | 10 |
| `module3` | Upload/download, SHA-256, resume, zero-byte file, path traversal, hash mismatch, unknown id, disconnect cleanup, catalog | 11 |
| `cli` | Subprocess handshake, help, ping, incoming/outgoing chat, upload, download, clean quit | 8 |
| `gui` | Form construction, live connect, rendered chat, clean disconnect | 4 |
| `robustness` | Handshake/heartbeat timeouts, welcome ordering race, pin/TTL | 4 |

**Method**

- Each suite starts its own server on a free localhost port.
- Temporary spool and download directories; no interference with a demo.
- Raw sockets inject malformed frames and error paths.
- CLI is exercised as a real subprocess; GUI is driven through a real WinForms form.

**Result:** all 57 checks pass on .NET 8 / Windows 11; no tracebacks.

### Speaker notes

The tests are not just happy-path clicks. The unit suite checks framing and
validation directly. Module 2 checks ordering and malformed-client isolation.
Module 3 checks integrity, path traversal, resume, zero-byte files, disconnect
cleanup, and catalog state. The CLI test drives a real subprocess. The GUI test
constructs the real form, connects to a live server, and renders a chat message.
The robustness suite proves timeouts and pin/TTL behavior. Cross-language checks
also ran the Python CLI against the C# server and vice versa, covering chat,
ping, upload, and download in both directions.

### Visual

Test matrix or terminal screenshot with the PASS lines.

---

## Slide 14 — Live Demo Script

### On slide

1. Start the server on `127.0.0.1:5000`.
2. Join as `alice` in the CLI and `bob` in the GUI.
3. Send chat both ways; point out presence and timestamps.
4. Upload a file from the CLI; show `file_available` in both clients.
5. Download it from the GUI; compare the saved bytes/hash.
6. Try an unknown transfer id to show a correlated error.
7. Try a duplicate username to show handshake rejection.
8. Quit cleanly and show the presence leave.

**Shortcut:** double-click `run.cmd` (or run `.\run.ps1`) to start the server,
CLI, and GUI; click **Connect** in the GUI (host, port, and username are
prefilled).

**Backup:** if the live demo fails, show the verifier output or screenshots.

### Speaker notes

Keep this to two minutes. Narrate what the audience should notice: the same
`seq` on both clients, the file only appearing after `file_stored`, and the
error containing the transfer id. Have a pre-uploaded file and a second
terminal ready so the demo does not depend on typing speed. If the network or
GUI window misbehaves, switch to the verifier evidence without apology.

---

## Slide 15 — Limitations, Trade-offs, and Future Work

### On slide

| Current choice | Trade-off | Future option |
|---|---|---|
| Thread per connection | Simple, but not 10k clients | `async` sockets or thread pool |
| O(n) broadcast | Fine for LAN scale | Pub/sub or sharded hub |
| Local spool | No replication | Shared storage / SQLite catalog |
| No TLS/auth/ACL | Integrity, not confidentiality | TLS, tokens, per-user ACLs |
| Download resume only | Upload restart is all-or-nothing | Chunk-level upload resume |
| In-memory presence/chat | No durable history | Database + retention policy |
| Basic GUI | No progress/cancel | Progress bars, cancellation, reconnect |

**Lessons**

- Framing must be explicit; TCP gives no message boundaries.
- One writer per socket avoids interleaved frames.
- Sequence numbers belong on the server, not the client.
- Bounded queues turn slow consumers into a controlled failure.
- Integrity checks must happen before a file becomes visible.
- Cleanup paths deserve as much design attention as happy paths.

### Speaker notes

Close with engineering judgment, not apology. The current design is appropriate
for a classroom/LAN service and makes the distributed-systems mechanisms easy
to inspect. Scaling up would change the concurrency model, storage, and security
model. The lessons slide is a good place to invite questions about alternative
designs.

---

## Appendix A — Likely Professor Questions

### “Why not use `async`/`await`?”

Thread-per-connection is simpler to reason about for a teaching project and
isolates blocking disk I/O and hashing from the accept path. An async server
would reduce thread count and scale better, but file I/O and CPU-bound hashing
would still need care (offloading or async file APIs). The protocol and message
handlers could be reused with an async transport.

### “How exactly do you guarantee ordering?”

`Hub.Broadcast` increments the sequence counter and enqueues the same frame to
every authenticated client while holding the hub lock. Each client has a FIFO
send queue and a single writer thread, so frames leave in enqueue order. The
server owns timestamps and sequence numbers; clients cannot forge them.

### “What happens if two clients claim the same username?”

`Hub.RegisterUsername` checks and claims the name under one lock. The loser
receives `name_taken` and is disconnected. There is no window where both
clients believe they own the name.

### “How do you handle partial TCP reads?”

`recv_exact` loops on `recv_into` until the requested number of bytes arrives.
The 8-byte prefix tells the receiver exactly how many header and payload bytes
to read next. `recv_frame` rejects lengths outside the configured bounds.

### “How do you know a file is correct?”

The sender computes SHA-256 and sends it in `file_offer`. The server hashes
each accepted chunk, then compares the final byte count and digest before
committing. The receiver hashes the downloaded bytes and compares the digest
from `file_begin`/`file_end` before renaming the temporary file.

### “What happens if a client disconnects mid-upload?”

The session close path calls `FileStore.abort_owner`, which deletes every
in-progress `.part` file owned by that client. The transfer never enters the
catalog.

### “Why not put file bytes inside JSON as base64?”

Base64 expands data by roughly 33% and forces the receiver to decode before
writing. The binary payload keeps file transfer efficient and lets the JSON
header stay small and inspectable.

### “How would you scale to 10,000 clients?”

Replace thread-per-connection with an async or event-driven transport, shard
the hub, move the catalog to a database or shared storage, add TLS and
authentication, and introduce rate limiting and metrics. Broadcast fan-out
would need a pub/sub or sharded design.

### “What is the consistency model?”

Server-ordered best-effort broadcast for authenticated clients. All recipients
see the same sequence for a given event. There is no durable history, replay,
or cross-server replication. A client that cannot keep up is disconnected
rather than allowed to stall the broadcaster.

### “What about security?”

The current scope is integrity, input validation, and fault isolation. Traffic
is plaintext; there is no TLS, password authentication, per-user authorization,
or audit log. Those are explicit future work, not hidden assumptions.

---

## Appendix B — Code Evidence Map

| Behavior | Where to point |
|---|---|
| Frame layout and bounds | `Chat.Core/Protocol/FrameCodec.cs` — `WriteFrame`, `ReadFrame` |
| Message types and validation | `Chat.Core/Messages` — `MessageFactory`, `Validators` |
| Atomic username claim and ordered broadcast | `Chat.Core/Hub/Hub.cs` — `RegisterUsername`, `Broadcast` |
| Upload spool, SHA-256, atomic commit | `Chat.Core/Files/FileStore.cs` — `BeginOffer`, `WriteChunk`, `Complete` |
| Session threads and dispatch | `Chat.Core/Server/ClientSession.cs`, `ChatServer.cs` |
| Reaper and shutdown | `Chat.Core/Server/ChatServer.cs` — `ReaperLoop`, `Shutdown` |
| Reusable client and transfers | `Chat.Core/Client/ChatClient.cs` — `UploadFile`, `DownloadFile` |
| CLI prompt-safe console | `Chat.Cli/ConsoleOutput.cs`, `RawLineReader.cs`, `CliSession.cs` |
| GUI queue and keepalive | `Chat.Gui/MainForm.cs` — `PollEvents`, `KeepaliveTick`, `UiEventQueue.cs` |
| CLI keepalive | `Chat.Cli/CliSession.cs` — `StartKeepalive`, `KeepaliveLoop` |
| End-to-end evidence | `tests/Chat.Verification/UnitChecks.cs`, `Module2Checks.cs`, `Module3Checks.cs`, `CliChecks.cs`, `GuiChecks.cs`, `RobustnessChecks.cs` |

---

## Appendix C — Verification Commands and Results

Run from `D:\project_gui`:

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project tests/Chat.Verification -- all
```

Individual suites: `unit`, `module2`, `module3`, `cli`, `gui`, `robustness`.

Optional cross-language evidence (requires the Python reference in `chat/`):

```powershell
python verify_interop.py
```

**Observed result:** 57 named PASS checks, 0 failures, no tracebacks.

Representative evidence:

- Ordered chat: both clients receive the same `seq` and `msg_id`.
- Upload/download: 262,267-byte file downloaded and SHA-256 verified.
- Resume: download from offset 1,024 saved as `report.from-1024.txt`.
- Failure paths: hash mismatch, unknown id, path traversal, duplicate name,
  malformed frame, and disconnect mid-upload all handled.
- GUI: real WinForms form connected, rendered a message, and disconnected.
- Interop: Python CLI ↔ C# server and C# CLI ↔ Python server, both directions,
  including chat, ping, upload, and download.

---

## Appendix D — Demo Environment

```powershell
# Terminal 1 — server
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project src/Chat.Server -- --host 127.0.0.1 --port 5000 --spool-dir spool

# Terminal 2 — CLI
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project src/Chat.Cli -- --host 127.0.0.1 --port 5000 --username alice --download-dir downloads

# Terminal 3 — GUI
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project src/Chat.Gui -- --host 127.0.0.1 --port 5000 --username bob --download-dir downloads
```

**Operational limits to mention if asked:** 50 MiB per file, 500 MiB spool,
50 clients, 2 concurrent uploads and downloads per client, 1-hour file TTL,
10-second handshake timeout, 30-second heartbeat timeout, 60-second socket
timeout.
