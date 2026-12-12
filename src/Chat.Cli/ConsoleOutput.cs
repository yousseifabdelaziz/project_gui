using System.Globalization;
using System.Text;

namespace Chat.Cli;

/// <summary>
/// Thread-safe console output that can redraw an active input line.
/// Events from the client reader thread and prompt edits from the input loop
/// are serialized through one lock.
/// </summary>
public sealed class ConsoleOutput
{
    private readonly object _gate = new();
    private readonly TextWriter _stream;
    private string _buffer = string.Empty;
    private bool _active;
    private bool _closed;

    public string Prompt { get; }
    public bool IsInteractive { get; }
    public bool UseAnsi { get; }

    public ConsoleOutput(
        string prompt,
        bool interactive,
        TextWriter? stream = null,
        bool? ansi = null)
    {
        Prompt = prompt;
        IsInteractive = interactive;
        _stream = stream ?? Console.Out;
        UseAnsi = ansi ?? (interactive && AnsiConsole.TryEnable());
    }

    public void PrintLine(string? text = null)
    {
        var normalized = (text ?? string.Empty)
            .Replace("\r\n", "\n")
            .Replace('\r', '\n');
        var rawLines = normalized.Split('\n');
        var lines = rawLines.Select(SafeDisplay).ToArray();

        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            if (_active)
            {
                ClearLineLocked();
                foreach (var line in lines)
                {
                    WriteLocked(line + "\n");
                }
                RedrawLocked();
            }
            else
            {
                foreach (var line in lines)
                {
                    WriteLocked(line + "\n");
                }
            }
            FlushLocked();
        }
    }

    public void BeginInput()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }
            _active = true;
            _buffer = string.Empty;
            RedrawLocked();
            FlushLocked();
        }
    }

    public void Append(string text)
    {
        lock (_gate)
        {
            if (_closed || !_active)
            {
                return;
            }
            ClearLineLocked();
            _buffer += text;
            RedrawLocked();
            FlushLocked();
        }
    }

    public void Backspace()
    {
        lock (_gate)
        {
            if (_closed || !_active || _buffer.Length == 0)
            {
                return;
            }
            ClearLineLocked();
            _buffer = _buffer[..^1];
            // Do not leave a dangling high surrogate behind.
            if (_buffer.Length > 0 &&
                char.IsLowSurrogate(_buffer[^1]) &&
                _buffer.Length > 1 &&
                char.IsHighSurrogate(_buffer[^2]))
            {
                _buffer = _buffer[..^2];
            }
            RedrawLocked();
            FlushLocked();
        }
    }

    public string SubmitLine()
    {
        lock (_gate)
        {
            if (!_active)
            {
                return string.Empty;
            }
            var line = _buffer;
            _buffer = string.Empty;
            _active = false;
            WriteLocked("\n");
            FlushLocked();
            return line;
        }
    }

    public void CancelInput()
    {
        lock (_gate)
        {
            if (!_active)
            {
                return;
            }
            _buffer = string.Empty;
            _active = false;
            WriteLocked("\n");
            FlushLocked();
        }
    }

    public void Close()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }
            if (_active)
            {
                _buffer = string.Empty;
                _active = false;
                WriteLocked("\n");
                FlushLocked();
            }
            _closed = true;
        }
    }

    private void ClearLineLocked()
    {
        if (UseAnsi)
        {
            WriteLocked("\r\x1b[2K");
        }
        else
        {
            var width = DisplayWidth(Prompt + _buffer);
            WriteLocked("\r" + new string(' ', Math.Max(width, 1)) + "\r");
        }
    }

    private void RedrawLocked() => WriteLocked(Prompt + _buffer);

    private void WriteLocked(string text)
    {
        if (_closed)
        {
            return;
        }
        try
        {
            _stream.Write(text);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _closed = true;
        }
    }

    private void FlushLocked()
    {
        try
        {
            _stream.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _closed = true;
        }
    }

    /// <summary>Replace terminal control characters in untrusted text.</summary>
    public static string SafeDisplay(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (character == '\t')
            {
                builder.Append("    ");
            }
            else if (char.IsControl(character))
            {
                builder.Append(' ');
            }
            else
            {
                builder.Append(character);
            }
        }
        return builder.ToString();
    }

    private static int DisplayWidth(string text)
    {
        var width = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsCombining(rune))
            {
                continue;
            }
            width += IsWide(rune) ? 2 : 1;
        }
        return width;
    }

    private static bool IsCombining(Rune rune)
    {
        var value = rune.Value;
        return value is >= 0x0300 and <= 0x036F
            or >= 0x1AB0 and <= 0x1AFF
            or >= 0x1DC0 and <= 0x1DFF
            or >= 0x20D0 and <= 0x20FF
            or >= 0xFE20 and <= 0xFE2F;
    }

    private static bool IsWide(Rune rune)
    {
        var value = rune.Value;
        return value is >= 0x1100 and <= 0x115F
            or >= 0x2E80 and <= 0xA4CF
            or >= 0xAC00 and <= 0xD7A3
            or >= 0xF900 and <= 0xFAFF
            or >= 0xFE10 and <= 0xFE19
            or >= 0xFE30 and <= 0xFE6F
            or >= 0xFF00 and <= 0xFF60
            or >= 0xFFE0 and <= 0xFFE6
            or >= 0x1F300 and <= 0x1FAFF
            or >= 0x20000 and <= 0x3FFFD;
    }
}

internal static class Formatting
{
    public static string FormatSize(long size)
    {
        if (size < 0)
        {
            return "?";
        }

        double value = size;
        foreach (var unit in new[] { "B", "KiB", "MiB", "GiB", "TiB" })
        {
            if (value < 1024 || unit == "TiB")
            {
                return unit == "B"
                    ? $"{size} B"
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"{value:F1} {unit}");
            }
            value /= 1024;
        }
        return $"{size} B";
    }

    public static string FormatTimestamp(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }
        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            return parsed.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }
        return ConsoleOutput.SafeDisplay(value);
    }

    public static string Unquote(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2 &&
            trimmed[0] == trimmed[^1] &&
            trimmed[0] is '"' or '\'')
        {
            return trimmed[1..^1];
        }
        return trimmed;
    }
}
