using System.Text;
using Chat.Core.Client;
using Chat.Core.Config;
using Chat.Core.Logging;

namespace Chat.Cli;

internal static class Program
{
    private static int Main(string[] args)
    {
        var host = ChatLimits.DefaultClientHost;
        var port = ChatLimits.DefaultPort;
        string? username = null;
        var downloadDir = ChatLimits.DefaultDownloadDir;
        var logLevel = LogLevel.Warning;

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
                    case "--username":
                        username = Next();
                        break;
                    case "--download-dir":
                        downloadDir = Next();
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

        if (string.IsNullOrWhiteSpace(username))
        {
            Console.Error.WriteLine("--username is required");
            PrintUsage();
            return 2;
        }

        Log.Level = logLevel;
        TrySetUtf8Console();

        var interactive = !Console.IsInputRedirected && !Console.IsOutputRedirected;
        var console = new ConsoleOutput($"{username}> ", interactive);
        ClientConfig config;
        try
        {
            config = new ClientConfig(
                host: host,
                port: port,
                downloadDir: downloadDir);
        }
        catch (ArgumentException ex)
        {
            console.PrintLine($"invalid configuration: {ex.Message}");
            console.Close();
            return 2;
        }

        var session = new CliSession(config, username, console);
        try
        {
            session.Connect();
        }
        catch (Exception ex) when (ex is ClientError or IOException or System.Net.Sockets.SocketException)
        {
            console.PrintLine($"connect failed: {ex.Message}");
            session.Client.Close();
            console.Close();
            return 1;
        }

        try
        {
            session.Run();
        }
        catch (InputInterruptException)
        {
            console.PrintLine("");
        }
        finally
        {
            session.Close();
            console.PrintLine("bye");
            console.Close();
        }
        return 0;
    }

    private static void TrySetUtf8Console()
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException)
        {
            // Redirection or a legacy console may reject a code page change.
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine(
            """
            Usage: Chat.Cli --username <name> [options]

              --host <host>            server host (default 127.0.0.1)
              --port <port>            server port (default 5000)
              --username <name>        required display name
              --download-dir <dir>     download directory (default downloads)
              --log-level <level>      DEBUG, INFO, WARNING, ERROR
            """);
    }
}
