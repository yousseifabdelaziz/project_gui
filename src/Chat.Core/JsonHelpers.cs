using System.Globalization;
using System.Text.Json.Nodes;

namespace Chat.Core;

/// <summary>Small helpers used by both the frame codec and message validators.</summary>
public static class JsonHelpers
{
    public static bool TryGetString(JsonNode? node, out string value)
    {
        if (node is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text))
        {
            value = text;
            return true;
        }

        value = string.Empty;
        return false;
    }

    public static string? GetString(JsonObject header, string field)
    {
        return header.TryGetPropertyValue(field, out var node) && TryGetString(node, out var value)
            ? value
            : null;
    }

    /// <summary>
    /// Accept only JSON integer literals that fit in a signed 64-bit integer.
    /// This mirrors Python's ``type(value) is int`` check: booleans, floats,
    /// numeric strings, and null are all rejected.
    /// </summary>
    public static bool TryGetStrictInt64(JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue jsonValue)
        {
            return false;
        }

        var raw = jsonValue.ToJsonString();
        if (raw.Length == 0 ||
            raw.IndexOf('.') >= 0 ||
            raw.IndexOf('e') >= 0 ||
            raw.IndexOf('E') >= 0)
        {
            return false;
        }

        return long.TryParse(
            raw,
            NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out value);
    }

    public static long? GetInt64(JsonObject header, string field)
    {
        return header.TryGetPropertyValue(field, out var node) &&
               TryGetStrictInt64(node, out var value)
            ? value
            : null;
    }
}
