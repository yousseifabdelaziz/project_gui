namespace Chat.Core.Protocol;

/// <summary>A frame that cannot be encoded or decoded safely.</summary>
public sealed class ProtocolException : Exception
{
    public string Code { get; }

    public ProtocolException(string message, string code = "bad_frame")
        : base(message)
    {
        Code = code;
    }
}

/// <summary>The peer closed the connection before a complete frame arrived.</summary>
public sealed class ConnectionClosedException : IOException
{
    public ConnectionClosedException(string message = "peer closed the connection")
        : base(message)
    {
    }
}
