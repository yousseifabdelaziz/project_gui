using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Chat.Core;
using Chat.Core.Client;
using Chat.Core.Config;
using Chat.Core.Logging;
using Chat.Core.Messages;

namespace Chat.Cli;

public sealed class CliSession
{
    private static readonly Regex FullTransferId = new(
        "^[0-9a-f]{32}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly object _filesLock = new();
    private readonly Dictionary<string, JsonObject> _available = new(StringComparer.Ordinal);
    private readonly ManualResetEventSlim _stop = new(false);
    private Thread? _keepalive;

    public string Username { get; }
    public ConsoleOutput Console { get; }
    public ChatClient Client { get; }
    public JobRunner Jobs { get; }

    public CliSession(ClientConfig config, string username, ConsoleOutput console)
    {
        Username = username;
        Console = console;
        Client = new ChatClient(
            config,
            username,
            onEvent: OnEvent,
            onClose: OnClose);
        Jobs = new JobRunner(console);
    }

    public JsonObject Connect()
    {
        var welcome = Client.Connect();
        var user = JsonHelpers.GetString(welcome, "user") ?? Username;
        Console.PrintLine(
            $"connected as {user} to {Client.Config.Host}:{Client.Config.Port}");

        if (welcome.TryGetPropertyValue("users", out var usersNode) &&
            usersNode is JsonArray users)
        {
            var names = users
                .Select(node => ConsoleOutput.SafeDisplay(node?.GetValue<string>()))
                .ToList();
            if (names.Count > 0)
            {
                Console.PrintLine("online: " + string.Join(", ", names));
            }
        }

        Console.PrintLine("type /help for commands, /quit to exit");
        StartKeepalive();
        return welcome;
    }

    public void Close()
    {
        if (!Jobs.Wait(10.0))
        {
            Console.PrintLine("[quit] closing with transfers still running");
        }
        _stop.Set();
        var keepalive = _keepalive;
        if (keepalive is not null &&
            keepalive != Thread.CurrentThread &&
            keepalive.IsAlive)
        {
            keepalive.Join(2000);
        }
        Client.Close();
    }

    public void Run()
    {
        var interactive = !System.Console.IsInputRedirected && Console.IsInteractive;
        if (interactive)
        {
            RunInteractive();
        }
        else
        {
            RunPiped();
        }
    }

    private void RunInteractive()
    {
        using var reader = new RawLineReader(Console);
        while (!_stop.IsSet)
        {
            try
            {
                var line = reader.ReadLine();
                if (!HandleLine(line))
                {
                    break;
                }
            }
            catch (InputEndException)
            {
                break;
            }
            catch (InputInterruptException)
            {
                Console.PrintLine("");
                break;
            }
        }
    }

    private void RunPiped()
    {
        var lines = new BlockingCollection<string?>(128);
        var reader = new Thread(() =>
        {
            try
            {
                string? line;
                while ((line = System.Console.In.ReadLine()) is not null)
                {
                    lines.TryAdd(line);
                }
            }
            finally
            {
                lines.CompleteAdding();
            }
        })
        {
            IsBackground = true,
            Name = "cli-stdin",
        };
        reader.Start();

        while (!_stop.IsSet)
        {
            if (!lines.TryTake(out var item, 200))
            {
                if (lines.IsCompleted && lines.Count == 0)
                {
                    break;
                }
                continue;
            }
            if (item is null)
            {
                break;
            }
            if (!HandleLine(item))
            {
                break;
            }
        }
    }

    // ------------------------------------------------------------------
    // Events
    // ------------------------------------------------------------------

    private void OnEvent(JsonObject header, byte[] payload)
    {
        var msgType = JsonHelpers.GetString(header, "type");

        switch (msgType)
        {
            case MessageTypes.Chat:
            {
                var stamp = Formatting.FormatTimestamp(
                    JsonHelpers.GetString(header, "ts"));
                var prefix = stamp.Length > 0 ? $"[{stamp}] " : string.Empty;
                Console.PrintLine(
                    $"{prefix}{JsonHelpers.GetString(header, "from") ?? "?"}: " +
                    $"{JsonHelpers.GetString(header, "text") ?? string.Empty}");
                break;
            }
            case MessageTypes.Presence:
            {
                var @event = JsonHelpers.GetString(header, "event");
                var verb = @event switch
                {
                    PresenceEvents.Join => "joined",
                    PresenceEvents.Leave => "left",
                    _ => ConsoleOutput.SafeDisplay(@event),
                };
                Console.PrintLine(
                    $"* {JsonHelpers.GetString(header, "user") ?? "?"} {verb}");
                break;
            }
            case MessageTypes.FileAvailable:
            {
                var transferId = JsonHelpers.GetString(header, "transfer_id") ?? "";
                lock (_filesLock)
                {
                    _available[transferId] = header;
                }
                var shortId = ShortId(transferId);
                Console.PrintLine(
                    $"[file] {JsonHelpers.GetString(header, "from") ?? "?"} shared " +
                    $"{Repr(JsonHelpers.GetString(header, "filename") ?? "?")} " +
                    $"({FormatSize(header)}) id={shortId}");
                Console.PrintLine($"       /download {shortId} [name]");
                break;
            }
            case MessageTypes.Error:
                Console.PrintLine(
                    $"[error] {JsonHelpers.GetString(header, "code") ?? "error"}: " +
                    $"{JsonHelpers.GetString(header, "detail") ?? string.Empty}");
                break;
            case MessageTypes.ServerShutdown:
                Console.PrintLine(
                    $"[server] shutting down: " +
                    $"{JsonHelpers.GetString(header, "reason") ?? string.Empty}");
                _stop.Set();
                break;
            default:
                Console.PrintLine($"[{msgType}] {header.ToJsonString()}");
                break;
        }
    }

    private void OnClose(ClientError error)
    {
        Console.PrintLine($"[disconnected] {error.Detail}");
        _stop.Set();
    }

    // ------------------------------------------------------------------
    // Keepalive
    // ------------------------------------------------------------------

    private void StartKeepalive()
    {
        var interval = Client.Config.HeartbeatInterval;
        if (interval <= TimeSpan.Zero)
        {
            return;
        }

        _keepalive = new Thread(() => KeepaliveLoop(interval))
        {
            IsBackground = true,
            Name = $"cli-keepalive-{Username}",
        };
        _keepalive.Start();
    }

    private void KeepaliveLoop(TimeSpan interval)
    {
        // The server reaps clients that stay silent for HeartbeatTimeout.
        // Pings keep LastSeen fresh without printing anything: ChatClient
        // consumes pong frames internally and never emits them as events.
        while (!_stop.Wait(interval))
        {
            if (!Client.Connected)
            {
                return;
            }
            try
            {
                Client.Ping(timeout: 5.0);
            }
            catch (ClientError ex)
            {
                Log.Debug($"CLI keepalive stopped: {ex.Detail}");
                return;
            }
            catch (Exception ex)
            {
                Log.Debug($"CLI keepalive stopped: {ex.Message}");
                return;
            }
        }
    }

    // ------------------------------------------------------------------
    // Commands
    // ------------------------------------------------------------------

    public bool HandleLine(string raw)
    {
        var line = raw.Trim();
        if (line.Length == 0)
        {
            return true;
        }

        if (line.StartsWith("//", StringComparison.Ordinal))
        {
            SendChat(line[1..]);
            return true;
        }

        if (!line.StartsWith('/'))
        {
            SendChat(line);
            return true;
        }

        var space = line.IndexOf(' ');
        var command = (space >= 0 ? line[..space] : line).ToLowerInvariant();
        var rest = space >= 0 ? line[(space + 1)..].Trim() : string.Empty;

        switch (command)
        {
            case "/quit":
            case "/exit":
                return false;
            case "/help":
                Console.PrintLine(HelpText);
                break;
            case "/upload":
                CmdUpload(rest);
                break;
            case "/download":
                CmdDownload(rest);
                break;
            case "/ping":
                CmdPing();
                break;
            default:
                Console.PrintLine($"unknown command '{command}'; type /help");
                break;
        }
        return true;
    }

    private void SendChat(string text)
    {
        try
        {
            Client.SendChat(text);
        }
        catch (ClientError ex)
        {
            Console.PrintLine($"[chat] failed: {ex.Detail}");
        }
    }

    private void CmdUpload(string rest)
    {
        if (rest.Length == 0)
        {
            Console.PrintLine("usage: /upload <path>");
            return;
        }

        var path = Path.GetFullPath(ExpandHome(Formatting.Unquote(rest)));
        if (!File.Exists(path))
        {
            Console.PrintLine($"[upload] not a file: {path}");
            return;
        }

        long size;
        try
        {
            size = new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.PrintLine($"[upload] cannot read {path}: {ex.Message}");
            return;
        }

        var name = Path.GetFileName(path);
        Console.PrintLine($"[upload] sending {name} ({Formatting.FormatSize(size)}) ...");

        Jobs.Start("upload", () =>
        {
            var result = Client.UploadFile(path);
            Console.PrintLine(
                $"[upload] stored {name} id={ShortId(result.TransferId)}");
        });
    }

    private void CmdDownload(string rest)
    {
        if (rest.Length == 0)
        {
            Console.PrintLine("usage: /download <id> [name]");
            return;
        }

        var space = rest.IndexOf(' ');
        var token = (space >= 0 ? rest[..space] : rest).Trim();
        var namePart = space >= 0 ? rest[(space + 1)..] : string.Empty;
        string? filename = namePart.Trim().Length > 0
            ? Formatting.Unquote(namePart)
            : null;

        if (token.Length == 0)
        {
            Console.PrintLine("usage: /download <id> [name]");
            return;
        }

        string transferId;
        try
        {
            transferId = ResolveTransfer(token);
        }
        catch (ArgumentException ex)
        {
            Console.PrintLine($"[download] {ex.Message}");
            return;
        }

        Console.PrintLine($"[download] requesting {ShortId(transferId)} ...");

        Jobs.Start("download", () =>
        {
            var path = Client.DownloadFile(transferId, filename: filename);
            var size = new FileInfo(path).Length;
            Console.PrintLine(
                $"[download] saved {path} ({Formatting.FormatSize(size)})");
        });
    }

    private void CmdPing()
    {
        var stopwatch = Stopwatch.StartNew();
        JsonObject pong;
        try
        {
            pong = Client.Ping(timeout: 5.0);
        }
        catch (ClientError ex)
        {
            Console.PrintLine($"[ping] failed: {ex.Detail}");
            return;
        }
        stopwatch.Stop();

        var serverTime = JsonHelpers.GetString(pong, "server_time") ?? string.Empty;
        var suffix = serverTime.Length > 0 ? $" (server {serverTime})" : string.Empty;
        Console.PrintLine(
            $"[pong] {stopwatch.Elapsed.TotalMilliseconds:F1} ms{suffix}");
    }

    private string ResolveTransfer(string token)
    {
        token = token.ToLowerInvariant();
        List<string> known;
        lock (_filesLock)
        {
            known = _available.Keys.ToList();
        }

        if (known.Contains(token, StringComparer.Ordinal))
        {
            return token;
        }

        var matches = known
            .Where(id => id.StartsWith(token, StringComparison.Ordinal))
            .ToList();
        if (matches.Count == 1)
        {
            return matches[0];
        }
        if (matches.Count > 1)
        {
            var shown = string.Join(", ", matches.Take(5).Select(ShortId));
            throw new ArgumentException(
                $"ambiguous id prefix '{token}': {shown}");
        }

        if (FullTransferId.IsMatch(token))
        {
            return token;
        }

        throw new ArgumentException(
            $"unknown transfer '{token}'; wait for a file event " +
            "or use the full 32-character id");
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static string ShortId(string transferId)
        => transferId.Length <= 8 ? transferId : transferId[..8];

    private static string FormatSize(JsonObject header)
    {
        var size = JsonHelpers.GetInt64(header, "size");
        return size is null ? "?" : Formatting.FormatSize(size.Value);
    }

    private static string Repr(string value)
    {
        return "'" + value.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
    }

    private static string ExpandHome(string path)
    {
        if (path == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        if (path.StartsWith("~/", StringComparison.Ordinal) ||
            path.StartsWith("~\\", StringComparison.Ordinal))
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                path[2..]);
        }
        return path;
    }

    private const string HelpText =
        """
        Commands:
          /help                    show this help
          /quit                    leave the chat
          /upload <path>           upload a file
          /download <id> [name]    download a shared file (id prefix is accepted)
          /ping                    measure a round trip to the server

        Anything else is sent as a chat message.  Use //text to send a literal /text.
        """;
}
