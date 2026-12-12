using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Chat.Core.Config;

namespace Chat.Core.Messages;

public static class Validators
{
    private static readonly Regex UsernameRegex = new(
        "^[A-Za-z0-9_.-]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TransferIdRegex = new(
        "^[0-9a-f]{32}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Sha256Regex = new(
        "^[0-9a-f]{64}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex InvalidFilenameChars = new(
        "[\\x00-\\x1f<>:\"/\\\\|?*]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> ReservedWindowsNames = new(
        new[]
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        },
        StringComparer.OrdinalIgnoreCase);

    public static string ValidateUsername(string? value, int maxChars = ChatLimits.MaxUsernameChars)
    {
        if (value is null)
        {
            throw new MessageError(ErrorCodes.BadField, "user must be a string");
        }
        var count = RuneCount(value);
        if (count < 1 || count > maxChars)
        {
            throw new MessageError(
                ErrorCodes.BadField,
                $"user must be 1..{maxChars} characters");
        }
        if (!UsernameRegex.IsMatch(value))
        {
            throw new MessageError(
                ErrorCodes.BadField,
                "user may contain only letters, digits, '.', '_' and '-'");
        }
        return value;
    }

    public static string ValidateHello(JsonObject header, int maxUsernameChars = ChatLimits.MaxUsernameChars)
    {
        return ValidateUsername(JsonHelpers.GetString(header, "user"), maxUsernameChars);
    }

    public static string ValidateChat(JsonObject header, int maxChatChars = ChatLimits.MaxChatChars)
    {
        var text = JsonHelpers.GetString(header, "text");
        if (text is null)
        {
            throw new MessageError(ErrorCodes.BadField, "text must be a string");
        }
        if (text.Trim().Length == 0)
        {
            throw new MessageError(ErrorCodes.BadField, "text must not be empty");
        }
        if (RuneCount(text) > maxChatChars)
        {
            throw new MessageError(
                ErrorCodes.TooLarge,
                $"text exceeds {maxChatChars} characters");
        }
        if (text.Contains('\0'))
        {
            throw new MessageError(ErrorCodes.BadField, "text must not contain NUL");
        }
        return text;
    }

    public static string SanitizeFilename(string? value, int maxChars = ChatLimits.MaxFilenameChars)
    {
        if (value is null)
        {
            throw new MessageError(ErrorCodes.BadField, "filename must be a string");
        }

        var name = value.Replace('\\', '/');
        var slash = name.LastIndexOf('/');
        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }
        name = name.Trim();
        name = InvalidFilenameChars.Replace(name, "_").Trim(' ', '.');
        if (name.Length == 0 || name is "." or "..")
        {
            name = "download";
        }

        var stem = name.Split('.', 2)[0];
        if (ReservedWindowsNames.Contains(stem))
        {
            name = "_" + name;
        }

        maxChars = Math.Max(1, maxChars);
        if (RuneCount(name) > maxChars)
        {
            var dot = name.LastIndexOf('.');
            var suffix = dot >= 0 ? name[(dot + 1)..] : string.Empty;
            if (dot >= 0 && RuneCount(suffix) <= 10)
            {
                var keep = Math.Max(1, maxChars - RuneCount(suffix) - 1);
                name = TruncateRunes(name[..dot], keep) + "." + suffix;
            }
            else
            {
                name = TruncateRunes(name, maxChars);
            }
        }

        return name.Length == 0 ? "download" : name;
    }

    public static string ValidateTransferId(string? value)
    {
        if (value is null || !TransferIdRegex.IsMatch(value))
        {
            throw new MessageError(
                ErrorCodes.BadField,
                "transfer_id must be 32 lowercase hex characters");
        }
        return value;
    }

    public static string ValidateSha256(string? value)
    {
        if (value is null || !Sha256Regex.IsMatch(value))
        {
            throw new MessageError(
                ErrorCodes.BadField,
                "sha256 must be 64 lowercase hex characters");
        }
        return value;
    }

    public static FileOffer ValidateFileOffer(
        JsonObject header,
        long maxFileSize = ChatLimits.MaxFileSize,
        int maxFilenameChars = ChatLimits.MaxFilenameChars)
    {
        return new FileOffer(
            TransferId: ValidateTransferId(JsonHelpers.GetString(header, "transfer_id")),
            Filename: SanitizeFilename(JsonHelpers.GetString(header, "filename"), maxFilenameChars),
            Size: RequireInt(header, "size", minimum: 0, maximum: maxFileSize),
            Sha256: ValidateSha256(JsonHelpers.GetString(header, "sha256")));
    }

    public static (string TransferId, long Offset) ValidateFileChunk(
        JsonObject header,
        byte[] payload,
        int chunkSize = ChatLimits.ChunkSize)
    {
        var transferId = ValidateTransferId(JsonHelpers.GetString(header, "transfer_id"));
        var offset = RequireInt(header, "offset", minimum: 0);
        if (payload.Length == 0)
        {
            throw new MessageError(ErrorCodes.BadField, "file chunk payload is empty");
        }
        if (payload.Length > chunkSize)
        {
            throw new MessageError(
                ErrorCodes.TooLarge,
                $"file chunk exceeds {chunkSize} bytes");
        }
        return (transferId, offset);
    }

    public static string ValidateFileComplete(JsonObject header)
    {
        return ValidateTransferId(JsonHelpers.GetString(header, "transfer_id"));
    }

    public static (string TransferId, long Offset) ValidateFileGet(JsonObject header)
    {
        var transferId = ValidateTransferId(JsonHelpers.GetString(header, "transfer_id"));
        var offset = header.ContainsKey("offset")
            ? RequireInt(header, "offset", minimum: 0)
            : 0;
        return (transferId, offset);
    }

    public static long RequireInt(
        JsonObject header,
        string field,
        long minimum = 0,
        long? maximum = null)
    {
        if (!header.TryGetPropertyValue(field, out var node) ||
            !JsonHelpers.TryGetStrictInt64(node, out var value))
        {
            throw new MessageError(ErrorCodes.BadField, $"{field} must be an integer");
        }
        if (value < minimum)
        {
            throw new MessageError(ErrorCodes.BadField, $"{field} must be >= {minimum}");
        }
        if (maximum is not null && value > maximum)
        {
            throw new MessageError(ErrorCodes.TooLarge, $"{field} must be <= {maximum}");
        }
        return value;
    }

    public static int RuneCount(string text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes())
        {
            count++;
        }
        return count;
    }

    public static string TruncateRunes(string text, int maxChars)
    {
        if (maxChars <= 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (count >= maxChars)
            {
                break;
            }
            builder.Append(rune.ToString());
            count++;
        }
        return builder.ToString();
    }
}
