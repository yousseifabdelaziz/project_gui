using System.Diagnostics;
using System.Text;
using Chat.Core;
using Chat.Core.Client;
using Chat.Core.Messages;

namespace Chat.Verification;

internal static class CliChecks
{
    public static void Run()
    {
        Program.Section("cli: subprocess end-to-end");

        using var server = ServerFixture.Start(socketTimeout: 10.0);
        var root = TestUtil.TempDir("cli");
        var cliDownloads = Path.Combine(root, "cli-downloads");
        var bobDownloads = Path.Combine(root, "bob-downloads");
        var uploads = Path.Combine(root, "uploads");
        Directory.CreateDirectory(cliDownloads);
        Directory.CreateDirectory(uploads);

        var bobEvents = new EventCollector();
        var bob = new ChatClient(
            server.ClientConfig(bobDownloads),
            "bob",
            onEvent: bobEvents.Handler);
        Process? process = null;
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var outputLock = new object();

        string Snapshot()
        {
            lock (outputLock)
            {
                return stdout.ToString();
            }
        }

        try
        {
            bob.Connect();
            process = StartCli(server.Port, "cli", cliDownloads, stdout, stderr, outputLock);

            Program.Check("CLI connects and lists online users", () =>
            {
                Program.WaitFor(
                    () => Snapshot().Contains("connected as cli", StringComparison.Ordinal),
                    "CLI welcome",
                    10000);
                Program.WaitFor(
                    () => Snapshot().Contains("online: bob, cli", StringComparison.Ordinal),
                    "CLI online list",
                    5000);
            });

            Program.Check("server announces CLI presence to another client", () =>
            {
                var presence = bobEvents.WaitFor(
                    MessageTypes.Presence,
                    header =>
                        JsonHelpers.GetString(header, "event") == PresenceEvents.Join &&
                        JsonHelpers.GetString(header, "user") == "cli");
                Program.Equal("cli", JsonHelpers.GetString(presence, "user"));
            });

            Program.Check("CLI receives chat messages", () =>
            {
                bob.SendChat("hello from bob");
                Program.WaitFor(
                    () => Snapshot().Contains("bob: hello from bob", StringComparison.Ordinal),
                    "CLI chat line",
                    5000);
            });

            Program.Check("CLI ping receives a pong", () =>
            {
                WriteLine(process!, "/ping");
                Program.WaitFor(
                    () => Snapshot().Contains("[pong]", StringComparison.Ordinal),
                    "CLI pong",
                    5000);
            });

            Program.Check("CLI help text is stable", () =>
            {
                WriteLine(process!, "/help");
                Program.WaitFor(
                    () => Snapshot().Contains("Commands:", StringComparison.Ordinal),
                    "CLI help",
                    5000);
                Program.True(
                    Snapshot().Contains("/download <id> [name]", StringComparison.Ordinal),
                    "download usage line");
            });

            var cliSource = TestUtil.WriteFile(
                uploads,
                "cli.txt",
                TestUtil.Pattern(40_000, seed: 21));
            Program.Check("CLI upload reaches the server and peers", () =>
            {
                WriteLine(process!, $"/upload \"{cliSource}\"");
                Program.WaitFor(
                    () => Snapshot().Contains("[upload] stored cli.txt", StringComparison.Ordinal),
                    "CLI upload confirmation",
                    10000);

                var available = bobEvents.WaitFor(
                    MessageTypes.FileAvailable,
                    header =>
                        JsonHelpers.GetString(header, "filename") == "cli.txt" &&
                        JsonHelpers.GetString(header, "from") == "cli");
                var transferId = JsonHelpers.GetString(available, "transfer_id")!;
                var path = bob.DownloadFile(transferId, destDir: bobDownloads);
                Program.True(
                    File.ReadAllBytes(path).AsSpan().SequenceEqual(File.ReadAllBytes(cliSource)),
                    "peer download differs");
            });

            var bobSource = TestUtil.WriteFile(
                uploads,
                "bob-file.bin",
                TestUtil.Pattern(70_000, seed: 22));
            UploadResult? bobUpload = null;
            Program.Check("CLI download saves a shared file", () =>
            {
                bobUpload = bob.UploadFile(bobSource);
                Program.WaitFor(
                    () => Snapshot().Contains(
                        "[file] bob shared 'bob-file.bin'",
                        StringComparison.Ordinal),
                    "CLI file announcement",
                    10000);

                WriteLine(
                    process!,
                    $"/download {bobUpload.TransferId} cli-copy.bin");
                Program.WaitFor(
                    () => Snapshot().Contains("[download] saved", StringComparison.Ordinal),
                    "CLI download confirmation",
                    10000);

                var path = Path.Combine(cliDownloads, "cli-copy.bin");
                Program.WaitFor(() => File.Exists(path), "CLI downloaded file", 5000);
                Program.True(
                    File.ReadAllBytes(path).AsSpan().SequenceEqual(File.ReadAllBytes(bobSource)),
                    "CLI download differs");
            });

            Program.Check("CLI quits cleanly with bye", () =>
            {
                WriteLine(process!, "/quit");
                Program.True(process!.WaitForExit(10000), "CLI did not exit");
                Program.Equal(0, process.ExitCode, "CLI exit code");
                Program.True(
                    Snapshot().Contains("bye", StringComparison.Ordinal),
                    "missing bye");
            });
        }
        finally
        {
            try
            {
                if (process is { HasExited: false })
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
                // Best effort.
            }
            process?.Dispose();
            bob.Close();
            TestUtil.Cleanup(root);
        }
    }

    private static Process StartCli(
        int port,
        string username,
        string downloadDir,
        StringBuilder stdout,
        StringBuilder stderr,
        object outputLock)
    {
        var executable = TestUtil.CliExecutable();
        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = TestUtil.RepoRoot(),
        };

        if (executable.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            info.FileName = "dotnet";
            info.ArgumentList.Add(executable);
        }
        else
        {
            info.FileName = executable;
        }

        info.ArgumentList.Add("--host");
        info.ArgumentList.Add("127.0.0.1");
        info.ArgumentList.Add("--port");
        info.ArgumentList.Add(port.ToString());
        info.ArgumentList.Add("--username");
        info.ArgumentList.Add(username);
        info.ArgumentList.Add("--download-dir");
        info.ArgumentList.Add(downloadDir);
        info.ArgumentList.Add("--log-level");
        info.ArgumentList.Add("ERROR");

        var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data is not null)
            {
                lock (outputLock)
                {
                    stdout.AppendLine(args.Data);
                }
            }
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null)
            {
                lock (outputLock)
                {
                    stderr.AppendLine(args.Data);
                }
            }
        };

        if (!process.Start())
        {
            throw new InvalidOperationException("could not start Chat.Cli");
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.AutoFlush = true;
        return process;
    }

    private static void WriteLine(Process process, string line)
    {
        process.StandardInput.WriteLine(line);
    }
}
