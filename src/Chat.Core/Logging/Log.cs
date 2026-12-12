using System.Globalization;

namespace Chat.Core.Logging;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warning = 2,
    Error = 3,
}

/// <summary>
/// Tiny thread-safe console logger.  The project deliberately avoids a logging
/// package so the server remains easy to audit and run with only the BCL.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    public static LogLevel Level { get; set; } = LogLevel.Info;

    public static void Debug(string message) => Write(LogLevel.Debug, message);
    public static void Info(string message) => Write(LogLevel.Info, message);
    public static void Warn(string message) => Write(LogLevel.Warning, message);
    public static void Error(string message) => Write(LogLevel.Error, message);

    public static void Exception(string message, Exception exception)
    {
        Write(LogLevel.Error, $"{message}: {exception}");
    }

    private static void Write(LogLevel level, string message)
    {
        if (level < Level)
        {
            return;
        }

        var stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        var thread = Thread.CurrentThread.Name ?? "main";
        var line = $"{stamp} {level.ToString().ToUpperInvariant(),-8} {thread} {message}";
        lock (Gate)
        {
            Console.Error.WriteLine(line);
        }
    }
}

public static class LogLevelParser
{
    public static bool TryParse(string? text, out LogLevel level)
    {
        level = LogLevel.Info;
        return text?.ToUpperInvariant() switch
        {
            "DEBUG" => Set(LogLevel.Debug, out level),
            "INFO" => Set(LogLevel.Info, out level),
            "WARNING" => Set(LogLevel.Warning, out level),
            "ERROR" => Set(LogLevel.Error, out level),
            _ => false,
        };
    }

    private static bool Set(LogLevel value, out LogLevel level)
    {
        level = value;
        return true;
    }
}
