namespace Chat.Core.Messages;

public static class MessageTypes
{
    // Control and social messages
    public const string Hello = "hello";
    public const string Welcome = "welcome";
    public const string Chat = "chat";
    public const string Presence = "presence";
    public const string Error = "error";
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string ServerShutdown = "server_shutdown";

    // File-transfer messages
    public const string FileOffer = "file_offer";
    public const string FileReady = "file_ready";
    public const string FileChunk = "file_chunk";
    public const string FileComplete = "file_complete";
    public const string FileStored = "file_stored";
    public const string FileAvailable = "file_available";
    public const string FileGet = "file_get";
    public const string FileBegin = "file_begin";
    public const string FileEnd = "file_end";
}

public static class ErrorCodes
{
    public const string BadFrame = "bad_frame";
    public const string BadJson = "bad_json";
    public const string BadType = "bad_type";
    public const string BadField = "bad_field";
    public const string NotAuthenticated = "not_authenticated";
    public const string NameTaken = "name_taken";
    public const string TooLarge = "too_large";
    public const string NotFound = "not_found";
    public const string Busy = "busy";
    public const string HashMismatch = "hash_mismatch";
    public const string SlowConsumer = "slow_consumer";
    public const string Internal = "internal";
}

public static class PresenceEvents
{
    public const string Join = "join";
    public const string Leave = "leave";
}
