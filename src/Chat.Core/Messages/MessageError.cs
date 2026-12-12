namespace Chat.Core.Messages;

/// <summary>A validation failure that can be reported to the client.</summary>
public sealed class MessageError : Exception
{
    public string Code { get; }
    public string Detail { get; }

    public MessageError(string code, string detail)
        : base(detail)
    {
        Code = code;
        Detail = detail;
    }
}
