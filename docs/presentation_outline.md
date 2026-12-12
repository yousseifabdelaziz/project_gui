# TCP Chat & File Transfer Server

## Presentation Outline

**Audience:** instructors, project reviewers, and teammates  
**Duration:** 20–25 minutes plus Q&A  
**Goal:** explain the design, demonstrate the working system, and justify the
concurrency, protocol, integrity, and failure-handling decisions.

---

## Slide 1 — Title

**Threaded TCP Chat and File Transfer Server**

- C# 12 on .NET 8 (BCL only)
- Thread-per-connection TCP server
- Interactive CLI and desktop GUI clients
- Store-and-forward file sharing with SHA-256 verification

**Speaker notes:** State the scope up front: a teaching-scale LAN service, not
an internet-facing product. The emphasis is on clean protocol design,
concurrency, and observable failure behavior.

---

## Slide 2 — Problem and Goals

**Problem**

- Build a small chat service that also transfers files reliably.
- Keep the implementation understandable and dependency-free.
- Make failures local: one bad client must not stop the server.

**Goals**

- Multiple clients can join with unique usernames.
- Chat and presence updates are ordered consistently for all recipients.
- Files are uploaded once, stored safely, and downloaded by any member.
- Corrupted or incomplete transfers are rejected, not silently accepted.
- The server remains responsive under slow or misbehaving clients.

**Non-goals**

- Internet-scale fan-out, federation, or durable message history.
- End-to-end encryption or account management in the current version.

---

## Slide 3 — Demonstration

Show two clients and one server:

1. Start the server on `127.0.0.1:5000`.
2. Join as `alice` in the CLI and `bob` in the GUI.
3. Exchange chat messages and observe presence updates.
4. Upload a file from the CLI; show the file event in both clients.
5. Download it from the GUI and compare the result.
6. Trigger a duplicate username and a bad transfer id to show error handling.

**Shortcut:** double-click `run.cmd` (or run `.\run.ps1`) to start all three;
click **Connect** in the GUI.

**Speaker notes:** Keep the demo script short. The verification scripts cover
the deeper edge cases.

---

## Slide 4 — Requirements and Constraints

| Area | Decision |
|---|---|
| Language | C# 12 / .NET 8 |
| Dependencies | Standard library only |
| Transport | TCP, one connection per client |
| Concurrency | Threads, bounded queues, locks |
| Message format | Length-prefixed JSON header + optional binary payload |
| File model | Store-and-forward on the server |
| Integrity | SHA-256 over the complete file |
| Client surfaces | CLI first, WinForms desktop GUI second |

**Talking point:** The constraints force explicit framing, explicit
synchronization, and a small, auditable codebase.

---

## Slide 5 — High-Level Architecture

```text
+-------------+        TCP         +---------------------------+
| CLI client  |<------------------>|        ChatServer         |
| GUI client  |                    |                           |
| ChatClient  |                    | accept loop               |
+-------------+                    |  +---------------------+  |
                                   |  | ClientSession       |  |
                                   |  | reader / writer /   |  |
                                   |  | downloader threads  |  |
                                   |  +---------------------+  |
                                   |  Hub (registry + seq)     |
                                   |  FileStore (spool + index)|
                                   +---------------------------+
```

- `ChatClient` is the reusable client library.
- `CliSession` and the WinForms `MainForm` are presentation layers over it.
- `ChatServer` owns connection lifecycle and dispatch.
- `Hub` owns the client registry and ordered broadcasts.
- `FileStore` owns uploads, committed files, quotas, and expiry.

---

## Slide 6 — Code Organization

| Module | Responsibility |
|---|---|
| `Chat.Core/Config` | Limits, timeouts, client/server settings |
| `Chat.Core/Protocol` | Frame encode/decode and `ProtocolException` |
| `Chat.Core/Messages` | Message constants, validation, constructors |
| `Chat.Core/Hub` | Thread-safe registry and ordered broadcast |
| `Chat.Core/Files` | Upload spool, catalog, SHA-256, cleanup |
| `Chat.Core/Server` | Sockets, sessions, dispatch, reaper |
| `Chat.Core/Client` | Reusable threaded client and transfer helpers |
| `Chat.Cli` | Prompt-safe interactive terminal client |
| `Chat.Gui` | WinForms desktop client |
| `Chat.Verification` | Unit, protocol, transfer, CLI, GUI, and robustness suites |

**Talking point:** Each module has one reason to change. The protocol and
validation rules are shared by server, CLI, GUI, and tests.

---

## Slide 7 — Connection Lifecycle and Threads

**Server threads**

- One accept thread.
- Per client: one reader, one writer, one download worker.
- One reaper for handshake and heartbeat timeouts.
- Background file cleanup on the reaper cadence.

**Client threads**

- One reader and one writer inside `ChatClient`.
- CLI/GUI transfer commands run on short-lived worker threads.

**Rules**

- Only the writer thread calls `send_frame`.
- All other code enqueues frames.
- The hub lock is never held while doing network I/O.
- Slow-consumer cleanup happens after the hub lock is released.

**Why:** It keeps socket writes serialized, avoids deadlocks, and isolates
blocking disk or network work from the accept path.

---

## Slide 8 — Wire Framing

```text
+----------------+----------------+----------------+----------------+
| header_len     | payload_len    | JSON header    | binary payload |
| 4 bytes, !I    | 4 bytes, !I    | UTF-8          | raw bytes      |
+----------------+----------------+----------------+----------------+
```

- The 8-byte prefix is two big-endian 32-bit lengths written with
  `BinaryPrimitives`.
- Header is a JSON object containing at least `v` and `type`.
- Payload is empty for control messages and raw file bytes for chunks.
- Limits: 64 KiB header, 1 MiB payload, 64 KiB file chunk.
- `recv_frame` rejects invalid versions, missing types, oversized frames, and
  malformed JSON before dispatch.

**Talking point:** TCP is a byte stream. The length prefix is what turns it
into messages; JSON alone is not a framing mechanism.

---

## Slide 9 — Message Catalog and Sequencing

**Control and social messages**

`hello`, `welcome`, `chat`, `presence`, `ping`, `pong`, `error`,
`server_shutdown`

**File messages**

`file_offer`, `file_ready`, `file_chunk`, `file_complete`, `file_stored`,
`file_available`, `file_get`, `file_begin`, `file_end`

**Sequencing**

- The server owns timestamps and assigns `seq` inside `Hub.broadcast`.
- Sequence assignment and enqueueing happen under one lock.
- Every authenticated recipient observes broadcasts in the same order.
- `seq` is present on chat, presence, and `file_available` events.

**Talking point:** Server-side timestamps prevent clients from forging event
order. Sequence numbers make ordering explicit rather than incidental.

---

## Slide 10 — Handshake, Chat, and Presence

```text
client                                  server
  | ---- hello {user} ------------------> |
  | <--- welcome {user, users, time} ---- |
  | <--- presence join (to others) ------ |
  | ---- chat {text} -------------------> |
  | <--- chat {from, text, ts, seq} ----- |  (all clients)
```

- Usernames are validated and claimed atomically in the hub.
- Duplicate names receive `name_taken` and are disconnected.
- Unauthenticated clients may only send `hello`.
- Chat is broadcast to all authenticated clients, including the sender.
- Presence join/leave is broadcast when a session becomes authenticated or
  is removed.

---

## Slide 11 — File Upload Flow

```text
sender                                  server
  | ---- file_offer {id, name, size, sha256} ---> |
  | <--- file_ready {id, offset=0} -------------- |
  | ---- file_chunk {id, offset=0} + bytes ------> |
  | ---- file_chunk {id, offset=65536} + bytes --> |
  | ---- file_complete {id} ---------------------> |
  | <--- file_stored {id, sha256} ---------------- |
  | <--- file_available {id, from, name, ...} --- | (broadcast)
```

**Server checks**

- Transfer id format and uniqueness.
- Filename sanitization and length.
- Declared size within limits and spool quota.
- Chunk offset is contiguous and does not exceed the declared size.
- Final size and SHA-256 match the offer.

**Talking point:** The `.part` file is only promoted to the catalog after
verification and a durable flush. A failed upload never becomes downloadable.

---

## Slide 12 — File Download and Resume

```text
receiver                                server
  | ---- file_get {id, offset} ----------------> |
  | <--- file_begin {name, size, sha256, offset} |
  | <--- file_chunk {id, offset} + bytes ------- |
  | <--- ... ----------------------------------- |
  | <--- file_end {id, sha256} ----------------- |
```

- Downloads are streamed from the committed catalog.
- The client writes to a temporary `.part` file and renames it on success.
- `offset` supports resumed suffix downloads.
- Full downloads verify the complete SHA-256; suffix downloads verify size
  and the server-reported digest, but cannot re-hash the missing prefix.
- Download names are sanitized and de-duplicated on the client.

---

## Slide 13 — FileStore Design

**Two maps**

- `_incoming`: active uploads keyed by transfer id.
- `_catalog`: committed files keyed by transfer id.

**Disk layout**

```text
spool/
  <transfer-id>.part   # in progress
  <transfer-id>.bin    # committed
```

- Storage paths never use the user-supplied filename.
- A durable flush then atomic `File.Move` gives an atomic promotion.
- TTL cleanup removes expired catalog entries and orphan spool files.
- Spool quota is enforced before a new upload starts.
- Uploads are aborted when the owning session disconnects.

---

## Slide 14 — Concurrency and Ordering

**Hub**

- One monitor lock protects the session and username maps.
- `broadcast` increments the sequence counter and enqueues to every
  authenticated client while holding the lock.
- Queue-full clients are collected and closed after the lock is released.

**Sessions**

- Bounded send queue provides backpressure.
- The writer owns the socket write path.
- The downloader owns file streaming for that client.
- Reader dispatch is synchronous, so a client's chunks stay in order.

**FileStore**

- Catalog/incoming maps use a lock.
- Each upload has its own lock for chunk/complete/abort races.
- Lock ordering is consistent: transfer lock before store lock.

---

## Slide 15 — Security Mechanisms

**Implemented**

- Username syntax and length validation; unique claims.
- Strict field validation for every message type.
- Transfer ids and digests must match exact lowercase hex formats.
- Integer size/offset checks and chunk-size limits.
- Filename sanitization:
  - strips directory components,
  - removes Windows-reserved characters and names,
  - enforces length,
  - never used as a server path.
- SHA-256 end-to-end integrity and spool quotas.
- Malformed clients are isolated and disconnected.
- Error messages carry a `ref` so clients can correlate failures.

**Limits and future work**

- No TLS: traffic is plaintext on the LAN.
- No password or account authentication.
- Any authenticated user may download any shared file.
- No per-user authorization or audit log.
- For production: TLS, authentication, ACLs, rate limiting, virus scanning.

**Talking point:** Be explicit about the threat model. The current security
work is integrity, input validation, and fault isolation—not confidentiality.

---

## Slide 16 — Failure Handling and Resiliency

| Failure | Response |
|---|---|
| Malformed frame / JSON | Send `error`, close that client |
| Bad field or oversized chunk | Send `error` with `ref`, keep session |
| Duplicate username | `name_taken`, close handshake |
| Chat before hello | `not_authenticated`, close |
| Silent client | Handshake or heartbeat timeout |
| Slow consumer | Close after failed bounded enqueue |
| Disconnect mid-upload | Abort and delete `.part` |
| Incomplete upload | Delete `.part`, return error |
| SHA-256 mismatch | Delete `.part`, return `hash_mismatch` |
| Unknown transfer id | `not_found` with `ref` |
| Disk error | `internal` error, discard partial file |
| Server shutdown | Stop accepting, close sessions, abort uploads |

**Key idea:** Failures are scoped to one client or one transfer. The accept
loop, hub, and committed catalog remain available.

---

## Slide 17 — Testing and Verification

**Automated checks: six suites, 57 checks**

- `unit` — framing, validation, config, hub ordering, slow consumers.
- `module2` — handshake, presence, ordered chat, ping, duplicate names,
  pre-auth rejection, malformed-client isolation.
- `module3` — upload/download, SHA-256, resume, zero-byte files, filename
  traversal, hash mismatch, unknown ids, disconnect cleanup.
- `cli` — real subprocess handshake, help, ping, chat, upload, download, quit.
- `gui` — construct the real WinForms form, connect, render chat, disconnect.
- `robustness` — handshake/heartbeat timeouts, welcome ordering race, pin/TTL.

**What the tests prove**

- The protocol is framed correctly and rejects bad input.
- Broadcast ordering is consistent across clients.
- Files only become available after verification.
- One broken client does not stop the server.

---

## Slide 18 — Performance, Scalability, and Trade-offs

**Current design**

- Thread per connection is simple and readable.
- Suitable for a classroom/LAN deployment (tens of clients).
- Bounded queues prevent unbounded memory growth.
- 64 KiB chunks balance syscall overhead and responsiveness.

**Limits**

- Thread count grows with clients; not ideal for thousands of connections.
- Broadcast is O(n) per message.
- Files are stored on local disk; no replication.
- No compression or delta transfer.

**Future options**

- `async` sockets or a thread pool for higher concurrency.
- TLS and token-based authentication.
- Persistent metadata database and retention policies.
- Chunk-level resume for uploads.
- Per-user file permissions and audit logging.

---

## Slide 19 — Lessons Learned

- Framing must be explicit; TCP gives no message boundaries.
- A single writer per socket avoids interleaved frames.
- Sequence numbers belong on the server, not the client.
- Bounded queues turn slow consumers into a controlled failure.
- Integrity checks must happen before a file becomes visible.
- Cleanup paths deserve as much design attention as happy paths.
- A reusable client library makes CLI and GUI thin and consistent.

---

## Slide 20 — Q&A

**Backup discussion points**

- Why not send files as base64 inside JSON?
- Why is the hub lock released before closing slow consumers?
- How would TLS change the framing and handshake?
- What would upload resume require?
- How would the design change for 10,000 clients?

---

## Appendix A — Error Codes

| Code | Meaning |
|---|---|
| `bad_frame` | Invalid frame prefix or payload shape |
| `bad_json` | Header is not valid UTF-8 JSON |
| `bad_type` | Missing or unsupported message type |
| `bad_field` | Invalid field value or type |
| `not_authenticated` | Message sent before `hello` |
| `name_taken` | Username already claimed |
| `too_large` | Header, payload, chunk, or file limit exceeded |
| `not_found` | Unknown transfer id |
| `busy` | Transfer id in use, spool full, or too many transfers |
| `hash_mismatch` | SHA-256 does not match the offer |
| `slow_consumer` | Client queue could not keep up |
| `internal` | Server-side disk or unexpected failure |

---

## Appendix B — Demo Checklist

- [ ] Start server with a clean spool directory.
- [ ] Join CLI as `alice`, GUI as `bob`.
- [ ] Send chat both ways; point out timestamps and `seq`.
- [ ] Upload a file from the CLI; show `file_available` in both clients.
- [ ] Download from the GUI; verify the saved file.
- [ ] Try `/download deadbeef` to show a correlated error.
- [ ] Try a duplicate username to show handshake rejection.
- [ ] Quit cleanly and show presence leave.
