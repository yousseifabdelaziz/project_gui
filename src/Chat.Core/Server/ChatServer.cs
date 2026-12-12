using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Chat.Core.Config;
using Chat.Core.Files;
using Chat.Core.Hub;
using Chat.Core.Logging;
using Chat.Core.Messages;
using Chat.Core.Protocol;

namespace Chat.Core.Server;

/// <summary>
/// Listening socket, accept loop, reaper, and message handlers.
///
/// The design deliberately mirrors the original Python server: one dedicated
/// thread per role (accept, reaper, reader, writer, downloader), bounded
/// queues between threads, and one writer per socket.
/// </summary>
public sealed class ChatServer
{
    private readonly object _shutdownLock = new();
    private readonly ManualResetEventSlim _stop = new(false);
    private TcpListener? _listener;
    private Thread? _acceptThread;
    private Thread? _reaperThread;

    public ServerConfig Config { get; }
    public Hub.Hub Hub { get; }
    public FileStore Files { get; }
    public (string Host, int Port)? Address { get; private set; }

    public ChatServer(ServerConfig? config = null)
    {
        Config = config ?? new ServerConfig();
        Hub = new Hub.Hub();
        Files = new FileStore(Config);
    }

    public (string Host, int Port) Start()
    {
        if (_listener is not null)
        {
            throw new InvalidOperationException("server is already running");
        }
        if (_stop.IsSet)
        {
            throw new InvalidOperationException("server has already been shut down");
        }

        var address = ResolveAddress(Config.Host);
        var listener = new TcpListener(address, Config.Port);
        listener.Server.SetSocketOption(
            SocketOptionLevel.Socket,
            SocketOptionName.ReuseAddress,
            true);
        try
        {
            listener.Start(Math.Max(1, Config.MaxClients));
        }
        catch
        {
            listener.Stop();
            throw;
        }

        _listener = listener;
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        Address = (endpoint.Address.ToString(), endpoint.Port);

        _acceptThread = new Thread(AcceptLoop)
        {
            IsBackground = true,
            Name = "chat-accept",
        };
        _reaperThread = new Thread(ReaperLoop)
        {
            IsBackground = true,
            Name = "chat-reaper",
        };
        _acceptThread.Start();
        _reaperThread.Start();

        Log.Info($"chat server listening on {Address.Value.Host}:{Address.Value.Port}");
        return Address.Value;
    }

    public void ServeForever()
    {
        if (_listener is null)
        {
            Start();
        }

        try
        {
            _stop.Wait();
        }
        finally
        {
            Shutdown();
        }
    }

    public void Shutdown()
    {
        List<ClientSession> sessions;
        Thread? acceptThread;
        Thread? reaperThread;

        lock (_shutdownLock)
        {
            if (_stop.IsSet)
            {
                return;
            }
            _stop.Set();

            var listener = _listener;
            _listener = null;
            sessions = Hub.Snapshot().OfType<ClientSession>().ToList();
            acceptThread = _acceptThread;
            reaperThread = _reaperThread;

            try
            {
                listener?.Stop();
            }
            catch (SocketException)
            {
                // Best effort.
            }
        }

        foreach (var session in sessions)
        {
            session.Close("server shutdown");
        }

        foreach (var thread in new[] { acceptThread, reaperThread })
        {
            if (thread is not null && thread != Thread.CurrentThread && thread.IsAlive)
            {
                thread.Join(TimeSpan.FromSeconds(2));
            }
        }

        foreach (var session in sessions)
        {
            session.Join(TimeSpan.FromSeconds(2));
        }

        Files.Shutdown();
        Log.Info("chat server stopped");
    }

    private static IPAddress ResolveAddress(string host)
    {
        if (IPAddress.TryParse(host, out var parsed))
        {
            return parsed;
        }
        var addresses = Dns.GetHostAddresses(host);
        if (addresses.Length == 0)
        {
            throw new ArgumentException($"cannot resolve host {host}");
        }
        return addresses[0];
    }

    private void AcceptLoop()
    {
        var listener = _listener;
        if (listener is null)
        {
            return;
        }

        while (!_stop.IsSet)
        {
            TcpClient client;
            try
            {
                if (!listener.Server.Poll(100_000, SelectMode.SelectRead))
                {
                    continue;
                }
                client = listener.AcceptTcpClient();
            }
            catch (SocketException) when (_stop.IsSet)
            {
                break;
            }
            catch (ObjectDisposedException) when (_stop.IsSet)
            {
                break;
            }
            catch (SocketException ex)
            {
                Log.Warn($"accept failed: {ex.Message}");
                continue;
            }
            catch (InvalidOperationException)
            {
                // Listener stopped while polling.
                break;
            }

            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = (int)Config.SocketTimeout.TotalMilliseconds;
                client.SendTimeout = (int)Config.SocketTimeout.TotalMilliseconds;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                Log.Warn($"could not configure connection: {ex.Message}");
                client.Dispose();
                continue;
            }

            var session = new ClientSession(this, client);
            if (!Hub.Add(session, Config.MaxClients))
            {
                Reject(client, ErrorCodes.Busy, "server is full");
                continue;
            }

            try
            {
                session.Start();
            }
            catch (Exception ex)
            {
                Log.Exception(
                    $"failed to start session for {client.Client.RemoteEndPoint}",
                    ex);
                session.Close("start failed");
            }
        }

        Log.Debug("accept loop stopped");
    }

    private static void Reject(TcpClient client, string code, string detail)
    {
        try
        {
            client.ReceiveTimeout = 2000;
            client.SendTimeout = 2000;
            var stream = client.GetStream();
            FrameCodec.WriteFrame(stream, MessageFactory.MakeError(code, detail));
        }
        catch (Exception ex) when (ex is IOException or SocketException or ProtocolException)
        {
            // The peer may already be gone.
        }
        finally
        {
            try
            {
                client.Dispose();
            }
            catch (Exception)
            {
                // Best effort.
            }
        }
    }

    private void ReaperLoop()
    {
        var intervalSeconds = Math.Max(
            0.2,
            Math.Min(5.0, Config.HeartbeatTimeout.TotalSeconds / 3.0));
        var intervalMs = (long)(intervalSeconds * 1000);
        var cleanupMs = (long)Config.CleanupInterval.TotalMilliseconds;
        var nextCleanup = Monotonic.NowMs() + cleanupMs;

        while (!_stop.Wait((int)intervalMs))
        {
            var now = Monotonic.NowMs();
            if (now >= nextCleanup)
            {
                try
                {
                    Files.CleanupExpired();
                }
                catch (Exception ex)
                {
                    Log.Exception("file cleanup failed", ex);
                }
                nextCleanup = now + cleanupMs;
            }

            foreach (var session in Hub.Snapshot())
            {
                if (session.Closed)
                {
                    continue;
                }
                try
                {
                    if (!session.Authenticated)
                    {
                        if (now - session.ConnectedAt >
                            (long)Config.HandshakeTimeout.TotalMilliseconds)
                        {
                            session.Close("handshake timeout");
                        }
                    }
                    else if (now - session.LastSeen >
                             (long)Config.HeartbeatTimeout.TotalMilliseconds)
                    {
                        session.Close("heartbeat timeout");
                    }
                }
                catch (Exception ex)
                {
                    Log.Exception($"reaper failed for client {session.ClientId}", ex);
                }
            }
        }

        Log.Debug("reaper stopped");
    }

    /// <summary>
    /// Route one decoded frame.  Protocol-level faults bubble up to the
    /// reader thread, which reports them and closes the session; validation
    /// and storage faults become an ``error`` frame addressed to the caller.
    /// </summary>
    public void Dispatch(ClientSession session, JsonObject header, byte[] payload)
    {
        var msgType = JsonHelpers.GetString(header, "type")
            ?? throw new ProtocolException("header.type is required", "bad_type");

        if (payload.Length > 0 && msgType != MessageTypes.FileChunk)
        {
            throw new ProtocolException("unexpected binary payload", "bad_frame");
        }

        if (!session.Authenticated && msgType != MessageTypes.Hello)
        {
            session.SendError(ErrorCodes.NotAuthenticated, "send hello first");
            session.Close("not authenticated", graceful: true);
            return;
        }

        try
        {
            switch (msgType)
            {
                case MessageTypes.Hello:
                    HandleHello(session, header);
                    break;
                case MessageTypes.Chat:
                    HandleChat(session, header);
                    break;
                case MessageTypes.Ping:
                    HandlePing(session, header);
                    break;
                case MessageTypes.FileOffer:
                    HandleFileOffer(session, header);
                    break;
                case MessageTypes.FileChunk:
                    HandleFileChunk(session, header, payload);
                    break;
                case MessageTypes.FileComplete:
                    HandleFileComplete(session, header);
                    break;
                case MessageTypes.FileGet:
                    HandleFileGet(session, header);
                    break;
                default:
                    throw new ProtocolException(
                        $"unsupported message type {msgType}",
                        "bad_type");
            }
        }
        catch (MessageError ex)
        {
            SendValidationError(session, header, msgType, ex.Code, ex.Detail);
        }
        catch (FileStoreError ex)
        {
            SendValidationError(session, header, msgType, ex.Code, ex.Detail);
        }
    }

    private static void SendValidationError(
        ClientSession session,
        JsonObject header,
        string msgType,
        string code,
        string detail)
    {
        var reference = JsonHelpers.GetString(header, "transfer_id");
        session.SendError(code, detail, reference);
        if (msgType == MessageTypes.Hello || !session.Authenticated)
        {
            session.Close($"rejected: {detail}", graceful: true);
        }
    }

    private void HandleHello(ClientSession session, JsonObject header)
    {
        if (session.Authenticated)
        {
            throw new MessageError(
                ErrorCodes.BadField,
                "hello has already been completed");
        }

        var username = Validators.ValidateHello(header, Config.MaxUsernameChars);
        if (!Hub.RegisterUsername(session, username))
        {
            throw new MessageError(
                ErrorCodes.NameTaken,
                $"username '{username}' is already in use");
        }

        var now = UtcClock.UtcNow();
        if (!session.TryEnqueue(
                MessageFactory.MakeWelcome(username, now, Hub.Usernames())))
        {
            return;
        }

        // Only now may other broadcasts reach this session, so ``welcome`` is
        // guaranteed to be first in its send queue.
        Hub.Activate(session);

        Hub.Broadcast(
            MessageFactory.MakePresence(PresenceEvents.Join, username, now),
            exclude: session);
    }

    private void HandleChat(ClientSession session, JsonObject header)
    {
        var text = Validators.ValidateChat(header, Config.MaxChatChars);
        if (session.Username is null)
        {
            throw new MessageError(
                ErrorCodes.NotAuthenticated,
                "send hello first");
        }

        Hub.Broadcast(
            MessageFactory.MakeChat(
                MessageFactory.NewMessageId(),
                session.Username,
                text,
                UtcClock.UtcNow()));
    }

    private void HandlePing(ClientSession session, JsonObject header)
    {
        header.TryGetPropertyValue("ts", out var clientTs);
        session.TryEnqueue(
            MessageFactory.MakePong(clientTs, UtcClock.UtcNow()));
    }

    private void HandleFileOffer(ClientSession session, JsonObject header)
    {
        if (session.Username is null)
        {
            throw new MessageError(
                ErrorCodes.NotAuthenticated,
                "send hello first");
        }

        var offer = Validators.ValidateFileOffer(
            header,
            Config.MaxFileSize,
            Config.MaxFilenameChars);

        if (Files.IncomingCount(session.ClientId) >= Config.MaxUploadsPerClient)
        {
            throw new FileStoreError(
                ErrorCodes.Busy,
                "too many concurrent uploads");
        }

        var offset = Files.BeginOffer(
            session.ClientId,
            session.Username,
            offer);

        if (!session.TryEnqueue(
                MessageFactory.MakeFileReady(offer.TransferId, offset)))
        {
            Files.Abort(offer.TransferId, session.ClientId, "client gone");
        }
    }

    private void HandleFileChunk(
        ClientSession session,
        JsonObject header,
        byte[] payload)
    {
        var (transferId, offset) = Validators.ValidateFileChunk(
            header,
            payload,
            Config.ChunkSize);
        Files.WriteChunk(transferId, session.ClientId, offset, payload);
    }

    private void HandleFileComplete(ClientSession session, JsonObject header)
    {
        var transferId = Validators.ValidateFileComplete(header);
        var meta = Files.Complete(transferId, session.ClientId);

        session.TryEnqueue(
            MessageFactory.MakeFileStored(transferId, meta.Sha256));

        Hub.Broadcast(
            MessageFactory.MakeFileAvailable(
                meta.TransferId,
                meta.Owner,
                meta.Filename,
                meta.Size,
                meta.Sha256,
                UtcClock.UtcNow()));
    }

    private void HandleFileGet(ClientSession session, JsonObject header)
    {
        var (transferId, offset) = Validators.ValidateFileGet(header);
        var meta = Files.Get(transferId)
            ?? throw new FileStoreError(
                ErrorCodes.NotFound,
                "file is not available");

        if (offset > meta.Size)
        {
            throw new FileStoreError(
                ErrorCodes.BadField,
                "offset is past the end of the file");
        }

        if (!session.ReserveDownload(Config.MaxDownloadsPerClient))
        {
            throw new FileStoreError(
                ErrorCodes.Busy,
                "too many concurrent downloads");
        }

        if (!session.DownloadQueue.TryAdd(new DownloadJob(transferId, offset)))
        {
            session.ReleaseDownload();
            throw new FileStoreError(
                ErrorCodes.Busy,
                "too many concurrent downloads");
        }
    }

    /// <summary>Queue ``file_begin``, chunks, and ``file_end`` for one download.</summary>
    public void StreamFile(ClientSession session, string transferId, long offset)
    {
        // Pin the catalog entry before the first frame so the cleanup thread
        // cannot unlink the spool file while it is being read.
        var meta = Files.Pin(transferId);
        if (meta is null)
        {
            session.SendError(
                ErrorCodes.NotFound,
                "file is no longer available",
                transferId);
            return;
        }

        try
        {
            StreamPinnedFile(session, meta, offset);
        }
        finally
        {
            Files.Unpin(transferId);
        }
    }

    private void StreamPinnedFile(ClientSession session, FileMeta meta, long offset)
    {
        if (offset > meta.Size)
        {
            session.SendError(
                ErrorCodes.BadField,
                "offset is past the end of the file",
                meta.TransferId);
            return;
        }

        if (!session.EnqueueWait(
                MessageFactory.MakeFileBegin(
                    meta.TransferId,
                    meta.Filename,
                    meta.Size,
                    meta.Sha256,
                    offset)))
        {
            return;
        }

        try
        {
            using var handle = new FileStream(
                meta.Path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.SequentialScan);

            handle.Seek(offset, SeekOrigin.Begin);
            var position = offset;
            var buffer = new byte[Config.ChunkSize];
            while (position < meta.Size)
            {
                var read = handle.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    throw new FileStoreError(
                        ErrorCodes.Internal,
                        "file is truncated on disk");
                }

                // Copy the chunk: the downloader thread may still be sending
                // the previous frame when this buffer is refilled.
                var chunk = buffer.AsSpan(0, read).ToArray();
                if (!session.EnqueueWait(
                        MessageFactory.MakeFileChunk(meta.TransferId, position),
                        chunk))
                {
                    return;
                }
                position += read;
            }
        }
        catch (FileStoreError ex)
        {
            session.SendError(ex.Code, ex.Detail, meta.TransferId);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            session.SendError(
                ErrorCodes.Internal,
                $"cannot read stored file: {ex.Message}",
                meta.TransferId);
            return;
        }

        session.EnqueueWait(
            MessageFactory.MakeFileEnd(meta.TransferId, meta.Sha256));
    }
}
