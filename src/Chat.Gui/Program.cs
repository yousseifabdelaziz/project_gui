using System.Globalization;
using Chat.Core.Config;
using Chat.Core.Logging;

namespace Chat.Gui;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        var host = ChatLimits.DefaultClientHost;
        var port = ChatLimits.DefaultPort;
        var username = string.Empty;
        var downloadDir = ChatLimits.DefaultDownloadDir;
        var logLevel = LogLevel.Warning;

        try
        {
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

                switch (arg)
                {
                    case "--host":
                        host = Next();
                        break;
                    case "--port":
                        port = int.Parse(Next(), CultureInfo.InvariantCulture);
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
                            throw new ArgumentException($"invalid log level: {text}");
                        }
                        break;
                    default:
                        throw new ArgumentException($"unknown argument: {arg}");
                }
            }

            Log.Level = logLevel;
            Application.Run(new MainForm(host, port, username, downloadDir));
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.Message,
                "Chat & File Transfer",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }
}
