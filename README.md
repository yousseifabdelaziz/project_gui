# Chat & File Transfer (.NET 8)

A threaded TCP chat and file-transfer system migrated from Python to C#. The
project contains a console server, a terminal client, a WinForms desktop client,
and a verification program that exercises all of them end to end.

The wire protocol is unchanged from the original Python implementation, so the
Python and C# clients/servers can interoperate. The Python sources remain in
`chat/` as a compatibility reference.

## Features

- Unique usernames with join/leave presence updates
- Ordered chat broadcasts shared by every client
- Store-and-forward file sharing
- SHA-256 verification of uploads and full downloads
- Resumable suffix downloads (`offset` support)
- Atomic `.part` → `.bin` commit and TTL cleanup
- Bounded queues, heartbeat/handshake timeouts, and slow-client isolation
- Automatic keepalive in both clients, so idle sessions stay connected
- Prompt-safe interactive CLI with background transfers
- WinForms GUI with a bounded UI event queue and automatic keepalive

## Requirements

- Windows 10/11
- .NET 8 SDK

This machine has the SDK installed at:

```text
C:\Users\DUBAI STORE\.dotnet\dotnet.exe
```

The examples below use that path. If `dotnet` is already on your `PATH`, you can
use `dotnet` instead.

## Build

```powershell
cd D:\project_gui
& "$env:USERPROFILE\.dotnet\dotnet.exe" build Chat.sln
```

Expected result: `0 Warning(s)`, `0 Error(s)`.

## Quick start

Double-click **run.cmd** (not `run.ps1`, which Windows opens in an editor by
default) to build and launch the demo. Or, from a PowerShell window:

```powershell
cd D:\project_gui
.\run.ps1
```

Either way, this opens the server, a terminal client, and the GUI in separate
windows. The server window must stay open; press `Ctrl+C` there to stop the
demo. Use `-NoGui` to skip the desktop client, or `-Port 5070` to avoid a busy
port:

```powershell
.\run.ps1 -Port 5070
```

If Windows PowerShell refuses to run local scripts, either use `run.cmd` or
allow locally created scripts for your account once:

```powershell
Set-ExecutionPolicy -Scope CurrentUser RemoteSigned
```

To build and run the full verification suite, use `.\verify.ps1`:

```powershell
cd D:\project_gui
.\verify.ps1
```

Add `-Interop` to also run the Python cross-language check, or `-Suite unit`
to run one suite:

```powershell
.\verify.ps1 -Interop
.\verify.ps1 -Suite cli
```

## Run

### 1. Server

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project src/Chat.Server -- `
    --host 127.0.0.1 --port 5000 --spool-dir spool
```

Options: `--host`, `--port`, `--max-clients`, `--spool-dir`, `--log-level`.
Press `Ctrl+C` to stop. The server is the only component that needs to run on a
known port.

### 2. Terminal client

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project src/Chat.Cli -- `
    --host 127.0.0.1 --port 5000 --username alice --download-dir downloads
```

Commands:

```text
/help                    show help
/quit                    leave the chat
/upload <path>           upload a file
/download <id> [name]    download a shared file (id prefix accepted)
/ping                    measure a round trip
```

Anything else is sent as a chat message. Use `//text` to send a message that
starts with `/`.

### 3. GUI client

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project src/Chat.Gui -- `
    --host 127.0.0.1 --port 5000 --username bob --download-dir downloads
```

Enter a username, optionally choose a download folder, and click **Connect**.
The **Shared files** list is populated by `file_available` broadcasts; select an
entry and click **Download**.

## Demo script (2 minutes)

1. Start the server.
2. Join as `alice` in the CLI and `bob` in the GUI (`run.ps1`/`run.cmd` prefills
   the GUI fields; click **Connect**).
3. Send a chat message each way and point out the presence list.
4. Upload a file from the CLI with `/upload <path>`.
5. Select the new row in the GUI and click **Download**.
6. Compare the source and downloaded files (`Get-FileHash`).
7. Run `/ping` in the CLI and disconnect/reconnect the GUI.
8. In a third terminal, run the verifier for the automated evidence.

## Verification

Run all six suites (57 checks):

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project tests/Chat.Verification -- all
```

Or run one suite:

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project tests/Chat.Verification -- unit
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project tests/Chat.Verification -- module2
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project tests/Chat.Verification -- module3
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project tests/Chat.Verification -- cli
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project tests/Chat.Verification -- gui
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project tests/Chat.Verification -- robustness
```

The harness starts its own servers on free localhost ports and uses temporary
spool/download directories, so it is safe to run during a demo. The original
Python verifiers (`verify_module2.py`, `verify_module3.py`, `verify_cli.py`,
`verify_gui.py`, `verify_robustness.py`) remain next to the reference
implementation; `Chat.Verification` is the authoritative suite for the C# port.

Optional cross-language check (uses the Python sources in `chat/` as the
compatibility oracle):

```powershell
python verify_interop.py
```

This runs the Python CLI against the C# server and the C# CLI against the
Python server, covering chat, ping, upload, and download in both directions.

## Limits

| Setting | Default |
|---|---|
| Port | 5000 |
| Max clients | 50 |
| Max file size | 50 MiB |
| Max spool size | 500 MiB |
| Chunk size | 64 KiB |
| Max uploads/downloads per client | 2 / 2 |
| Chat text | 2000 characters |
| Username | 1–32 characters, no spaces/control characters |
| File retention | 1 hour, cleanup every 60 s |
| Heartbeat | 10 s interval, 30 s timeout |
| Handshake timeout | 10 s |

## Wire Protocol

Each frame is an 8-byte prefix followed by a UTF-8 JSON header and optional raw
payload:

```text
+----------------+----------------+----------------+----------------+
| header_len     | payload_len    | JSON header    | binary payload |
| 4 bytes, BE    | 4 bytes, BE    | UTF-8          | raw bytes      |
+----------------+----------------+----------------+----------------+
```

- Max header: 64 KiB; max payload: 1 MiB.
- Protocol version: `1`.
- Control messages are JSON-only; `file_chunk` carries raw bytes.
- Errors carry `code` and, for file operations, `ref`.

See `docs/technical_guide.md` for the full design and failure-handling notes.

## Project Layout

```text
Chat.sln
run.cmd               double-click launcher for run.ps1
run.ps1               build + launch server, CLI, and GUI for a demo
verify.ps1            build + run the verification suites
src/
  Chat.Core/          protocol, validation, hub, file store, server, client
  Chat.Server/        console host
  Chat.Cli/           interactive/piped terminal client
  Chat.Gui/           WinForms desktop client
tests/
  Chat.Verification/  six end-to-end suites plus raw-frame tests
chat/                 original Python implementation (reference oracle)
docs/                 technical guide and presentation material
verify_interop.py     cross-language CLI/server interoperability check
```

## Notes

- The server binds to `0.0.0.0` by default; for a classroom demo,
  `127.0.0.1` is usually the safest choice.
- Text files are transferred byte-for-byte; there is no line-ending conversion.
- SHA-256 protects against accidental corruption and truncated transfers, not
  against a malicious server or a man-in-the-middle. TLS is listed as an
  extension point in the technical guide.
- Transfer IDs are 32 lowercase hex characters. The CLI displays the first eight
  characters and accepts unique prefixes.
