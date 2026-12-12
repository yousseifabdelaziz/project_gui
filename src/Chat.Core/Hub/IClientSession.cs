using System.Text.Json.Nodes;

namespace Chat.Core.Hub;

/// <summary>The small part of a client session that the hub needs.</summary>
public interface IClientSession
{
    int ClientId { get; }
    string? Username { get; set; }
    bool Authenticated { get; set; }
    bool Closed { get; }
    long ConnectedAt { get; }
    long LastSeen { get; set; }

    bool TryEnqueue(JsonObject header, byte[]? payload = null);

    /// <summary>
    /// Best-effort enqueue used by broadcast fan-out.  Unlike
    /// <see cref="TryEnqueue"/> it never closes the session, because the hub
    /// must collect slow consumers under its lock and close them afterwards.
    /// </summary>
    bool TryEnqueueBroadcast(JsonObject header, byte[]? payload = null);

    void Close(string reason, bool graceful = false);
}
