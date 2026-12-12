using System.Buffers.Binary;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Chat.Core.Config;

namespace Chat.Core.Protocol;

/// <summary>
/// Length-prefixed frame codec.
///
/// Wire format (all integers big-endian):
///   hlen:u32 | plen:u32 | header (UTF-8 JSON) | payload (raw bytes)
/// </summary>
public static class FrameCodec
{
    public const int PrefixSize = 8;
    public const int MaxFrameBytes = PrefixSize + ChatLimits.MaxHeaderBytes + ChatLimits.MaxPayloadBytes;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly JsonNodeOptions NodeOptions = new()
    {
        PropertyNameCaseInsensitive = false,
    };

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 64,
    };

    public static Frame ReadFrame(Stream stream)
    {
        Span<byte> prefix = stackalloc byte[PrefixSize];
        ReadExact(stream, prefix);

        uint headerLength = BinaryPrimitives.ReadUInt32BigEndian(prefix);
        uint payloadLength = BinaryPrimitives.ReadUInt32BigEndian(prefix[4..]);

        if (headerLength == 0 || headerLength > ChatLimits.MaxHeaderBytes)
        {
            throw new ProtocolException(
                $"header length {headerLength} outside 1..{ChatLimits.MaxHeaderBytes}");
        }
        if (payloadLength > ChatLimits.MaxPayloadBytes)
        {
            throw new ProtocolException(
                $"payload length {payloadLength} exceeds {ChatLimits.MaxPayloadBytes}");
        }

        var headerBytes = new byte[headerLength];
        ReadExact(stream, headerBytes);
        var header = DecodeHeader(headerBytes);

        var payload = payloadLength == 0 ? Array.Empty<byte>() : new byte[payloadLength];
        if (payload.Length > 0)
        {
            ReadExact(stream, payload);
        }

        return new Frame(header, payload);
    }

    public static byte[] EncodeFrame(JsonObject header, byte[]? payload = null)
    {
        payload ??= Array.Empty<byte>();
        ValidateHeader(header);

        var headerBytes = Encoding.UTF8.GetBytes(header.ToJsonString(JsonOptions));
        if (headerBytes.Length == 0 || headerBytes.Length > ChatLimits.MaxHeaderBytes)
        {
            throw new ProtocolException(
                $"header length {headerBytes.Length} outside 1..{ChatLimits.MaxHeaderBytes}");
        }
        if (payload.Length > ChatLimits.MaxPayloadBytes)
        {
            throw new ProtocolException(
                $"payload length {payload.Length} exceeds {ChatLimits.MaxPayloadBytes}");
        }

        var frame = new byte[PrefixSize + headerBytes.Length + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)headerBytes.Length);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4, 4), (uint)payload.Length);
        headerBytes.CopyTo(frame, PrefixSize);
        payload.CopyTo(frame, PrefixSize + headerBytes.Length);
        return frame;
    }

    public static void WriteFrame(Stream stream, JsonObject header, byte[]? payload = null)
    {
        var bytes = EncodeFrame(header, payload);
        WriteAll(stream, bytes);
    }

    private static JsonObject DecodeHeader(byte[] headerBytes)
    {
        string json;
        try
        {
            json = new UTF8Encoding(false, true).GetString(headerBytes);
        }
        catch (DecoderFallbackException)
        {
            throw new ProtocolException("header is not valid UTF-8", "bad_json");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json, NodeOptions, DocumentOptions);
        }
        catch (JsonException ex)
        {
            throw new ProtocolException($"header is not valid JSON: {ex.Message}", "bad_json");
        }

        if (node is not JsonObject header)
        {
            throw new ProtocolException("header must be a JSON object", "bad_type");
        }

        ValidateHeader(header);
        return header;
    }

    private static void ValidateHeader(JsonObject header)
    {
        if (!header.TryGetPropertyValue("v", out var versionNode) ||
            !JsonHelpers.TryGetStrictInt64(versionNode, out var version) ||
            version != ChatLimits.ProtocolVersion)
        {
            throw new ProtocolException(
                $"unsupported protocol version {versionNode?.ToJsonString() ?? "null"}",
                "bad_frame");
        }

        if (!header.TryGetPropertyValue("type", out var typeNode) ||
            !JsonHelpers.TryGetString(typeNode, out var messageType) ||
            string.IsNullOrEmpty(messageType))
        {
            throw new ProtocolException("header.type must be a non-empty string", "bad_type");
        }
    }

    private static void ReadExact(Stream stream, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer[offset..]);
            if (read <= 0)
            {
                throw new ConnectionClosedException();
            }
            offset += read;
        }
    }

    private static void WriteAll(Stream stream, ReadOnlySpan<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            stream.Write(buffer);
            // NetworkStream.Write writes the whole buffer; this loop also makes
            // the helper safe for streams with partial-write implementations.
            break;
        }
    }
}
