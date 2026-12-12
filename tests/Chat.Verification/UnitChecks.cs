using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Chat.Core;
using Chat.Core.Config;
using Chat.Core.Hub;
using Chat.Core.Messages;
using Chat.Core.Protocol;

namespace Chat.Verification;

internal static class UnitChecks
{
    public static void Run()
    {
        Program.Section("unit: protocol and validation");

        Program.Check("frame prefix is big-endian header/payload length", () =>
        {
            var header = MessageFactory.MakeHello("alice");
            var payload = new byte[] { 1, 2, 3, 4 };
            var encoded = FrameCodec.EncodeFrame(header, payload);
            var headerLength = BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(0, 4));
            var payloadLength = BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(4, 4));

            var headerBytes = Encoding.UTF8.GetBytes(header.ToJsonString(
                new System.Text.Json.JsonSerializerOptions
                {
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }));
            Program.Equal((uint)headerBytes.Length, headerLength, "header length");
            Program.Equal((uint)payload.Length, payloadLength, "payload length");
            Program.True(encoded.Length == 8 + headerBytes.Length + payload.Length);
        });

        Program.Check("frame roundtrip preserves header and payload", () =>
        {
            var header = MessageFactory.MakeChat("id1", "alice", "hello", UtcClock.UtcNow());
            var payload = TestUtil.Pattern(7000);
            var encoded = FrameCodec.EncodeFrame(header, payload);
            using var stream = new MemoryStream(encoded);
            var frame = FrameCodec.ReadFrame(stream);
            Program.Equal("chat", JsonHelpers.GetString(frame.Header, "type"));
            Program.Equal("hello", JsonHelpers.GetString(frame.Header, "text"));
            Program.True(payload.AsSpan().SequenceEqual(frame.Payload));
        });

        Program.Check("zero header length is rejected", () =>
        {
            using var stream = new MemoryStream(new byte[8]);
            var error = Program.Throws<ProtocolException>(
                () => FrameCodec.ReadFrame(stream),
                "zero header");
            Program.Equal("bad_frame", error.Code);
        });

        Program.Check("oversized header length is rejected before allocation", () =>
        {
            var prefix = new byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(prefix.AsSpan(0, 4), 64 * 1024 + 1);
            using var stream = new MemoryStream(prefix);
            var error = Program.Throws<ProtocolException>(
                () => FrameCodec.ReadFrame(stream),
                "oversized header");
            Program.Equal("bad_frame", error.Code);
        });

        Program.Check("invalid UTF-8 header maps to bad_json", () =>
        {
            var prefix = new byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(prefix.AsSpan(0, 4), 2);
            var frame = prefix.Concat(new byte[] { 0xff, 0xfe }).ToArray();
            using var stream = new MemoryStream(frame);
            var error = Program.Throws<ProtocolException>(
                () => FrameCodec.ReadFrame(stream),
                "bad utf8");
            Program.Equal("bad_json", error.Code);
        });

        Program.Check("malformed JSON maps to bad_json", () =>
        {
            var error = DecodeBytes(Encoding.UTF8.GetBytes("{"));
            Program.Equal("bad_json", error.Code);
        });

        Program.Check("non-object header maps to bad_type", () =>
        {
            var error = DecodeBytes(Encoding.UTF8.GetBytes("[]"));
            Program.Equal("bad_type", error.Code);
        });

        Program.Check("wrong protocol version maps to bad_frame", () =>
        {
            var error = DecodeBytes(
                Encoding.UTF8.GetBytes("{\"v\":2,\"type\":\"hello\"}"));
            Program.Equal("bad_frame", error.Code);
        });

        Program.Check("missing message type maps to bad_type", () =>
        {
            var error = DecodeBytes(Encoding.UTF8.GetBytes("{\"v\":1}"));
            Program.Equal("bad_type", error.Code);
        });

        Program.Check("username validation and rune length", () =>
        {
            Program.Equal("alice", Validators.ValidateUsername("alice"));
            Program.Throws<MessageError>(
                () => Validators.ValidateUsername(""),
                "empty username");
            Program.Throws<MessageError>(
                () => Validators.ValidateUsername("bad name"),
                "space in username");
            Program.Throws<MessageError>(
                () => Validators.ValidateUsername(new string('a', 33)),
                "too many characters");
            Program.Equal(
                new string('a', 32),
                Validators.ValidateUsername(new string('a', 32)));
        });

        Program.Check("chat validation rejects empty, NUL, and oversized text", () =>
        {
            var empty = new JsonObject { ["text"] = "   " };
            var nul = new JsonObject { ["text"] = "a\0b" };
            var tooLong = new JsonObject { ["text"] = new string('x', 2001) };
            var ok = new JsonObject { ["text"] = new string('x', 2000) };

            Program.Throws<MessageError>(() => Validators.ValidateChat(empty), "empty");
            Program.Throws<MessageError>(() => Validators.ValidateChat(nul), "NUL");
            var error = Program.Throws<MessageError>(
                () => Validators.ValidateChat(tooLong),
                "too long");
            Program.Equal("too_large", error.Code);
            Program.Equal(2000, Validators.ValidateChat(ok).Length);
        });

        Program.Check("filename sanitizer strips traversal and control characters", () =>
        {
            Program.Equal("evil.txt", Validators.SanitizeFilename("../../evil.txt"));
            Program.Equal("evil.txt", Validators.SanitizeFilename(@"..\..\evil.txt"));
            Program.Equal("b.txt", Validators.SanitizeFilename("a\\b.txt"));
            Program.Equal("a_b.txt", Validators.SanitizeFilename("a\u0001b.txt"));
            Program.Equal("download", Validators.SanitizeFilename("..."));
            Program.Equal("_CON.txt", Validators.SanitizeFilename("CON.txt"));
            Program.Equal("_LPT9.log", Validators.SanitizeFilename("LPT9.log"));
        });

        Program.Check("filename sanitizer preserves a short extension when truncating", () =>
        {
            var name = new string('a', 300) + ".txt";
            var sanitized = Validators.SanitizeFilename(name);
            Program.Equal(255, Validators.RuneCount(sanitized), "length in runes");
            Program.True(sanitized.EndsWith(".txt", StringComparison.Ordinal));
        });

        Program.Check("transfer id and SHA-256 shapes are strict", () =>
        {
            var id = MessageFactory.NewTransferId();
            Program.Equal(32, id.Length);
            Program.Equal(id, Validators.ValidateTransferId(id));
            Program.Throws<MessageError>(
                () => Validators.ValidateTransferId(id.ToUpperInvariant()),
                "uppercase id");

            var sha = TestUtil.Sha256Hex(Encoding.UTF8.GetBytes("x"));
            Program.Equal(64, sha.Length);
            Program.Equal(sha, Validators.ValidateSha256(sha));
            Program.Throws<MessageError>(
                () => Validators.ValidateSha256(sha.ToUpperInvariant()),
                "uppercase sha");
        });

        Program.Check("strict integer parsing rejects bool, float, and string", () =>
        {
            Program.True(JsonHelpers.TryGetStrictInt64(JsonNode.Parse("42"), out var value));
            Program.Equal(42L, value);
            Program.True(!JsonHelpers.TryGetStrictInt64(JsonNode.Parse("true"), out _));
            Program.True(!JsonHelpers.TryGetStrictInt64(JsonNode.Parse("1.0"), out _));
            Program.True(!JsonHelpers.TryGetStrictInt64(JsonNode.Parse("1e3"), out _));
            Program.True(!JsonHelpers.TryGetStrictInt64(JsonNode.Parse("\"1\""), out _));
            Program.True(JsonHelpers.TryGetStrictInt64(JsonNode.Parse("-5"), out value));
            Program.Equal(-5L, value);
        });

        Program.Check("UTC timestamps have millisecond precision and Z suffix", () =>
        {
            var stamp = UtcClock.UtcNow();
            Program.True(
                System.Text.RegularExpressions.Regex.IsMatch(
                    stamp,
                    @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$"),
                stamp);
        });

        Program.Check("config defaults and validation rules", () =>
        {
            var defaults = new ServerConfig(port: 5000);
            Program.Equal(50, defaults.MaxClients);
            Program.Equal(50L * 1024 * 1024, defaults.MaxFileSize);
            Program.Equal(TimeSpan.FromSeconds(30), defaults.HeartbeatTimeout);

            Program.Throws<ArgumentException>(
                () => new ServerConfig(port: 0),
                "port zero");
            Program.Throws<ArgumentException>(
                () => new ServerConfig(
                    heartbeatInterval: TimeSpan.FromSeconds(10),
                    heartbeatTimeout: TimeSpan.FromSeconds(10)),
                "timeout not greater than interval");
            Program.Throws<ArgumentException>(
                () => new ServerConfig(
                    maxFileSize: 100,
                    maxSpoolBytes: 50),
                "file larger than spool");
        });

        Program.Check("hub broadcasts share sequence numbers and order", () =>
        {
            var hub = new Hub();
            var alice = new FakeSession(1);
            var bob = new FakeSession(2);
            Program.True(hub.Add(alice));
            Program.True(hub.Add(bob));
            Program.True(hub.RegisterUsername(alice, "alice"));
            Program.True(hub.RegisterUsername(bob, "bob"));
            hub.Activate(alice);
            hub.Activate(bob);

            hub.Broadcast(MessageFactory.MakeChat("m1", "alice", "one", UtcClock.UtcNow()));
            hub.Broadcast(MessageFactory.MakeChat("m2", "bob", "two", UtcClock.UtcNow()));

            Program.Equal(2, alice.Inbox.Count);
            Program.Equal(2, bob.Inbox.Count);
            var aSeq = JsonHelpers.GetInt64(alice.Inbox[0], "seq");
            var bSeq = JsonHelpers.GetInt64(bob.Inbox[0], "seq");
            Program.Equal(aSeq, bSeq, "same seq");
            Program.Equal(aSeq + 1, JsonHelpers.GetInt64(bob.Inbox[1], "seq"));
        });

        Program.Check("hub rejects a duplicate username atomically", () =>
        {
            var hub = new Hub();
            var first = new FakeSession(1);
            var second = new FakeSession(2);
            hub.Add(first);
            hub.Add(second);
            Program.True(hub.RegisterUsername(first, "alice"));
            Program.True(!hub.RegisterUsername(second, "alice"));
            Program.True(hub.Remove(first));
            Program.True(hub.RegisterUsername(second, "alice"));
        });

        Program.Check("hub collects slow consumers and closes them after broadcast", () =>
        {
            var hub = new Hub();
            var slow = new FakeSession(1) { MaxInbox = 0 };
            var fast = new FakeSession(2);
            hub.Add(slow);
            hub.Add(fast);
            hub.RegisterUsername(slow, "slow");
            hub.RegisterUsername(fast, "fast");
            hub.Activate(slow);
            hub.Activate(fast);

            var closed = hub.Broadcast(
                MessageFactory.MakeChat("m", "fast", "hi", UtcClock.UtcNow()));
            Program.Equal(1, closed.Count);
            Program.True(slow.Closed, "slow session closed");
            Program.Equal(1, fast.Inbox.Count);
        });
    }

    private static ProtocolException DecodeBytes(byte[] headerBytes)
    {
        var frame = new byte[8 + headerBytes.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)headerBytes.Length);
        headerBytes.CopyTo(frame, 8);
        using var stream = new MemoryStream(frame);
        return Program.Throws<ProtocolException>(
            () => FrameCodec.ReadFrame(stream),
            "decode header");
    }

    private sealed class FakeSession : IClientSession
    {
        public FakeSession(int clientId)
        {
            ClientId = clientId;
        }

        public int ClientId { get; }
        public string? Username { get; set; }
        public bool Authenticated { get; set; }
        public bool Closed { get; private set; }
        public long ConnectedAt => 0;
        public long LastSeen { get; set; }
        public List<JsonObject> Inbox { get; } = new();
        public int MaxInbox { get; init; } = int.MaxValue;

        public bool TryEnqueue(JsonObject header, byte[]? payload = null)
        {
            if (Inbox.Count >= MaxInbox)
            {
                Close("slow");
                return false;
            }
            Inbox.Add((JsonObject)header.DeepClone());
            return true;
        }

        public bool TryEnqueueBroadcast(JsonObject header, byte[]? payload = null)
        {
            if (Inbox.Count >= MaxInbox)
            {
                return false;
            }
            Inbox.Add((JsonObject)header.DeepClone());
            return true;
        }

        public void Close(string reason, bool graceful = false) => Closed = true;
    }
}
