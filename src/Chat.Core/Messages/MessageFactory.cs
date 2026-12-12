using System.Text.Json.Nodes;
using Chat.Core.Config;

namespace Chat.Core.Messages;

public static class MessageFactory
{
    public static string NewMessageId() => Guid.NewGuid().ToString("N");
    public static string NewTransferId() => Guid.NewGuid().ToString("N");

    public static JsonObject MakeHello(string user) => Base(MessageTypes.Hello) is { } hello
        ? With(hello, "user", user)
        : throw new InvalidOperationException();

    public static JsonObject MakeWelcome(string user, string serverTime, IEnumerable<string> users)
    {
        var header = Base(MessageTypes.Welcome);
        header["user"] = user;
        header["server_time"] = serverTime;
        header["users"] = ToJsonArray(users);
        return header;
    }

    public static JsonObject MakeChat(
        string msgId,
        string sender,
        string text,
        string ts,
        long? seq = null)
    {
        var header = Base(MessageTypes.Chat);
        header["msg_id"] = msgId;
        header["from"] = sender;
        header["text"] = text;
        header["ts"] = ts;
        if (seq is not null)
        {
            header["seq"] = seq.Value;
        }
        return header;
    }

    public static JsonObject MakePresence(
        string @event,
        string user,
        string ts,
        long? seq = null)
    {
        if (@event is not (PresenceEvents.Join or PresenceEvents.Leave))
        {
            throw new ArgumentException($"invalid presence event: {@event}", nameof(@event));
        }

        var header = Base(MessageTypes.Presence);
        header["event"] = @event;
        header["user"] = user;
        header["ts"] = ts;
        if (seq is not null)
        {
            header["seq"] = seq.Value;
        }
        return header;
    }

    public static JsonObject MakeError(string code, string detail, string? @ref = null)
    {
        var header = Base(MessageTypes.Error);
        header["code"] = code;
        header["detail"] = detail;
        if (@ref is not null)
        {
            header["ref"] = @ref;
        }
        return header;
    }

    public static JsonObject MakePong(JsonNode? clientTs, string serverTime)
    {
        var header = Base(MessageTypes.Pong);
        header["ts"] = clientTs?.DeepClone();
        header["server_time"] = serverTime;
        return header;
    }

    public static JsonObject MakePing(JsonNode? ts)
    {
        var header = Base(MessageTypes.Ping);
        header["ts"] = ts?.DeepClone();
        return header;
    }

    public static JsonObject MakeServerShutdown(string reason)
    {
        var header = Base(MessageTypes.ServerShutdown);
        header["reason"] = reason;
        return header;
    }

    public static JsonObject MakeFileOffer(
        string transferId,
        string filename,
        long size,
        string sha256)
    {
        var header = Base(MessageTypes.FileOffer);
        header["transfer_id"] = transferId;
        header["filename"] = filename;
        header["size"] = size;
        header["sha256"] = sha256;
        return header;
    }

    public static JsonObject MakeFileReady(string transferId, long offset)
    {
        var header = Base(MessageTypes.FileReady);
        header["transfer_id"] = transferId;
        header["offset"] = offset;
        return header;
    }

    public static JsonObject MakeFileChunk(string transferId, long offset)
    {
        var header = Base(MessageTypes.FileChunk);
        header["transfer_id"] = transferId;
        header["offset"] = offset;
        return header;
    }

    public static JsonObject MakeFileComplete(string transferId)
    {
        var header = Base(MessageTypes.FileComplete);
        header["transfer_id"] = transferId;
        return header;
    }

    public static JsonObject MakeFileStored(string transferId, string sha256)
    {
        var header = Base(MessageTypes.FileStored);
        header["transfer_id"] = transferId;
        header["sha256"] = sha256;
        return header;
    }

    public static JsonObject MakeFileAvailable(
        string transferId,
        string sender,
        string filename,
        long size,
        string sha256,
        string ts,
        long? seq = null)
    {
        var header = Base(MessageTypes.FileAvailable);
        header["transfer_id"] = transferId;
        header["from"] = sender;
        header["filename"] = filename;
        header["size"] = size;
        header["sha256"] = sha256;
        header["ts"] = ts;
        if (seq is not null)
        {
            header["seq"] = seq.Value;
        }
        return header;
    }

    public static JsonObject MakeFileGet(string transferId, long offset = 0)
    {
        var header = Base(MessageTypes.FileGet);
        header["transfer_id"] = transferId;
        header["offset"] = offset;
        return header;
    }

    public static JsonObject MakeFileBegin(
        string transferId,
        string filename,
        long size,
        string sha256,
        long offset)
    {
        var header = Base(MessageTypes.FileBegin);
        header["transfer_id"] = transferId;
        header["filename"] = filename;
        header["size"] = size;
        header["sha256"] = sha256;
        header["offset"] = offset;
        return header;
    }

    public static JsonObject MakeFileEnd(string transferId, string sha256)
    {
        var header = Base(MessageTypes.FileEnd);
        header["transfer_id"] = transferId;
        header["sha256"] = sha256;
        return header;
    }

    private static JsonObject Base(string messageType)
    {
        return new JsonObject
        {
            ["v"] = ChatLimits.ProtocolVersion,
            ["type"] = messageType,
        };
    }

    private static JsonObject With(JsonObject header, string key, string value)
    {
        header[key] = value;
        return header;
    }

    private static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values)
        {
            array.Add(JsonValue.Create(value));
        }
        return array;
    }
}
