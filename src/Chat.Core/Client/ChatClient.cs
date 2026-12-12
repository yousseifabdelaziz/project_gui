using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Chat.Core.Config;
using Chat.Core.Logging;
using Chat.Core.Messages;
using Chat.Core.Protocol;

namespace Chat.Core.Client;

/// <summary>
/// One connection to the chat server, with blocking upload and download
/// helpers.  All network I/O runs on the reader/writer threads; callers only
/// enqueue frames and wait on per-transfer events.
/// </summary>
public sealed class ChatClient
{
    private sealed class SendItem
    {
        public static readonly SendItem Stop = new();

        private SendItem()
        {
            IsStop = true;
            Header = new JsonObject();
            Payload = Array.Empty<byte>();
        }

        public SendItem(JsonObject header, byte[]? payload)
        {
            Header = header;
            Payload = payload ?? Array.Empty<byte>();
        }

        public bool IsStop { get; }
        public JsonObject Header { get; }
        public byte[] Payload { get; }
    }

    private sealed class UploadState
    {
        public required string Path { get; init; }
        public required long Size { get; init; }
        public required string Sha256 { get; init; }
        public ManualResetEventSlim Ready { get; } = new(false);
        public ManualResetEventSlim Stored { get; } = new(false);
        public ClientError? Error { get; set; }
        public long ReadyOffset { get; set; }
        public string StoredSha256 { get; set; } = string.Empty;
    }

    private sealed class DownloadState
    {
        public required string DestDir { get; init; }
        public required string? RequestedName { get; init; }
        public required long Offset { get; init; }
        public object Gate { get; } = new();
        public ManualResetEventSlim Done { get; } = new(false);
        public ClientError? Error { get; set; }
        public string? Result { get; set; }
        public string Filename { get; set; } = string.Empty;
        public long Size { get; set; }
        public string Sha256 { get; set; } = string.Empty;
        public long Received { get; set; }
        public IncrementalHash? Hasher { get; set; }
        public FileStream? Handle { get; set; }
        public string? PartPath { get; set; }
    }

    private readonly object _lock = new();
    private readonly BlockingCollection<SendItem> _sendQueue;
    private readonly Dictionary<string, UploadState> _uploads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DownloadState> _downloads = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _ignoredOrder = new();
    private readonly HashSet<string> _ignored = new(StringComparer.Ordinal);
    private readonly ManualResetEventSlim _welcomeEvent = new(false);

    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private Thread? _reader;
    private Thread? _writer;
    private volatile bool _closed;
    private bool _intentionalClose;
    private bool _closeNotified;
    private ClientError? _handshakeError;
    private JsonObject? _lastPong;

    public ClientConfig Config { get; }
    public string Username { get; }
    public JsonObject? Welcome { get; private set; }
    public Action<JsonObject, byte[]>? OnEvent { get; set; }
    public Action<ClientError>? OnClose { get; set; }

    public ChatClient(
        ClientConfig? config = null,
        string username = "",
        Action<JsonObject, byte[]>? onEvent = null,
        Action<ClientError>? onClose = null)
    {
        Config = config ?? new ClientConfig();
        Username = username;
        OnEvent = onEvent;
        OnClose = onClose;
        _sendQueue = new BlockingCollection<SendItem>(Config.SendQueueMaxSize);
    }

    public bool Connected => !_closed && _welcomeEvent.IsSet;

    /// <summary>Connect, complete the handshake, and return the welcome header.</summary>
    public JsonObject Connect(double? timeout = null)
    {
        if (_tcp is not null)
        {
            throw new InvalidOperationException("client is already connected");
        }
        if (_closed)
        {
            throw new InvalidOperationException("client has already been closed");
        }
        if (string.IsNullOrEmpty(Username))
        {
            throw new ClientError("bad_field", "a username is required");
        }

        var waitSeconds = timeout ?? Config.SocketTimeout.TotalSeconds;
        var tcp = new TcpClient();
        try
        {
            using var cts = new CancellationTokenSource(
                TimeSpan.FromSeconds(waitSeconds));
            tcp.ConnectAsync(Config.Host, Config.Port, cts.Token)
                .AsTask()
                .GetAwaiter()
                .GetResult();
        }
        catch (OperationCanceledException)
        {
            tcp.Dispose();
            throw new ClientError("connect_failed", "connection timed out");
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            tcp.Dispose();
            throw new ClientError("connect_failed", ex.Message);
        }

        try
        {
            tcp.NoDelay = true;
            tcp.ReceiveTimeout = (int)Config.SocketTimeout.TotalMilliseconds;
            tcp.SendTimeout = (int)Config.SocketTimeout.TotalMilliseconds;
        }
        catch (SocketException)
        {
            tcp.Dispose();
            throw;
        }

        _tcp = tcp;
        _stream = tcp.GetStream();
        _writer = new Thread(WriteLoop)
        {
            IsBackground = true,
            Name = $"client-writer-{Username}",
        };
        _reader = new Thread(ReadLoop)
        {
            IsBackground = true,
            Name = $"client-reader-{Username}",
        };
        _writer.Start();
        _reader.Start();

        Enqueue(MessageFactory.MakeHello(Username));

        if (!_welcomeEvent.Wait(TimeSpan.FromSeconds(waitSeconds)))
        {
            Close();
            throw new ClientError("timeout", "handshake timed out");
        }
        if (_handshakeError is not null)
        {
            var error = _handshakeError;
            Close();
            throw error;
        }

        return Welcome ?? new JsonObject();
    }

    /// <summary>Stop the worker threads and close the socket.</summary>
    public void Close()
    {
        if (_closed)
        {
            return;
        }

        lock (_lock)
        {
            _intentionalClose = true;
        }
        _closed = true;
        AbortConnection();

        foreach (var thread in new[] { _reader, _writer })
        {
            if (thread is not null && thread != Thread.CurrentThread && thread.IsAlive)
            {
                thread.Join(2000);
            }
        }

        FailAll(new ClientError("connection_lost", "client closed"));
    }

    // ------------------------------------------------------------------
    // Chat and presence
    // ------------------------------------------------------------------

    public void SendChat(string text)
    {
        if (_handshakeError is not null)
        {
            throw _handshakeError;
        }
        if (Welcome is null)
        {
            throw new ClientError(ErrorCodes.NotAuthenticated, "not connected");
        }
        if (text.Trim().Length == 0)
        {
            throw new ClientError("bad_field", "text must be a non-empty string");
        }
        if (Validators.RuneCount(text) > Config.MaxChatChars)
        {
            throw new ClientError(
                "too_large",
                $"text exceeds {Config.MaxChatChars} characters");
        }

        Enqueue(
            MessageFactory.MakeChat(
                MessageFactory.NewMessageId(),
                Username,
                text,
                UtcClock.UtcNow()));
    }

    /// <summary>Send a ping and wait for the matching pong.</summary>
    public JsonObject Ping(double timeout = 5.0)
    {
        if (Welcome is null)
        {
            throw new ClientError(ErrorCodes.NotAuthenticated, "not connected");
        }

        var clientTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Enqueue(MessageFactory.MakePing(JsonValue.Create(clientTs)));

        var deadline = Environment.TickCount64 + (long)(timeout * 1000);
        while (Environment.TickCount64 < deadline)
        {
            JsonObject? pong;
            lock (_lock)
            {
                pong = _lastPong;
            }
            if (pong is not null && JsonHelpers.GetInt64(pong, "ts") == clientTs)
            {
                return pong;
            }
            Thread.Sleep(10);
        }

        throw new ClientError("timeout", "pong not received");
    }

    // ------------------------------------------------------------------
    // Uploads
    // ------------------------------------------------------------------

    public UploadResult UploadFile(string path, double? timeout = null)
    {
        if (Welcome is null)
        {
            throw new ClientError(ErrorCodes.NotAuthenticated, "not connected");
        }

        var source = Path.GetFullPath(path);
        if (!File.Exists(source))
        {
            throw new ClientError("bad_field", $"not a regular file: {source}");
        }

        var size = new FileInfo(source).Length;
        if (size > Config.MaxFileSize)
        {
            throw new ClientError(
                "too_large",
                $"file exceeds {Config.MaxFileSize} bytes");
        }

        var waitSeconds = timeout ?? Config.SocketTimeout.TotalSeconds;
        var sha256 = Sha256File(source);
        var transferId = MessageFactory.NewTransferId();
        var upload = new UploadState
        {
            Path = source,
            Size = size,
            Sha256 = sha256,
        };

        lock (_lock)
        {
            _uploads[transferId] = upload;
        }

        try
        {
            Enqueue(
                MessageFactory.MakeFileOffer(
                    transferId,
                    Path.GetFileName(source),
                    size,
                    sha256));

            if (!upload.Ready.Wait(TimeSpan.FromSeconds(waitSeconds)))
            {
                throw new ClientError("timeout", "server did not accept the offer");
            }
            if (upload.Error is not null)
            {
                throw upload.Error;
            }
            if (upload.ReadyOffset != 0)
            {
                throw new ClientError(
                    "bad_field",
                    "the server requested an unsupported upload offset");
            }

            using (var handle = new FileStream(
                       source,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.Read,
                       64 * 1024,
                       FileOptions.SequentialScan))
            {
                var buffer = new byte[Config.ChunkSize];
                long position = 0;
                while (true)
                {
                    var read = handle.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        break;
                    }
                    // Copy the chunk: the queue may not have been drained when
                    // the next read reuses this buffer.
                    var chunk = buffer.AsSpan(0, read).ToArray();
                    EnqueueWait(
                        MessageFactory.MakeFileChunk(transferId, position),
                        chunk,
                        waitSeconds);
                    position += read;
                }
            }

            Enqueue(MessageFactory.MakeFileComplete(transferId));
            if (!upload.Stored.Wait(TimeSpan.FromSeconds(waitSeconds)))
            {
                throw new ClientError("timeout", "server did not confirm the upload");
            }
            if (upload.Error is not null)
            {
                throw upload.Error;
            }

            return new UploadResult(
                transferId,
                string.IsNullOrEmpty(upload.StoredSha256)
                    ? sha256
                    : upload.StoredSha256,
                size);
        }
        finally
        {
            lock (_lock)
            {
                _uploads.Remove(transferId);
            }
        }
    }

    // ------------------------------------------------------------------
    // Downloads
    // ------------------------------------------------------------------

    /// <summary>
    /// Download a stored file (or a suffix of it) and return its local path.
    /// With <paramref name="offset"/> greater than zero the result is saved
    /// under a name such as ``report.from-1024.pdf``.
    /// </summary>
    public string DownloadFile(
        string transferId,
        string? destDir = null,
        string? filename = null,
        long offset = 0,
        double? timeout = null)
    {
        if (Welcome is null)
        {
            throw new ClientError(ErrorCodes.NotAuthenticated, "not connected");
        }
        if (offset < 0)
        {
            throw new ClientError(
                "bad_field",
                "offset must be a non-negative integer");
        }

        var targetDir = Path.GetFullPath(destDir ?? Config.DownloadDir);
        try
        {
            Directory.CreateDirectory(targetDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ClientError(
                "internal",
                $"cannot create {targetDir}: {ex.Message}");
        }

        var download = new DownloadState
        {
            DestDir = targetDir,
            RequestedName = filename,
            Offset = offset,
        };

        lock (_lock)
        {
            if (_downloads.ContainsKey(transferId))
            {
                throw new ClientError(
                    "busy",
                    "a download for this transfer is already pending");
            }
            ForgetIgnoredLocked(transferId);
            _downloads[transferId] = download;
        }

        try
        {
            Enqueue(MessageFactory.MakeFileGet(transferId, offset));
            var waitSeconds = timeout ?? Config.SocketTimeout.TotalSeconds;
            if (!download.Done.Wait(TimeSpan.FromSeconds(waitSeconds)))
            {
                throw new ClientError("timeout", "download did not complete");
            }
            if (download.Error is not null)
            {
                throw download.Error;
            }
            if (download.Result is null)
            {
                throw new ClientError(
                    "internal",
                    "download finished without a file");
            }
            return download.Result;
        }
        finally
        {
            lock (_lock)
            {
                _downloads.Remove(transferId);
                // Keep a small history so late frames for an abandoned
                // download are silently ignored instead of surfacing as UI
                // events.
                if (!_ignored.Contains(transferId))
                {
                    _ignored.Add(transferId);
                    _ignoredOrder.AddLast(transferId);
                    while (_ignoredOrder.Count > 64)
                    {
                        var oldest = _ignoredOrder.First!.Value;
                        _ignoredOrder.RemoveFirst();
                        _ignored.Remove(oldest);
                    }
                }
            }
            CloseDownloadFiles(download);
        }
    }

    // ------------------------------------------------------------------
    // Worker threads
    // ------------------------------------------------------------------

    private void ReadLoop()
    {
        try
        {
            while (!_closed)
            {
                var frame = FrameCodec.ReadFrame(_stream!);
                Dispatch(frame.Header, frame.Payload);
            }
        }
        catch (Exception ex) when (
            ex is IOException or SocketException or ProtocolException or ObjectDisposedException)
        {
            if (!_closed)
            {
                Log.Warn($"client reader stopped: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            Log.Exception("unexpected client reader error", ex);
        }
        finally
        {
            HandleWorkerStopped();
        }
    }

    private void WriteLoop()
    {
        try
        {
            while (true)
            {
                if (!_sendQueue.TryTake(out var item, 500))
                {
                    if (_closed)
                    {
                        break;
                    }
                    continue;
                }
                if (item.IsStop)
                {
                    break;
                }
                FrameCodec.WriteFrame(_stream!, item.Header, item.Payload);
            }
        }
        catch (Exception ex) when (
            ex is IOException or SocketException or ProtocolException or ObjectDisposedException)
        {
            if (!_closed)
            {
                Log.Warn($"client writer stopped: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            Log.Exception("unexpected client writer error", ex);
        }
        finally
        {
            HandleWorkerStopped();
        }
    }

    private void HandleWorkerStopped()
    {
        _closed = true;
        AbortConnection();
        FailAll(new ClientError("connection_lost", "connection closed"));
    }

    private void AbortConnection()
    {
        try
        {
            _sendQueue.TryAdd(SendItem.Stop);
        }
        catch (InvalidOperationException)
        {
            // Queue already completed or disposed.
        }

        var tcp = _tcp;
        if (tcp is null)
        {
            return;
        }

        // Another thread may have disposed the client between the null check
        // and the shutdown call; TcpClient.Client can return null after
        // Dispose, so resolve the socket defensively.
        Socket? socket = null;
        try
        {
            socket = tcp.Client;
        }
        catch (ObjectDisposedException)
        {
            // Already closed by another thread.
        }

        if (socket is not null)
        {
            try
            {
                socket.Shutdown(SocketShutdown.Both);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Best effort.
            }
        }
        try
        {
            tcp.Close();
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Best effort.
        }
    }

    // ------------------------------------------------------------------
    // Frame dispatch
    // ------------------------------------------------------------------

    private void Dispatch(JsonObject header, byte[] payload)
    {
        var msgType = JsonHelpers.GetString(header, "type");

        switch (msgType)
        {
            case MessageTypes.Welcome:
                Welcome = header;
                _welcomeEvent.Set();
                return;

            case MessageTypes.Pong:
                lock (_lock)
                {
                    _lastPong = header;
                }
                return;

            case MessageTypes.Error:
                HandleError(header, payload);
                return;

            case MessageTypes.FileReady:
                HandleReady(header);
                return;

            case MessageTypes.FileStored:
                HandleStored(header);
                return;

            case MessageTypes.FileBegin:
                HandleBegin(header);
                return;

            case MessageTypes.FileChunk:
                HandleChunk(header, payload);
                return;

            case MessageTypes.FileEnd:
                HandleEnd(header);
                return;

            default:
                Emit(header, payload);
                return;
        }
    }

    private void HandleError(JsonObject header, byte[] payload)
    {
        var error = new ClientError(
            JsonHelpers.GetString(header, "code") ?? "error",
            JsonHelpers.GetString(header, "detail") ?? string.Empty);

        var reference = JsonHelpers.GetString(header, "ref");
        if (reference is not null)
        {
            if (FailPending(reference, error))
            {
                return;
            }

            bool ignored;
            lock (_lock)
            {
                ignored = _ignored.Contains(reference);
            }
            if (ignored)
            {
                return;
            }
        }

        if (!_welcomeEvent.IsSet)
        {
            _handshakeError = error;
            _welcomeEvent.Set();
            return;
        }

        Emit(header, payload);
    }

    private void Emit(JsonObject header, byte[] payload)
    {
        var callback = OnEvent;
        if (callback is null)
        {
            return;
        }
        try
        {
            callback(header, payload);
        }
        catch (Exception ex)
        {
            Log.Exception("on_event callback failed", ex);
        }
    }

    private void HandleReady(JsonObject header)
    {
        var transferId = JsonHelpers.GetString(header, "transfer_id");
        if (transferId is null)
        {
            return;
        }

        UploadState? upload;
        lock (_lock)
        {
            upload = _uploads.GetValueOrDefault(transferId);
        }
        if (upload is null)
        {
            return;
        }

        upload.ReadyOffset = JsonHelpers.GetInt64(header, "offset") ?? 0;
        upload.Ready.Set();
    }

    private void HandleStored(JsonObject header)
    {
        var transferId = JsonHelpers.GetString(header, "transfer_id");
        if (transferId is null)
        {
            return;
        }

        UploadState? upload;
        lock (_lock)
        {
            upload = _uploads.GetValueOrDefault(transferId);
        }
        if (upload is null)
        {
            return;
        }

        var digest = JsonHelpers.GetString(header, "sha256");
        if (digest is not null)
        {
            upload.StoredSha256 = digest;
        }
        upload.Stored.Set();
    }

    private void HandleBegin(JsonObject header)
    {
        var transferId = JsonHelpers.GetString(header, "transfer_id");
        DownloadState? download = null;
        if (transferId is not null)
        {
            lock (_lock)
            {
                download = _downloads.GetValueOrDefault(transferId);
            }
        }
        if (download is null || transferId is null)
        {
            Log.Debug("ignoring file_begin for unknown transfer");
            return;
        }

        string filename;
        long size;
        string sha256;
        long offset;
        try
        {
            filename = Validators.SanitizeFilename(
                JsonHelpers.GetString(header, "filename"),
                Config.MaxFilenameChars);
            size = JsonHelpers.GetInt64(header, "size")
                ?? throw new FormatException("size must be an integer");
            sha256 = JsonHelpers.GetString(header, "sha256")
                ?? throw new FormatException("sha256 must be a string");
            offset = JsonHelpers.GetInt64(header, "offset")
                ?? throw new FormatException("offset must be an integer");
            if (size < 0 || offset < 0)
            {
                throw new FormatException("size and offset must be non-negative");
            }
            if (offset != download.Offset)
            {
                throw new FormatException(
                    $"server resumed at {offset}, expected {download.Offset}");
            }
        }
        catch (Exception ex) when (ex is MessageError or FormatException)
        {
            FailDownload(
                download,
                new ClientError("bad_frame", $"invalid file_begin: {ex.Message}"));
            return;
        }

        var partPath = Path.Combine(download.DestDir, $".{transferId}.part");
        FileStream handle;
        try
        {
            handle = new FileStream(
                partPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FailDownload(
                download,
                new ClientError("internal", $"cannot create {partPath}: {ex.Message}"));
            return;
        }

        lock (download.Gate)
        {
            download.Filename = filename;
            download.Size = size;
            download.Sha256 = sha256;
            download.Received = offset;
            download.Hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            download.Handle = handle;
            download.PartPath = partPath;
        }
    }

    private void HandleChunk(JsonObject header, byte[] payload)
    {
        var transferId = JsonHelpers.GetString(header, "transfer_id");
        if (transferId is null)
        {
            return;
        }

        DownloadState? download;
        lock (_lock)
        {
            download = _downloads.GetValueOrDefault(transferId);
        }
        if (download is null)
        {
            return;
        }

        ClientError? failure = null;
        lock (download.Gate)
        {
            if (download.Handle is null || download.Error is not null)
            {
                return;
            }

            var offset = JsonHelpers.GetInt64(header, "offset");
            if (offset is null || offset.Value != download.Received)
            {
                failure = new ClientError("bad_frame", "non-contiguous file chunk");
            }
            else if (download.Received + payload.Length > download.Size)
            {
                failure = new ClientError("bad_frame", "chunk exceeds declared size");
            }
            else
            {
                try
                {
                    download.Handle.Write(payload);
                    download.Hasher!.AppendData(payload);
                    download.Received += payload.Length;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    failure = new ClientError(
                        "internal",
                        $"cannot write download: {ex.Message}");
                }
            }
        }

        if (failure is not null)
        {
            FailDownload(download, failure);
        }
    }

    private void HandleEnd(JsonObject header)
    {
        var transferId = JsonHelpers.GetString(header, "transfer_id");
        if (transferId is null)
        {
            return;
        }

        DownloadState? download;
        lock (_lock)
        {
            download = _downloads.GetValueOrDefault(transferId);
        }
        if (download is null)
        {
            return;
        }

        FileStream? handle;
        IncrementalHash? hasher;
        long received;
        long expectedSize;
        string expectedSha;
        long offset;
        string filename;
        string? requested;
        string? partPath;
        string destDir;

        lock (download.Gate)
        {
            if (download.Error is not null)
            {
                return;
            }
            handle = download.Handle;
            download.Handle = null;
            hasher = download.Hasher;
            download.Hasher = null;
            received = download.Received;
            expectedSize = download.Size;
            expectedSha = download.Sha256;
            offset = download.Offset;
            filename = download.Filename;
            requested = download.RequestedName;
            partPath = download.PartPath;
            destDir = download.DestDir;
        }

        ClientError? failure = null;
        string? finalPath = null;

        try
        {
            handle?.Dispose();
            handle = null;

            if (!string.Equals(
                    JsonHelpers.GetString(header, "sha256"),
                    expectedSha,
                    StringComparison.Ordinal))
            {
                throw new ClientError(
                    "hash_mismatch",
                    "server reported a different hash");
            }
            if (received != expectedSize)
            {
                throw new ClientError(
                    "bad_frame",
                    $"received {received} of {expectedSize} bytes");
            }
            if (offset == 0)
            {
                var digest = hasher is null
                    ? string.Empty
                    : Convert.ToHexString(hasher.GetHashAndReset())
                        .ToLowerInvariant();
                if (!string.Equals(digest, expectedSha, StringComparison.Ordinal))
                {
                    throw new ClientError(
                        "hash_mismatch",
                        "downloaded file hash mismatch");
                }
            }

            var name = requested is not null
                ? Validators.SanitizeFilename(requested, Config.MaxFilenameChars)
                : filename;
            if (offset > 0)
            {
                name = ResumeName(name, offset);
            }
            if (partPath is null)
            {
                throw new ClientError(
                    "internal",
                    "missing temporary download file");
            }

            finalPath = UniquePath(destDir, name);
            File.Move(partPath, finalPath, overwrite: true);
        }
        catch (ClientError ex)
        {
            failure = ex;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = new ClientError(
                "internal",
                $"cannot finish download: {ex.Message}");
        }
        finally
        {
            handle?.Dispose();
            hasher?.Dispose();
        }

        if (failure is not null)
        {
            FailDownload(download, failure);
            return;
        }

        download.Result = finalPath;
        download.Done.Set();
    }

    private void FailDownload(DownloadState download, ClientError error)
    {
        lock (download.Gate)
        {
            download.Error = error;
        }
        CloseDownloadFiles(download);
        download.Done.Set();
    }

    private void CloseDownloadFiles(DownloadState download)
    {
        FileStream? handle;
        string? partPath;
        IncrementalHash? hasher;

        lock (download.Gate)
        {
            handle = download.Handle;
            download.Handle = null;
            partPath = download.PartPath;
            hasher = download.Hasher;
            download.Hasher = null;
        }

        try
        {
            handle?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Best effort.
        }
        hasher?.Dispose();

        if (partPath is not null)
        {
            try
            {
                if (File.Exists(partPath))
                {
                    File.Delete(partPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort.
            }
        }
    }

    private bool FailPending(string reference, ClientError error)
    {
        UploadState? upload;
        DownloadState? download;
        lock (_lock)
        {
            upload = _uploads.GetValueOrDefault(reference);
            download = _downloads.GetValueOrDefault(reference);
        }

        if (upload is not null)
        {
            upload.Error = error;
            upload.Ready.Set();
            upload.Stored.Set();
            return true;
        }
        if (download is not null)
        {
            FailDownload(download, error);
            return true;
        }
        return false;
    }

    private void FailAll(ClientError error)
    {
        List<UploadState> uploads;
        List<DownloadState> downloads;
        lock (_lock)
        {
            uploads = _uploads.Values.ToList();
            downloads = _downloads.Values.ToList();
        }

        foreach (var upload in uploads)
        {
            upload.Error = error;
            upload.Ready.Set();
            upload.Stored.Set();
        }
        foreach (var download in downloads)
        {
            FailDownload(download, error);
        }

        if (!_welcomeEvent.IsSet)
        {
            _handshakeError = error;
            _welcomeEvent.Set();
        }

        NotifyClose(error);
    }

    private void NotifyClose(ClientError error)
    {
        Action<ClientError>? callback;
        lock (_lock)
        {
            if (_closeNotified || _intentionalClose)
            {
                return;
            }
            _closeNotified = true;
            callback = OnClose;
        }

        try
        {
            callback?.Invoke(error);
        }
        catch (Exception ex)
        {
            Log.Exception("on_close callback failed", ex);
        }
    }

    // ------------------------------------------------------------------
    // Outbound queue
    // ------------------------------------------------------------------

    private void Enqueue(JsonObject header, byte[]? payload = null)
    {
        if (_closed)
        {
            throw new ClientError("connection_lost", "client is closed");
        }
        if (!_sendQueue.TryAdd(new SendItem(header, payload)))
        {
            throw new ClientError("slow_consumer", "outgoing queue is full");
        }
    }

    private void EnqueueWait(
        JsonObject header,
        byte[]? payload,
        double timeoutSeconds)
    {
        if (_closed)
        {
            throw new ClientError("connection_lost", "client is closed");
        }
        if (!_sendQueue.TryAdd(
                new SendItem(header, payload),
                TimeSpan.FromSeconds(timeoutSeconds)))
        {
            throw new ClientError("slow_consumer", "outgoing queue is full");
        }
    }

    // ------------------------------------------------------------------
    // Local helpers
    // ------------------------------------------------------------------

    private void ForgetIgnoredLocked(string transferId)
    {
        if (_ignored.Remove(transferId))
        {
            _ignoredOrder.Remove(transferId);
        }
    }

    private static string Sha256File(string path)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var handle = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1024 * 1024,
            FileOptions.SequentialScan);
        var buffer = new byte[1024 * 1024];
        while (true)
        {
            var read = handle.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                break;
            }
            hasher.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    private static string UniquePath(string directory, string filename)
    {
        var path = Path.Combine(directory, filename);
        if (!File.Exists(path))
        {
            return path;
        }

        var stem = Path.GetFileNameWithoutExtension(path);
        var suffix = Path.GetExtension(path);
        for (var counter = 1; ; counter++)
        {
            var candidate = Path.Combine(directory, $"{stem} ({counter}){suffix}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static string ResumeName(string filename, long offset)
    {
        var stem = Path.GetFileNameWithoutExtension(filename);
        var suffix = Path.GetExtension(filename);
        return $"{stem}.from-{offset}{suffix}";
    }
}
