using System.Text.Json.Nodes;
using Chat.Core;
using Chat.Core.Messages;

namespace Chat.Verification;

internal static class Module2Checks
{
    public static void Run()
    {
        Program.Section("module 2: handshake, presence, ordering, malformed input");

        using var server = ServerFixture.Start();
        using var alice = RawClient.Connect(server.Port);
        using var bob = RawClient.Connect(server.Port);

        Program.Check("handshake / welcome", () =>
        {
            alice.Send(MessageFactory.MakeHello("alice"));
            var welcome = alice.Expect(MessageTypes.Welcome);
            Program.Equal("alice", JsonHelpers.GetString(welcome, "user"));
            Program.Equal("alice", string.Join(",", Users(welcome)));
            Program.True(
                (JsonHelpers.GetString(welcome, "server_time") ?? "").EndsWith("Z"),
                "server_time ends with Z");
        });

        Program.Check("presence join / user list", () =>
        {
            bob.Send(MessageFactory.MakeHello("bob"));
            var welcome = bob.Expect(MessageTypes.Welcome);
            Program.Equal("alice,bob", string.Join(",", Users(welcome)));

            var presence = alice.Expect(MessageTypes.Presence);
            Program.Equal("join", JsonHelpers.GetString(presence, "event"));
            Program.Equal("bob", JsonHelpers.GetString(presence, "user"));
            Program.True(JsonHelpers.GetInt64(presence, "seq") is not null, "seq");
        });

        JsonObject? aliceChat = null;
        Program.Check("chat broadcast / timestamp / shared seq", () =>
        {
            alice.Send(ChatFrame("hello bob"));
            aliceChat = alice.Expect(MessageTypes.Chat);
            var bobChat = bob.Expect(MessageTypes.Chat);

            Program.Equal("alice", JsonHelpers.GetString(aliceChat, "from"));
            Program.Equal("hello bob", JsonHelpers.GetString(aliceChat, "text"));
            Program.Equal(
                JsonHelpers.GetInt64(aliceChat, "seq"),
                JsonHelpers.GetInt64(bobChat, "seq"),
                "same seq");
            Program.Equal(
                JsonHelpers.GetString(aliceChat, "msg_id"),
                JsonHelpers.GetString(bobChat, "msg_id"),
                "same msg_id");
            Program.True(
                (JsonHelpers.GetString(aliceChat, "ts") ?? "").EndsWith("Z"),
                "ts ends with Z");
        });

        Program.Check("ordered chat increments seq", () =>
        {
            bob.Send(ChatFrame("hi alice"));
            var bobChat = bob.Expect(MessageTypes.Chat);
            var aliceChat2 = alice.Expect(MessageTypes.Chat);
            Program.Equal(
                JsonHelpers.GetInt64(bobChat, "seq"),
                JsonHelpers.GetInt64(aliceChat2, "seq"),
                "same seq");
            Program.True(
                JsonHelpers.GetInt64(aliceChat2, "seq") >
                (JsonHelpers.GetInt64(aliceChat!, "seq") ?? 0),
                "sequence advanced");
        });

        Program.Check("ping / pong", () =>
        {
            alice.Send(new JsonObject
            {
                ["v"] = 1,
                ["type"] = MessageTypes.Ping,
                ["ts"] = 123,
            });
            var pong = alice.Expect(MessageTypes.Pong);
            Program.Equal(123L, JsonHelpers.GetInt64(pong, "ts"));
            Program.True(
                (JsonHelpers.GetString(pong, "server_time") ?? "").EndsWith("Z"),
                "server_time");
        });

        Program.Check("duplicate username rejected", () =>
        {
            using var carol = RawClient.Connect(server.Port);
            carol.Send(MessageFactory.MakeHello("alice"));
            var error = carol.Expect(MessageTypes.Error);
            Program.Equal(ErrorCodes.NameTaken, JsonHelpers.GetString(error, "code"));
            carol.ExpectClose();
        });

        Program.Check("chat before hello rejected", () =>
        {
            using var dave = RawClient.Connect(server.Port);
            dave.Send(ChatFrame("too early"));
            var error = dave.Expect(MessageTypes.Error);
            Program.Equal(
                ErrorCodes.NotAuthenticated,
                JsonHelpers.GetString(error, "code"));
            dave.ExpectClose();
        });

        Program.Check("malformed frame isolated / server still serving", () =>
        {
            using (var eve = RawClient.Connect(server.Port))
            {
                eve.Stream.Write(new byte[8]);
                eve.Stream.Flush();
                var error = eve.Expect(MessageTypes.Error);
                Program.Equal(ErrorCodes.BadFrame, JsonHelpers.GetString(error, "code"));
                eve.ExpectClose();
            }

            alice.Send(ChatFrame("still alive"));
            alice.Expect(MessageTypes.Chat);
            bob.Expect(MessageTypes.Chat);
        });

        Program.Check("presence leave", () =>
        {
            bob.Dispose();
            var leave = alice.Expect(MessageTypes.Presence);
            Program.Equal("leave", JsonHelpers.GetString(leave, "event"));
            Program.Equal("bob", JsonHelpers.GetString(leave, "user"));
        });

        Program.Check("chat after disconnect", () =>
        {
            alice.Send(ChatFrame("after bob left"));
            var chat = alice.Expect(MessageTypes.Chat);
            Program.Equal("after bob left", JsonHelpers.GetString(chat, "text"));
        });
    }

    private static JsonObject ChatFrame(string text)
    {
        return new JsonObject
        {
            ["v"] = 1,
            ["type"] = MessageTypes.Chat,
            ["text"] = text,
        };
    }

    private static IEnumerable<string> Users(JsonObject welcome)
    {
        if (welcome["users"] is not JsonArray users)
        {
            return Array.Empty<string>();
        }
        return users
            .Where(node => node is not null)
            .Select(node => node!.GetValue<string>());
    }
}
