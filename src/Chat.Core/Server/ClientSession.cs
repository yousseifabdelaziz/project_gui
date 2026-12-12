using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Chat.Core.Config;
using Chat.Core.Hub;
using Chat.Core.Messages;
using Chat.Core.Protocol;
using Chat.Core.Logging;

namespace Chat.Core.Server;

internal sealed class DownloadJob
{
    public static readonly DownloadJob Stop = new();

    private DownloadJob()
    {
        IsStop = true;
    }

    public DownloadJob(string transferId, long offset)
    {
        TransferId = transferId;
        Offset = offset;
    }

    public bool IsStop { get; }
    public string TransferId { get; } = string.Empty;
    public long Offset { get; }
}

/// <summary>
/// One connected client and its reader/writer/downloader threads.
/// A graceful close lets the writer drain already-queued frames (for example a
/// final error reply) before the socket is closed.
/// </summary>
public sealed class ClientSession : IClientSession
{
    private static int _nextClientId;

    private readonly ChatServer _server;
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly object _closeLock = new();
    private readonly object _downloadLock = new();
    private volatile bool _closed;
    private volatile bool _closing;
    private int _reservedDownloads;

    private readonly Thread _readerThread;
    private readonly Thread _writerThread;
    private readonly Thread _downloadThread;

    public int ClientId { get; }
    public string? Username { get; set; }
    public volatile bool Authenticated;
    public bool IsAuthenticated { get => Authenticated; set => Authenticated = value; }
    bool IClientSession.Authenticated { get => Authenticated; set => Authenticated = value; }
    public long ConnectedAt { get; }
    public long LastSeen { get; set; }

    public bool Closed => _closed;
    internal BlockingCollection<OutboundFrame> SendQueue { get; }
    internal BlockingCollection<DownloadJob> DownloadQueue { get; }

    public ClientSession(ChatServer server, TcpClient client)
    {
        _server = server;
        _client = client;
        _stream = client.GetStream();
        ClientId = Interlocked.Increment(ref _nextClientId);
        ConnectedAt = Monotonic.NowMs();
        LastSeen = ConnectedAt;
        SendQueue = new BlockingCollection<OutboundFrame>(server.Config.SendQueueMaxSize);
        DownloadQueue = new BlockingCollection<DownloadJob>(server.Config.DownloadQueueMaxSize);

        _readerThread = new Thread(ReadLoop)
        {
            IsBackground = true,
            Name = $"reader-{ClientId}",
        };
        _writerThread = new Thread(WriteLoop)
        {
            IsBackground = true,
            Name = $"writer-{ClientId}",
        };
        _downloadThread = new Thread(DownloadLoop)
        {
            IsBackground = true,
            Name = $"downloader-{ClientId}",
        };
    }

    public void Start()
    {
        _writerThread.Start();
        _downloadThread.Start();
        _readerThread.Start();
    }

    public void Join(TimeSpan timeout)
    {
        var current = Thread.CurrentThread;
        foreach (var thread in new[] { _readerThread, _writerThread, _downloadThread })
        {
            if (thread != current && thread.IsAlive)
            {
                thread.Join(timeout);
            }
        }
    }

    public bool TryEnqueue(JsonObject header, byte[]? payload = null)
    {
        if (_closed)
        {
            return false;
        }
        if (!SendQueue.TryAdd(new OutboundFrame(header, payload)))
        {
            Close("slow consumer");
            return false;
        }
        return true;
    }

    public bool TryEnqueueBroadcast(JsonObject header, byte[]? payload = null)
    {
        if (_closed)
        {
            return false;
        }
        return SendQueue.TryAdd(new OutboundFrame(header, payload));
    }

    public bool EnqueueWait(
        JsonObject header,
        byte[]? payload = null,
        TimeSpan? timeout = null)
    {
        if (_closed || _closing)
        {
            return false;
        }
        timeout ??= _server.Config.SlowConsumerTimeout;
        if (!SendQueue.TryAdd(new OutboundFrame(header, payload), timeout.Value))
        {
            Close("slow consumer");
            return false;
        }
        return true;
    }

    public void SendError(string code, string detail, string? @ref = null)
    {
        TryEnqueue(MessageFactory.MakeError(code, detail, @ref));
    }

    public bool ReserveDownload(int limit)
    {
        lock (_downloadLock)
        {
            if (_reservedDownloads >= limit)
            {
                return false;
            }
            _reservedDownloads++;
            return true;
        }
    }

    public void ReleaseDownload()
    {
        lock (_downloadLock)
        {
            if (_reservedDownloads > 0)
            {
                _reservedDownloads--;
            }
        }
    }

    public void Close(string reason, bool graceful = false)
    {
        lock (_closeLock)
        {
            if (_closed)
            {
                return;
            }
            if (_closing)
            {
                if (graceful)
                {
                    return;
                }
                ForceCloseLocked(reason);
                return;
            }

            _closing = true;
            _server.Hub.Remove(this);
            DownloadQueue.TryAdd(DownloadJob.Stop);
            try
            {
                _client.Client.Shutdown(SocketShutdown.Receive);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Best effort.
            }

            if (graceful)
            {
                if (SendQueue.TryAdd(OutboundFrame.Stop))
                {
                    Log.Info(
                        $"client {ClientId} ({Username ?? "-"}) closing gracefully: {reason}");
                    return;
                }
            }

            ForceCloseLocked(reason);
        }
    }

    public void ForceClose(string reason)
    {
        lock (_closeLock)
        {
            ForceCloseLocked(reason);
        }
    }

    private void ForceCloseLocked(string reason)
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _closing = true;
        _server.Hub.Remove(this);
        DownloadQueue.TryAdd(DownloadJob.Stop);

        try
        {
            _server.Files.AbortOwner(ClientId, $"client disconnected: {reason}");
        }
        catch (Exception ex)
        {
            Log.Exception($"could not abort uploads for client {ClientId}", ex);
        }

        if (Authenticated && Username is not null)
        {
            try
            {
                _server.Hub.Broadcast(
                    MessageFactory.MakePresence(
                        PresenceEvents.Leave,
                        Username,
                        UtcClock.UtcNow()));
            }
            catch (Exception ex)
            {
                Log.Exception($"failed to announce leave for {Username}", ex);
            }
        }

        try
        {
            _client.Client.Shutdown(SocketShutdown.Both);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Best effort.
        }
        try
        {
            _client.Close();
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Best effort.
        }

        SendQueue.TryAdd(OutboundFrame.Stop);
        Log.Info($"client {ClientId} ({Username ?? "-"}) disconnected: {reason}");
    }

    private void ReadLoop()
    {
        try
        {
            while (!_closed && !_closing)
            {
                var frame = FrameCodec.ReadFrame(_stream);
                LastSeen = Monotonic.NowMs();
                _server.Dispatch(this, frame.Header, frame.Payload);
            }
        }
        catch (ProtocolException ex)
        {
            if (!_closing)
            {
                SendError(ex.Code, ex.Message);
                Close($"protocol error: {ex.Message}", graceful: true);
            }
        }
        catch (IOException ex)
        {
            if (!_closing)
            {
                Close($"reader: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            Log.Exception($"unexpected reader error for client {ClientId}", ex);
            if (!_closing)
            {
                SendError(ErrorCodes.Internal, "internal server error");
                Close("internal error", graceful: true);
            }
        }
        finally
        {
            if (!_closing)
            {
                Close("reader stopped");
            }
        }
    }

    private void WriteLoop()
    {
        try
        {
            while (!_closed)
            {
                if (!SendQueue.TryTake(out var item, 500))
                {
                    continue;
                }
                if (item.IsStop)
                {
                    break;
                }
                FrameCodec.WriteFrame(_stream, item.Header, item.Payload);
            }
        }
        catch (IOException ex)
        {
            ForceClose($"writer: {ex.Message}");
        }
        catch (Exception ex)
        {
            Log.Exception($"unexpected writer error for client {ClientId}", ex);
            ForceClose("writer error");
        }
        finally
        {
            ForceClose("writer stopped");
        }
    }

    private void DownloadLoop()
    {
        while (!_closed && !_closing)
        {
            if (!DownloadQueue.TryTake(out var job, 500))
            {
                continue;
            }
            if (job.IsStop)
            {
                break;
            }

            try
            {
                _server.StreamFile(this, job.TransferId, job.Offset);
            }
            catch (Exception ex)
            {
                Log.Exception($"file download failed for client {ClientId}", ex);
                SendError(ErrorCodes.Internal, "file download failed", job.TransferId);
            }
            finally
            {
                ReleaseDownload();
            }
        }
    }
}
