using System.Globalization;

namespace Chat.Core.Messages;

public static class UtcClock
{
    /// <summary>
    /// Current UTC time as an ISO-8601 string with millisecond precision.
    /// Matches Python's ``isoformat(timespec="milliseconds").replace("+00:00", "Z")``.
    /// </summary>
    public static string UtcNow()
    {
        return DateTimeOffset.UtcNow.ToString(
            "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
            CultureInfo.InvariantCulture);
    }
}

/// <summary>Monotonic clock used for liveness timestamps and TTL checks.</summary>
public static class Monotonic
{
    public static long NowMs()
    {
        return (long)(System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 /
                      System.Diagnostics.Stopwatch.Frequency);
    }
}
