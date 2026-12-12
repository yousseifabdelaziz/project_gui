using Chat.Core;
using Chat.Core.Client;
using Chat.Core.Messages;

namespace Chat.Verification;

internal static class RobustnessChecks
{
    public static void Run()
    {
        Program.Section("robustness: timeouts, ordering race, pin/TTL");

        Program.Check("handshake timeout closes an idle connection", () =>
        {
            using var server = ServerFixture.Start(
                handshakeTimeout: 0.5,
                heartbeatInterval: 0.5,
                heartbeatTimeout: 1.0);
            using var raw = RawClient.Connect(server.Port);
            raw.ExpectClose();
        });

        Program.Check("heartbeat timeout reaps an authenticated idle client", () =>
        {
            using var server = ServerFixture.Start(
                handshakeTimeout: 5.0,
                heartbeatInterval: 0.5,
                heartbeatTimeout: 1.0);
            using var raw = RawClient.Connect(server.Port);
            raw.Send(MessageFactory.MakeHello("idle"));
            raw.Expect(MessageTypes.Welcome);
            raw.ExpectClose();
            Program.Equal(0, server.Server.Hub.Count());
        });

        Program.Check("welcome is queued before any broadcast can reach a new client", () =>
        {
            using var server = ServerFixture.Start();
            using var bob = RawClient.Connect(server.Port);
            bob.Send(MessageFactory.MakeHello("bob"));
            bob.Expect(MessageTypes.Welcome);
            using var alice = RawClient.Connect(server.Port);

            var sender = new Thread(() =>
            {
                for (var i = 0; i < 40; i++)
                {
                    try
                    {
                        bob.Send(new System.Text.Json.Nodes.JsonObject
                        {
                            ["v"] = 1,
                            ["type"] = MessageTypes.Chat,
                            ["text"] = $"spam {i}",
                        });
                    }
                    catch (Exception)
                    {
                        return;
                    }
                }
            })
            {
                IsBackground = true,
                Name = "verify-spam",
            };
            sender.Start();
            Thread.Sleep(10);

            alice.Send(MessageFactory.MakeHello("alice"));
            var first = alice.Receive();
            Program.Equal(
                MessageTypes.Welcome,
                JsonHelpers.GetString(first.Header, "type"),
                "first frame");
            sender.Join(5000);
        });

        Program.Check("a pinned catalog entry survives TTL cleanup", () =>
        {
            using var server = ServerFixture.Start(spoolTtlSeconds: 1);
            var root = TestUtil.TempDir("ttl");
            var alice = new ChatClient(
                server.ClientConfig(Path.Combine(root, "downloads")),
                "alice");
            try
            {
                alice.Connect();
                var source = TestUtil.WriteFile(
                    Path.Combine(root, "up"),
                    "keep.bin",
                    TestUtil.Pattern(2048, seed: 33));
                var result = alice.UploadFile(source);

                var meta = server.Server.Files.Get(result.TransferId);
                Program.NotNull(meta, "catalog entry");
                Program.NotNull(server.Server.Files.Pin(result.TransferId), "pin");

                Thread.Sleep(1300);
                server.Server.Files.CleanupExpired();
                Program.NotNull(
                    server.Server.Files.Get(result.TransferId),
                    "pinned catalog entry");
                Program.True(File.Exists(meta!.Path), "pinned spool file");

                server.Server.Files.Unpin(result.TransferId);
                server.Server.Files.CleanupExpired();
                Program.True(
                    server.Server.Files.Get(result.TransferId) is null,
                    "entry removed after unpin");
                Program.True(!File.Exists(meta.Path), "spool file removed");
            }
            finally
            {
                alice.Close();
                TestUtil.Cleanup(root);
            }
        });
    }
}
