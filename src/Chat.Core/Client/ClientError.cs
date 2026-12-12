namespace Chat.Core.Client;

/// <summary>A local or server-reported client failure.</summary>
public sealed class ClientError : Exception
{
    public string Code { get; }
    public string Detail { get; }

    public ClientError(string code, string detail)
        : base(detail)
    {
        Code = code;
        Detail = detail;
    }
}

/// <summary>The server-confirmed result of one upload.</summary>
public sealed record UploadResult(string TransferId, string Sha256, long Size);
