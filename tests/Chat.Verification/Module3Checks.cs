using System.Text.Json.Nodes;
using Chat.Core;
using Chat.Core.Client;
using Chat.Core.Messages;

namespace Chat.Verification;

internal static class Module3Checks
{
    public static void Run()
    {
        Program.Section("module 3: uploads, downloads, integrity, cleanup");

        using var server = ServerFixture.Start(maxFileSize: 8L * 1024 * 1024);
        var root = TestUtil.TempDir("module3");
        var uploadDir = Path.Combine(root, "uploads");
        var aliceDownloads = Path.Combine(root, "alice-downloads");
        var bobDownloads = Path.Combine(root, "bob-downloads");
        Directory.CreateDirectory(uploadDir);

        var aliceEvents = new EventCollector();
        var bobEvents = new EventCollector();
        var alice = new ChatClient(
            server.ClientConfig(aliceDownloads),
            "alice",
            onEvent: aliceEvents.Handler);
        var bob = new ChatClient(
            server.ClientConfig(bobDownloads),
            "bob",
            onEvent: bobEvents.Handler);
        RawClient? mallory = null;

        try
        {
            alice.Connect();
            bob.Connect();

            var data = TestUtil.Pattern(256 * 1024 + 123, seed: 7);
            var source = TestUtil.WriteFile(uploadDir, "report.txt", data);
            UploadResult? upload = null;

            Program.Check("upload stores the exact bytes and SHA-256", () =>
            {
                upload = alice.UploadFile(source);
                Program.Equal((long)data.Length, upload.Size);
                Program.Equal(TestUtil.Sha256Hex(data), upload.Sha256);
                Program.Equal(32, upload.TransferId.Length);
            });

            Program.Check("file_available announces sender, name, size, hash", () =>
            {
                var available = bobEvents.WaitFor(
                    MessageTypes.FileAvailable,
                    header => JsonHelpers.GetString(header, "transfer_id") == upload!.TransferId);
                Program.Equal("alice", JsonHelpers.GetString(available, "from"));
                Program.Equal("report.txt", JsonHelpers.GetString(available, "filename"));
                Program.Equal((long)data.Length, JsonHelpers.GetInt64(available, "size"));
                Program.Equal(
                    TestUtil.Sha256Hex(data),
                    JsonHelpers.GetString(available, "sha256"));
            });

            Program.Check("download is byte-identical with a verified hash", () =>
            {
                var path = bob.DownloadFile(
                    upload!.TransferId,
                    destDir: bobDownloads,
                    filename: "report.txt");
                Program.Equal("report.txt", Path.GetFileName(path));
                Program.True(
                    File.ReadAllBytes(path).AsSpan().SequenceEqual(data),
                    "downloaded bytes differ");
            });

            Program.Check("resume download saves a .from-<offset> name", () =>
            {
                var path = bob.DownloadFile(
                    upload!.TransferId,
                    destDir: bobDownloads,
                    filename: "report.txt",
                    offset: 1024);
                Program.Equal("report.from-1024.txt", Path.GetFileName(path));
                Program.True(
                    File.ReadAllBytes(path).AsSpan().SequenceEqual(data.AsSpan(1024)),
                    "resumed bytes differ");
            });

            Program.Check("zero-byte file roundtrip", () =>
            {
                var emptySource = TestUtil.WriteFile(uploadDir, "empty.bin", Array.Empty<byte>());
                var result = alice.UploadFile(emptySource);
                Program.Equal(0L, result.Size);
                Program.Equal(
                    TestUtil.Sha256Hex(Array.Empty<byte>()),
                    result.Sha256);

                bobEvents.WaitFor(
                    MessageTypes.FileAvailable,
                    header => JsonHelpers.GetString(header, "transfer_id") == result.TransferId);

                var path = bob.DownloadFile(
                    result.TransferId,
                    destDir: bobDownloads,
                    filename: "empty.bin");
                Program.Equal(0L, new FileInfo(path).Length);
            });

            Program.Check("completed file is present in the catalog", () =>
            {
                var meta = server.Server.Files.Get(upload!.TransferId);
                Program.NotNull(meta, "catalog entry");
                Program.Equal("report.txt", meta!.Filename);
                Program.Equal("alice", meta.Owner);
                Program.Equal((long)data.Length, meta.Size);
                Program.True(
                    server.Server.Files.ListFiles().Any(item =>
                        item.TransferId == upload.TransferId),
                    "catalog listing");
            });

            Program.Check("path traversal filename is neutralized", () =>
            {
                var payload = TestUtil.Pattern(900, seed: 3);
                mallory = RawClient.Connect(server.Port);
                mallory.Send(MessageFactory.MakeHello("mallory"));
                mallory.Expect(MessageTypes.Welcome);

                var id = MessageFactory.NewTransferId();
                mallory.Send(MessageFactory.MakeFileOffer(
                    id,
                    "../../evil.txt",
                    payload.Length,
                    TestUtil.Sha256Hex(payload)));
                mallory.Expect(MessageTypes.FileReady);
                mallory.Send(MessageFactory.MakeFileChunk(id, 0), payload);
                mallory.Send(MessageFactory.MakeFileComplete(id));
                mallory.Expect(MessageTypes.FileStored);
                var ownCopy = mallory.Expect(MessageTypes.FileAvailable);
                Program.Equal(id, JsonHelpers.GetString(ownCopy, "transfer_id"));

                var available = bobEvents.WaitFor(
                    MessageTypes.FileAvailable,
                    header => JsonHelpers.GetString(header, "transfer_id") == id);
                Program.Equal("evil.txt", JsonHelpers.GetString(available, "filename"));

                var path = bob.DownloadFile(
                    id,
                    destDir: bobDownloads,
                    filename: "evil.txt");
                Program.Equal("evil.txt", Path.GetFileName(path));
            });

            Program.Check("hash mismatch is reported and the spool file is removed", () =>
            {
                Program.NotNull(mallory, "mallory connection");
                var payload = TestUtil.Pattern(4096, seed: 11);
                var raw = mallory!;
                var id = MessageFactory.NewTransferId();
                raw.Send(MessageFactory.MakeFileOffer(
                    id,
                    "corrupt.bin",
                    payload.Length,
                    new string('0', 64)));
                raw.Expect(MessageTypes.FileReady);
                raw.Send(MessageFactory.MakeFileChunk(id, 0), payload);
                raw.Send(MessageFactory.MakeFileComplete(id));

                var error = raw.Expect(MessageTypes.Error);
                Program.Equal(ErrorCodes.HashMismatch, JsonHelpers.GetString(error, "code"));
                Program.Equal(id, JsonHelpers.GetString(error, "ref"));
                Program.True(!File.Exists(Path.Combine(server.SpoolDir, id + ".part")));
                Program.True(!File.Exists(Path.Combine(server.SpoolDir, id + ".bin")));
            });

            Program.Check("unknown transfer id fails the pending download", () =>
            {
                var error = Program.Throws<ClientError>(
                    () => bob.DownloadFile(new string('0', 32), destDir: bobDownloads),
                    "unknown id");
                Program.Equal(ErrorCodes.NotFound, error.Code);
            });

            Program.Check("disconnect aborts an in-progress upload", () =>
            {
                var id = MessageFactory.NewTransferId();
                var payload = TestUtil.Pattern(1024, seed: 5);
                using (var raw = RawClient.Connect(server.Port))
                {
                    raw.Send(MessageFactory.MakeHello("eve"));
                    raw.Expect(MessageTypes.Welcome);
                    raw.Send(MessageFactory.MakeFileOffer(
                        id,
                        "partial.bin",
                        1024 * 1024,
                        new string('a', 64)));
                    raw.Expect(MessageTypes.FileReady);
                    raw.Send(MessageFactory.MakeFileChunk(id, 0), payload);
                }

                Program.WaitFor(
                    () => !File.Exists(Path.Combine(server.SpoolDir, id + ".part")),
                    "partial upload cleanup",
                    5000);
                Program.True(server.Server.Files.Get(id) is null, "no catalog entry");
            });

            Program.Check("chat still works after file transfers", () =>
            {
                alice.SendChat("after files");
                var chat = bobEvents.WaitFor(
                    MessageTypes.Chat,
                    header => JsonHelpers.GetString(header, "text") == "after files");
                Program.Equal("alice", JsonHelpers.GetString(chat, "from"));
            });
        }
        finally
        {
            mallory?.Dispose();
            alice.Close();
            bob.Close();
            TestUtil.Cleanup(root);
        }
    }
}
