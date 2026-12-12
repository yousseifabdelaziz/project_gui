using Chat.Core.Config;
using Chat.Core.Logging;
using Chat.Core.Server;

namespace Chat.Server;

internal static class Program
{
    private static int Main(string[] args)
    {
        string host = ChatLimits.DefaultServerHost;
        int port = ChatLimits.DefaultPort;
        int maxClients = ChatLimits.MaxClients;
        string spoolDir = ChatLimits.DefaultSpoolDir;
        var logLevel = LogLevel.Info;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string Next()
            {
                if (i + 1 >= args.Length)
                {
                    throw new ArgumentException($"{arg} requires a value");
                }
                return args[++i];
            }

            try
            {
                switch (arg)
                {
                    case "--host":
                        host = Next();
                        break;
                    case "--port":
                        port = int.Parse(Next());
                        break;
                    case "--max-clients":
                        maxClients = int.Parse(Next());
                        break;
                    case "--spool-dir":
                        spoolDir = Next();
                        break;
                    case "--log-level":
                        var text = Next();
                        if (!LogLevelParser.TryParse(text, out logLevel))
                        {
                            throw new ArgumentException(
                                $"invalid log level: {text}");
                        }
                        break;
                    case "-h":
                    case "--help":
                        PrintUsage();
                        return 0;
                    default:
                        throw new ArgumentException($"unknown argument: {arg}");
                }
            }
            catch (FormatException)
            {
                Console.Error.WriteLine($"invalid value for {arg}");
                return 2;
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
        }

        Log.Level = logLevel;

        try
        {
            var config = new ServerConfig(
                host: host,
                port: port,
                maxClients: maxClients,
                spoolDir: spoolDir);
            var server = new ChatServer(config);
            var address = server.Start();

            Console.WriteLine(
                $"Chat server listening on {address.Host}:{address.Port} " +
                "(Ctrl+C to stop)");

            using var done = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                done.Set();
            };

            done.Wait();
            server.Shutdown();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"server failed: {ex.Message}");
            Log.Exception("server failed", ex);
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine(
            """
            Usage: Chat.Server [options]

              --host <host>          bind address (default 0.0.0.0)
              --port <port>          TCP port (default 5000)
              --max-clients <n>      connection limit (default 50)
              --spool-dir <dir>      file spool directory (default spool)
              --log-level <level>    DEBUG, INFO, WARNING, ERROR
            """);
    }
}
