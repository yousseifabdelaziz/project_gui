using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Chat.Core;
using Chat.Core.Config;
using Chat.Core.Logging;
using Chat.Core.Messages;
using Chat.Core.Protocol;
using Chat.Core.Server;

namespace Chat.Verification;

internal static class Program
{
    internal static int Passed;
    internal static int Failed;

    private static int Main(string[] args)
    {
        Log.Level = LogLevel.Warning;
        var suite = (args.Length > 0 ? args[0] : "all").ToLowerInvariant();
        if (suite is "-h" or "--help" or "help")
        {
            Console.WriteLine(
                """
                Usage: Chat.Verification [unit|module2|module3|cli|gui|robustness|all]

                Each suite starts its own server on a free localhost port and
                uses temporary spool/download directories.
                """);
            return 0;
        }

        if (suite == "all")
        {
            UnitChecks.Run();
            Module2Checks.Run();
            Module3Checks.Run();
            CliChecks.Run();
            GuiChecks.Run();
            RobustnessChecks.Run();
        }
        else
        {
            var ran = suite switch
            {
                "unit" => Run(UnitChecks.Run),
                "module2" => Run(Module2Checks.Run),
                "module3" => Run(Module3Checks.Run),
                "cli" => Run(CliChecks.Run),
                "gui" => Run(GuiChecks.Run),
                "robustness" => Run(RobustnessChecks.Run),
                _ => Unknown(suite),
            };
            if (!ran)
            {
                return 2;
            }
        }

        Console.WriteLine();
        if (Failed == 0)
        {
            Console.WriteLine($"ALL CHECKS PASSED ({Passed})");
            return 0;
        }

        Console.WriteLine($"FAILURES: {Failed} (passed {Passed})");
        return 1;
    }

    private static bool Run(Action suite)
    {
        try
        {
            suite();
            return true;
        }
        catch (Exception ex)
        {
            Failed++;
            Console.WriteLine($"FAIL suite crashed: {ex}");
            return false;
        }
    }

    private static bool Unknown(string suite)
    {
        Console.Error.WriteLine($"unknown suite: {suite}");
        return false;
    }

    internal static void Section(string title)
    {
        Console.WriteLine();
        Console.WriteLine($"-- {title} --");
    }

    internal static void Check(string name, Action action)
    {
        try
        {
            action();
            Passed++;
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception ex)
        {
            Failed++;
            Console.WriteLine($"FAIL {name}: {ex.Message}");
            if (ex is not AssertionException)
            {
                Console.WriteLine(ex);
            }
        }
    }

    internal static void True(bool condition, string message = "expected true")
    {
        if (!condition)
        {
            throw new AssertionException(message);
        }
    }

    internal static void Equal<T>(T expected, T actual, string? what = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            var label = what is null ? "value" : what;
            throw new AssertionException(
                $"{label}: expected {Format(expected)}, got {Format(actual)}");
        }
    }

    internal static void NotNull(object? value, string what)
    {
        if (value is null)
        {
            throw new AssertionException($"{what} is null");
        }
    }

    internal static T Throws<T>(Action action, string what)
        where T : Exception
    {
        try
        {
            action();
        }
        catch (T ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new AssertionException(
                $"{what}: expected {typeof(T).Name}, got {ex.GetType().Name}: {ex.Message}");
        }
        throw new AssertionException($"{what}: expected {typeof(T).Name}, nothing thrown");
    }

    internal static void WaitFor(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return;
            }
            Thread.Sleep(25);
        }
        throw new AssertionException($"timed out waiting for {what}");
    }

    private static string Format<T>(T value)
    {
        return value switch
        {
            null => "null",
            string text => $"\"{text}\"",
            _ => value.ToString() ?? "null",
        };
    }
}

internal sealed class AssertionException : Exception
{
    public AssertionException(string message)
        : base(message)
    {
    }
}

/// <summary>A running server bound to a free localhost port.</summary>
internal sealed class ServerFixture : IDisposable
{
    public ChatServer Server { get; }
    public int Port { get; }
    public string SpoolDir { get; }

    private ServerFixture(ChatServer server, int port, string spoolDir)
    {
        Server = server;
        Port = port;
        SpoolDir = spoolDir;
    }

    public static ServerFixture Start(
        double socketTimeout = 5.0,
        double handshakeTimeout = 10.0,
        double heartbeatInterval = 10.0,
        double heartbeatTimeout = 30.0,
        long maxFileSize = ChatLimits.MaxFileSize,
        int maxUploadsPerClient = ChatLimits.MaxUploadsPerClient,
        int spoolTtlSeconds = ChatLimits.SpoolTtlSeconds,
        int maxClients = ChatLimits.MaxClients,
        string? spoolDir = null)
    {
        if (spoolDir is null)
        {
            spoolDir = Path.Combine(
                Path.GetTempPath(),
                "chat_verify_spool_" + Guid.NewGuid().ToString("N"));
        }
        Directory.CreateDirectory(spoolDir);

        var port = FreePort();
        var config = new ServerConfig(
            host: "127.0.0.1",
            port: port,
            spoolDir: spoolDir,
            maxClients: maxClients,
            maxFileSize: maxFileSize,
            maxUploadsPerClient: maxUploadsPerClient,
            heartbeatInterval: TimeSpan.FromSeconds(heartbeatInterval),
            heartbeatTimeout: TimeSpan.FromSeconds(heartbeatTimeout),
            handshakeTimeout: TimeSpan.FromSeconds(handshakeTimeout),
            socketTimeout: TimeSpan.FromSeconds(socketTimeout),
            spoolTtlSeconds: spoolTtlSeconds);
        var server = new ChatServer(config);
        server.Start();
        return new ServerFixture(server, port, spoolDir);
    }

    public ClientConfig ClientConfig(string downloadDir, double? socketTimeout = null)
    {
        return new ClientConfig(
            host: "127.0.0.1",
            port: Port,
            downloadDir: downloadDir,
            socketTimeout: socketTimeout is null
                ? TimeSpan.FromSeconds(5)
                : TimeSpan.FromSeconds(socketTimeout.Value));
    }

    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        Server.Shutdown();
        try
        {
            if (Directory.Exists(SpoolDir))
            {
                Directory.Delete(SpoolDir, recursive: true);
            }
        }
        catch (Exception)
        {
            // Best effort.
        }
    }
}

/// <summary>A raw frame-level client used for malformed and error-path tests.</summary>
internal sealed class RawClient : IDisposable
{
    private readonly TcpClient _tcp;
    public NetworkStream Stream { get; }

    private RawClient(TcpClient tcp)
    {
        _tcp = tcp;
        Stream = tcp.GetStream();
    }

    public static RawClient Connect(int port, int timeoutMs = 5000)
    {
        var tcp = new TcpClient
        {
            NoDelay = true,
            ReceiveTimeout = timeoutMs,
            SendTimeout = timeoutMs,
        };
        tcp.Connect(IPAddress.Loopback, port);
        return new RawClient(tcp);
    }

    public void Send(JsonObject header, byte[]? payload = null)
        => FrameCodec.WriteFrame(Stream, header, payload);

    public (JsonObject Header, byte[] Payload) Receive()
    {
        var frame = FrameCodec.ReadFrame(Stream);
        return (frame.Header, frame.Payload);
    }

    public JsonObject Expect(string type)
    {
        var frame = Receive();
        var actual = JsonHelpers.GetString(frame.Header, "type");
        Program.Equal(type, actual, "message type");
        return frame.Header;
    }

    public void ExpectClose()
    {
        try
        {
            var frame = Receive();
            throw new AssertionException(
                $"expected close, got {frame.Header.ToJsonString()}");
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            // Expected.
        }
    }

    public void Dispose() => _tcp.Dispose();
}

/// <summary>Collects client events and lets a test wait for one by type.</summary>
internal sealed class EventCollector
{
    private readonly object _gate = new();
    private readonly List<JsonObject> _events = new();

    public Action<JsonObject, byte[]> Handler => (header, _) =>
    {
        lock (_gate)
        {
            _events.Add(header);
            Monitor.PulseAll(_gate);
        }
    };

    public JsonObject WaitFor(
        string type,
        Func<JsonObject, bool>? predicate = null,
        int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        lock (_gate)
        {
            while (true)
            {
                var index = _events.FindIndex(header =>
                    JsonHelpers.GetString(header, "type") == type &&
                    (predicate is null || predicate(header)));
                if (index >= 0)
                {
                    var found = _events[index];
                    _events.RemoveAt(index);
                    return found;
                }

                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    throw new AssertionException(
                        $"timed out waiting for {type}; pending: " +
                        string.Join(", ", _events.Select(h => JsonHelpers.GetString(h, "type"))));
                }
                Monitor.Wait(_gate, (int)Math.Min(remaining, int.MaxValue));
            }
        }
    }
}

internal static class TestUtil
{
    public static string Sha256Hex(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static byte[] Pattern(int length, int seed = 1)
    {
        var data = new byte[length];
        var state = (uint)seed * 2654435761u + 1;
        for (var i = 0; i < length; i++)
        {
            state = state * 1664525u + 1013904223u;
            data[i] = (byte)(state >> 24);
        }
        return data;
    }

    public static string TempDir(string label)
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"chat_verify_{label}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    public static string WriteFile(string directory, string name, byte[] data)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    public static void Cleanup(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception)
        {
            // Best effort.
        }
    }

    public static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Chat.sln")))
            {
                return directory.FullName;
            }
            directory = directory.Parent;
        }
        throw new InvalidOperationException("cannot locate Chat.sln above the test binary");
    }

    public static string BuildConfiguration()
    {
        var netFolder = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar));
        return netFolder.Parent?.Name ?? "Debug";
    }

    public static string CliExecutable()
    {
        var path = Path.Combine(
            RepoRoot(),
            "src",
            "Chat.Cli",
            "bin",
            BuildConfiguration(),
            "net8.0",
            "Chat.Cli.exe");
        if (!File.Exists(path))
        {
            path = Path.Combine(
                RepoRoot(),
                "src",
                "Chat.Cli",
                "bin",
                BuildConfiguration(),
                "net8.0",
                "Chat.Cli.dll");
        }
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                "Chat.Cli has not been built; run dotnet build Chat.sln",
                path);
        }
        return path;
    }
}
