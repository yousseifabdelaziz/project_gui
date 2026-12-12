namespace Chat.Core.Messages;

/// <summary>Validated metadata for an incoming file transfer.</summary>
public sealed record FileOffer(string TransferId, string Filename, long Size, string Sha256);
