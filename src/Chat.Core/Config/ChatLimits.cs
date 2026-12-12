namespace Chat.Core.Config;

/// <summary>
/// Central defaults shared by the server, client, CLI, GUI, and verification
/// programs.  These values intentionally match the original Python project.
/// </summary>
public static class ChatLimits
{
    // Wire protocol
    public const int ProtocolVersion = 1;
    public const int MaxHeaderBytes = 64 * 1024;
    public const int MaxPayloadBytes = 1024 * 1024;
    public const int ChunkSize = 64 * 1024;

    // Network defaults
    public const string DefaultServerHost = "0.0.0.0";
    public const string DefaultClientHost = "127.0.0.1";
    public const int DefaultPort = 5000;

    // Capacity and message limits
    public const int MaxClients = 50;
    public const long MaxFileSize = 50L * 1024 * 1024;
    public const long MaxSpoolBytes = 500L * 1024 * 1024;
    public const int SendQueueMaxSize = 64;
    public const int DownloadQueueMaxSize = 2;
    public const int MaxUploadsPerClient = 2;
    public const int MaxDownloadsPerClient = 2;
    public const int MaxChatChars = 2000;
    public const int MaxUsernameChars = 32;
    public const int MaxFilenameChars = 255;
    public const int TransferIdHexChars = 32;
    public const int Sha256HexChars = 64;

    // Liveness and housekeeping
    public const double HeartbeatIntervalSeconds = 10.0;
    public const double HeartbeatTimeoutSeconds = 30.0;
    public const double HandshakeTimeoutSeconds = 10.0;
    public const double SocketTimeoutSeconds = 60.0;
    public const double SlowConsumerTimeoutSeconds = 5.0;
    public const int SpoolTtlSeconds = 60 * 60;
    public const double CleanupIntervalSeconds = 60.0;

    // Default directories
    public const string DefaultSpoolDir = "spool";
    public const string DefaultDownloadDir = "downloads";
}
