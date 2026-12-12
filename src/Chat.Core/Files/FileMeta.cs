namespace Chat.Core.Files;

/// <summary>Metadata for a committed file in the server catalog.</summary>
public sealed record FileMeta(
    string TransferId,
    string Filename,
    long Size,
    string Sha256,
    string Owner,
    string Path,
    long CreatedAtMs);

/// <summary>A file-transfer failure that can be reported to the client.</summary>
public sealed class FileStoreError : Exception
{
    public string Code { get; }
    public string Detail { get; }

    public FileStoreError(string code, string detail)
        : base(detail)
    {
        Code = code;
        Detail = detail;
    }
}
