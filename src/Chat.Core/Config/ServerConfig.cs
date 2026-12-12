namespace Chat.Core.Config;

/// <summary>
/// Immutable runtime settings for the chat server.  Validation happens in the
/// constructor so an invalid configuration can never reach a running server.
/// </summary>
public sealed class ServerConfig
{
    public string Host { get; }
    public int Port { get; }
    public string SpoolDir { get; }
    public int MaxClients { get; }
    public long MaxFileSize { get; }
    public long MaxSpoolBytes { get; }
    public int ChunkSize { get; }
    public int SendQueueMaxSize { get; }
    public int DownloadQueueMaxSize { get; }
    public int MaxUploadsPerClient { get; }
    public int MaxDownloadsPerClient { get; }
    public int MaxChatChars { get; }
    public int MaxUsernameChars { get; }
    public int MaxFilenameChars { get; }
    public TimeSpan HeartbeatInterval { get; }
    public TimeSpan HeartbeatTimeout { get; }
    public TimeSpan HandshakeTimeout { get; }
    public TimeSpan SocketTimeout { get; }
    public TimeSpan SlowConsumerTimeout { get; }
    public int SpoolTtlSeconds { get; }
    public TimeSpan CleanupInterval { get; }

    public ServerConfig(
        string host = ChatLimits.DefaultServerHost,
        int port = ChatLimits.DefaultPort,
        string spoolDir = ChatLimits.DefaultSpoolDir,
        int maxClients = ChatLimits.MaxClients,
        long maxFileSize = ChatLimits.MaxFileSize,
        long maxSpoolBytes = ChatLimits.MaxSpoolBytes,
        int chunkSize = ChatLimits.ChunkSize,
        int sendQueueMaxSize = ChatLimits.SendQueueMaxSize,
        int downloadQueueMaxSize = ChatLimits.DownloadQueueMaxSize,
        int maxUploadsPerClient = ChatLimits.MaxUploadsPerClient,
        int maxDownloadsPerClient = ChatLimits.MaxDownloadsPerClient,
        int maxChatChars = ChatLimits.MaxChatChars,
        int maxUsernameChars = ChatLimits.MaxUsernameChars,
        int maxFilenameChars = ChatLimits.MaxFilenameChars,
        TimeSpan? heartbeatInterval = null,
        TimeSpan? heartbeatTimeout = null,
        TimeSpan? handshakeTimeout = null,
        TimeSpan? socketTimeout = null,
        TimeSpan? slowConsumerTimeout = null,
        int spoolTtlSeconds = ChatLimits.SpoolTtlSeconds,
        TimeSpan? cleanupInterval = null)
    {
        Host = host;
        Port = port;
        SpoolDir = spoolDir;
        MaxClients = maxClients;
        MaxFileSize = maxFileSize;
        MaxSpoolBytes = maxSpoolBytes;
        ChunkSize = chunkSize;
        SendQueueMaxSize = sendQueueMaxSize;
        DownloadQueueMaxSize = downloadQueueMaxSize;
        MaxUploadsPerClient = maxUploadsPerClient;
        MaxDownloadsPerClient = maxDownloadsPerClient;
        MaxChatChars = maxChatChars;
        MaxUsernameChars = maxUsernameChars;
        MaxFilenameChars = maxFilenameChars;
        HeartbeatInterval = heartbeatInterval ?? TimeSpan.FromSeconds(ChatLimits.HeartbeatIntervalSeconds);
        HeartbeatTimeout = heartbeatTimeout ?? TimeSpan.FromSeconds(ChatLimits.HeartbeatTimeoutSeconds);
        HandshakeTimeout = handshakeTimeout ?? TimeSpan.FromSeconds(ChatLimits.HandshakeTimeoutSeconds);
        SocketTimeout = socketTimeout ?? TimeSpan.FromSeconds(ChatLimits.SocketTimeoutSeconds);
        SlowConsumerTimeout = slowConsumerTimeout ?? TimeSpan.FromSeconds(ChatLimits.SlowConsumerTimeoutSeconds);
        SpoolTtlSeconds = spoolTtlSeconds;
        CleanupInterval = cleanupInterval ?? TimeSpan.FromSeconds(ChatLimits.CleanupIntervalSeconds);

        Validate();
    }

    private void Validate()
    {
        if (Port <= 0 || Port > 65535)
        {
            throw new ArgumentException("port must be between 1 and 65535");
        }

        RequirePositive(
            ("max_clients", MaxClients),
            ("max_file_size", MaxFileSize),
            ("max_spool_bytes", MaxSpoolBytes),
            ("chunk_size", ChunkSize),
            ("send_queue_maxsize", SendQueueMaxSize),
            ("download_queue_maxsize", DownloadQueueMaxSize),
            ("max_uploads_per_client", MaxUploadsPerClient),
            ("max_downloads_per_client", MaxDownloadsPerClient),
            ("max_chat_chars", MaxChatChars),
            ("max_username_chars", MaxUsernameChars),
            ("max_filename_chars", MaxFilenameChars),
            ("heartbeat_interval", HeartbeatInterval),
            ("heartbeat_timeout", HeartbeatTimeout),
            ("handshake_timeout", HandshakeTimeout),
            ("socket_timeout", SocketTimeout),
            ("slow_consumer_timeout", SlowConsumerTimeout),
            ("spool_ttl_seconds", SpoolTtlSeconds),
            ("cleanup_interval", CleanupInterval));

        if (ChunkSize > ChatLimits.MaxPayloadBytes)
        {
            throw new ArgumentException("chunk_size cannot exceed MAX_PAYLOAD_BYTES");
        }
        if (HeartbeatTimeout <= HeartbeatInterval)
        {
            throw new ArgumentException("heartbeat_timeout must be greater than heartbeat_interval");
        }
        if (MaxFileSize > MaxSpoolBytes)
        {
            throw new ArgumentException("max_file_size cannot exceed max_spool_bytes");
        }
    }

    private static void RequirePositive(params (string Name, object Value)[] values)
    {
        foreach (var (name, rawValue) in values)
        {
            var value = rawValue switch
            {
                TimeSpan span => span.TotalSeconds,
                int number => number,
                long number => number,
                double number => number,
                _ => throw new ArgumentException(
                    $"{name} has an unsupported numeric type"),
            };
            if (value <= 0)
            {
                throw new ArgumentException($"{name} must be positive");
            }
        }
    }
}

/// <summary>Immutable runtime settings for a chat client.</summary>
public sealed class ClientConfig
{
    public string Host { get; }
    public int Port { get; }
    public string DownloadDir { get; }
    public int SendQueueMaxSize { get; }
    public TimeSpan SocketTimeout { get; }
    public TimeSpan HeartbeatInterval { get; }
    public int MaxChatChars { get; }
    public long MaxFileSize { get; }
    public int MaxFilenameChars { get; }
    public int ChunkSize { get; }

    public ClientConfig(
        string host = ChatLimits.DefaultClientHost,
        int port = ChatLimits.DefaultPort,
        string downloadDir = ChatLimits.DefaultDownloadDir,
        int sendQueueMaxSize = ChatLimits.SendQueueMaxSize,
        TimeSpan? socketTimeout = null,
        TimeSpan? heartbeatInterval = null,
        int maxChatChars = ChatLimits.MaxChatChars,
        long maxFileSize = ChatLimits.MaxFileSize,
        int maxFilenameChars = ChatLimits.MaxFilenameChars,
        int chunkSize = ChatLimits.ChunkSize)
    {
        Host = host;
        Port = port;
        DownloadDir = downloadDir;
        SendQueueMaxSize = sendQueueMaxSize;
        SocketTimeout = socketTimeout ?? TimeSpan.FromSeconds(ChatLimits.SocketTimeoutSeconds);
        HeartbeatInterval = heartbeatInterval ?? TimeSpan.FromSeconds(ChatLimits.HeartbeatIntervalSeconds);
        MaxChatChars = maxChatChars;
        MaxFileSize = maxFileSize;
        MaxFilenameChars = maxFilenameChars;
        ChunkSize = chunkSize;

        if (Port <= 0 || Port > 65535)
        {
            throw new ArgumentException("port must be between 1 and 65535");
        }
        if (SendQueueMaxSize <= 0 || SocketTimeout <= TimeSpan.Zero ||
            HeartbeatInterval <= TimeSpan.Zero || MaxChatChars <= 0 ||
            MaxFileSize <= 0 || MaxFilenameChars <= 0 || ChunkSize <= 0)
        {
            throw new ArgumentException("client configuration values must be positive");
        }
        if (ChunkSize > ChatLimits.MaxPayloadBytes)
        {
            throw new ArgumentException("chunk_size cannot exceed MAX_PAYLOAD_BYTES");
        }
    }
}
