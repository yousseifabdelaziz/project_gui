using System.Security.Cryptography;
using Chat.Core.Config;
using Chat.Core.Logging;
using Chat.Core.Messages;

namespace Chat.Core.Files;

/// <summary>
/// Owns in-progress uploads and the committed file catalog.  Storage paths
/// never use the user-supplied filename; files are named by transfer id.
/// </summary>
public sealed class FileStore
{
    private sealed class IncomingUpload
    {
        public required FileOffer Offer { get; init; }
        public required int OwnerId { get; init; }
        public required string OwnerName { get; init; }
        public required string PartPath { get; init; }
        public required FileStream Handle { get; init; }
        public required IncrementalHash Hasher { get; init; }
        public long Received { get; set; }
        public long CreatedAtMs { get; init; }
        public object Gate { get; } = new();
        public bool Discarded { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, IncomingUpload> _incoming = new();
    private readonly Dictionary<string, FileMeta> _catalog = new();
    private readonly Dictionary<string, int> _pins = new();

    private readonly string _spoolDir;
    private readonly long _maxFileSize;
    private readonly long _maxSpoolBytes;
    private readonly int _chunkSize;
    private readonly long _spoolTtlMs;

    public FileStore(ServerConfig config)
    {
        _spoolDir = config.SpoolDir;
        Directory.CreateDirectory(_spoolDir);
        _maxFileSize = config.MaxFileSize;
        _maxSpoolBytes = config.MaxSpoolBytes;
        _chunkSize = config.ChunkSize;
        _spoolTtlMs = config.SpoolTtlSeconds * 1000L;
    }

    public long BeginOffer(int ownerId, string ownerName, FileOffer offer)
    {
        lock (_gate)
        {
            if (_incoming.ContainsKey(offer.TransferId) || _catalog.ContainsKey(offer.TransferId))
            {
                throw new FileStoreError(ErrorCodes.Busy, "transfer id is already in use");
            }
            if (offer.Size > _maxFileSize)
            {
                throw new FileStoreError(ErrorCodes.TooLarge, "file is too large");
            }

            long used = _catalog.Values.Sum(meta => meta.Size);
            used += _incoming.Values.Sum(item => item.Offer.Size);
            if (used + offer.Size > _maxSpoolBytes)
            {
                throw new FileStoreError(ErrorCodes.Busy, "spool is full");
            }

            var partPath = Path.Combine(_spoolDir, $"{offer.TransferId}.part");
            FileStream handle;
            try
            {
                handle = new FileStream(
                    partPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.Read,
                    64 * 1024,
                    FileOptions.SequentialScan);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new FileStoreError(ErrorCodes.Internal, $"cannot create spool file: {ex.Message}");
            }

            _incoming[offer.TransferId] = new IncomingUpload
            {
                Offer = offer,
                OwnerId = ownerId,
                OwnerName = ownerName,
                PartPath = partPath,
                Handle = handle,
                Hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256),
                Received = 0,
                CreatedAtMs = Monotonic.NowMs(),
            };
            return 0;
        }
    }

    public int IncomingCount(int ownerId)
    {
        lock (_gate)
        {
            return _incoming.Values.Count(item => item.OwnerId == ownerId);
        }
    }

    public void WriteChunk(string transferId, int ownerId, long offset, byte[] payload)
    {
        IncomingUpload? transfer;
        lock (_gate)
        {
            transfer = _incoming.GetValueOrDefault(transferId);
            if (transfer is null || transfer.OwnerId != ownerId)
            {
                throw new FileStoreError(ErrorCodes.NotFound, "unknown transfer");
            }
        }

        lock (transfer.Gate)
        {
            lock (_gate)
            {
                if (!_incoming.TryGetValue(transferId, out var current) ||
                    !ReferenceEquals(current, transfer))
                {
                    throw new FileStoreError(ErrorCodes.NotFound, "unknown transfer");
                }
            }

            if (offset != transfer.Received)
            {
                throw new FileStoreError(ErrorCodes.BadField, "non-contiguous file chunk");
            }
            if (payload.Length == 0)
            {
                throw new FileStoreError(ErrorCodes.BadField, "empty file chunk");
            }
            if (payload.Length > _chunkSize)
            {
                throw new FileStoreError(ErrorCodes.TooLarge, "file chunk is too large");
            }
            if (transfer.Received + payload.Length > transfer.Offer.Size)
            {
                throw new FileStoreError(ErrorCodes.BadField, "file chunk exceeds declared size");
            }

            try
            {
                transfer.Handle.Write(payload);
                transfer.Handle.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                throw new FileStoreError(ErrorCodes.Internal, $"spool write failed: {ex.Message}");
            }

            transfer.Hasher.AppendData(payload);
            transfer.Received += payload.Length;
        }
    }

    public FileMeta Complete(string transferId, int ownerId)
    {
        IncomingUpload? transfer;
        lock (_gate)
        {
            transfer = _incoming.GetValueOrDefault(transferId);
            if (transfer is null || transfer.OwnerId != ownerId)
            {
                throw new FileStoreError(ErrorCodes.NotFound, "unknown transfer");
            }
        }

        lock (transfer.Gate)
        {
            lock (_gate)
            {
                if (!_incoming.TryGetValue(transferId, out var current) ||
                    !ReferenceEquals(current, transfer))
                {
                    throw new FileStoreError(ErrorCodes.NotFound, "unknown transfer");
                }
            }

            if (transfer.Received != transfer.Offer.Size)
            {
                Discard(transfer);
                throw new FileStoreError(ErrorCodes.BadField, "file is incomplete");
            }

            var digest = Convert.ToHexString(transfer.Hasher.GetHashAndReset()).ToLowerInvariant();
            if (digest != transfer.Offer.Sha256)
            {
                Discard(transfer);
                throw new FileStoreError(ErrorCodes.HashMismatch, "sha256 mismatch");
            }

            try
            {
                transfer.Handle.Flush(true);
                transfer.Handle.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                Discard(transfer);
                throw new FileStoreError(ErrorCodes.Internal, $"spool flush failed: {ex.Message}");
            }

            var finalPath = Path.Combine(_spoolDir, $"{transferId}.bin");
            try
            {
                File.Move(transfer.PartPath, finalPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Discard(transfer);
                throw new FileStoreError(ErrorCodes.Internal, $"cannot commit file: {ex.Message}");
            }

            var meta = new FileMeta(
                TransferId: transferId,
                Filename: transfer.Offer.Filename,
                Size: transfer.Offer.Size,
                Sha256: digest,
                Owner: transfer.OwnerName,
                Path: finalPath,
                CreatedAtMs: Monotonic.NowMs());

            lock (_gate)
            {
                _incoming.Remove(transferId);
                _catalog[transferId] = meta;
            }
            return meta;
        }
    }

    public void Abort(string transferId, int ownerId, string reason = "")
    {
        IncomingUpload? transfer;
        lock (_gate)
        {
            transfer = _incoming.GetValueOrDefault(transferId);
            if (transfer is null || transfer.OwnerId != ownerId)
            {
                return;
            }
        }

        lock (transfer.Gate)
        {
            lock (_gate)
            {
                if (!_incoming.TryGetValue(transferId, out var current) ||
                    !ReferenceEquals(current, transfer))
                {
                    return;
                }
            }
            Discard(transfer);
            Log.Info($"aborted upload {transferId} ({reason})");
        }
    }

    public void AbortOwner(int ownerId, string reason = "session closed")
    {
        List<IncomingUpload> transfers;
        lock (_gate)
        {
            transfers = _incoming.Values.Where(item => item.OwnerId == ownerId).ToList();
        }
        foreach (var transfer in transfers)
        {
            Abort(transfer.Offer.TransferId, ownerId, reason);
        }
    }

    public FileMeta? Get(string transferId)
    {
        lock (_gate)
        {
            return _catalog.GetValueOrDefault(transferId);
        }
    }

    public FileMeta? Pin(string transferId)
    {
        lock (_gate)
        {
            var meta = _catalog.GetValueOrDefault(transferId);
            if (meta is null)
            {
                return null;
            }
            _pins[transferId] = _pins.GetValueOrDefault(transferId) + 1;
            return meta;
        }
    }

    public void Unpin(string transferId)
    {
        lock (_gate)
        {
            var count = _pins.GetValueOrDefault(transferId);
            if (count <= 1)
            {
                _pins.Remove(transferId);
            }
            else
            {
                _pins[transferId] = count - 1;
            }
        }
    }

    public List<FileMeta> ListFiles()
    {
        lock (_gate)
        {
            return _catalog.Values.OrderBy(meta => meta.CreatedAtMs).ToList();
        }
    }

    public void CleanupExpired()
    {
        var now = Monotonic.NowMs();
        List<FileMeta> expiredCatalog;
        List<IncomingUpload> expiredIncoming;

        lock (_gate)
        {
            expiredCatalog = _catalog.Values
                .Where(meta => now - meta.CreatedAtMs > _spoolTtlMs &&
                               _pins.GetValueOrDefault(meta.TransferId) == 0)
                .ToList();
            expiredIncoming = _incoming.Values
                .Where(item => now - item.CreatedAtMs > _spoolTtlMs)
                .ToList();
        }

        foreach (var meta in expiredCatalog)
        {
            lock (_gate)
            {
                if (!_catalog.TryGetValue(meta.TransferId, out var current) ||
                    !ReferenceEquals(current, meta) ||
                    _pins.GetValueOrDefault(meta.TransferId) > 0)
                {
                    continue;
                }
                _catalog.Remove(meta.TransferId);
            }

            try
            {
                File.Delete(meta.Path);
                Log.Info($"removed expired file {meta.TransferId}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"could not remove {meta.Path}: {ex.Message}");
            }
        }

        foreach (var transfer in expiredIncoming)
        {
            Abort(transfer.Offer.TransferId, transfer.OwnerId, "spool TTL");
        }

        HashSet<string> known;
        lock (_gate)
        {
            known = new HashSet<string>(_catalog.Keys.Concat(_incoming.Keys), StringComparer.Ordinal);
        }

        var cutoff = DateTime.UtcNow - TimeSpan.FromMilliseconds(_spoolTtlMs);
        try
        {
            foreach (var path in Directory.EnumerateFiles(_spoolDir))
            {
                var extension = Path.GetExtension(path);
                if (extension is not (".part" or ".bin"))
                {
                    continue;
                }
                var stem = Path.GetFileNameWithoutExtension(path);
                if (known.Contains(stem))
                {
                    continue;
                }
                try
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoff)
                    {
                        File.Delete(path);
                        Log.Info($"removed orphan spool file {path}");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A concurrent cleanup or permission issue is not fatal.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"could not scan spool directory: {ex.Message}");
        }
    }

    public void Shutdown()
    {
        List<IncomingUpload> transfers;
        lock (_gate)
        {
            transfers = _incoming.Values.ToList();
        }
        foreach (var transfer in transfers)
        {
            Abort(transfer.Offer.TransferId, transfer.OwnerId, "server shutdown");
        }
    }

    private void Discard(IncomingUpload transfer)
    {
        if (transfer.Discarded)
        {
            return;
        }
        transfer.Discarded = true;

        try
        {
            transfer.Handle.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Best effort.
        }

        try
        {
            if (File.Exists(transfer.PartPath))
            {
                File.Delete(transfer.PartPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"could not remove {transfer.PartPath}: {ex.Message}");
        }

        lock (_gate)
        {
            if (_incoming.TryGetValue(transfer.Offer.TransferId, out var current) &&
                ReferenceEquals(current, transfer))
            {
                _incoming.Remove(transfer.Offer.TransferId);
            }
        }
    }
}
