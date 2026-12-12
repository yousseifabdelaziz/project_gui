using System.Text.Json.Nodes;

namespace Chat.Core.Protocol;

public sealed record Frame(JsonObject Header, byte[] Payload)
{
    public static Frame Create(JsonObject header, byte[]? payload = null)
        => new(header, payload ?? Array.Empty<byte>());
}

/// <summary>A frame waiting in a bounded outbound queue.</summary>
internal sealed class OutboundFrame
{
    public static readonly OutboundFrame Stop = new();

    private OutboundFrame()
    {
        IsStop = true;
        Header = new JsonObject();
        Payload = Array.Empty<byte>();
    }

    public OutboundFrame(JsonObject header, byte[]? payload)
    {
        Header = header;
        Payload = payload ?? Array.Empty<byte>();
    }

    public bool IsStop { get; }
    public JsonObject Header { get; }
    public byte[] Payload { get; }
}
