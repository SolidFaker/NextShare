using System.Text;
using System.Text.Json;

namespace NextShare.Core.Networking;

public sealed record ClipboardPayload(string Data);

public static class ClipboardText
{
    public const int MaxUtf8Bytes = 32 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static ClipboardPayload Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        byte[] bytes = StrictUtf8.GetBytes(text);
        if (bytes.Length > MaxUtf8Bytes)
        {
            throw new ArgumentException($"Clipboard text exceeds {MaxUtf8Bytes} UTF-8 bytes.", nameof(text));
        }

        return new ClipboardPayload(Convert.ToBase64String(bytes));
    }

    public static string Decode(JsonElement payload)
    {
        string? encoded = payload.GetProperty("data").GetString();
        if (encoded is null)
        {
            throw new FormatException("Clipboard data is missing.");
        }

        byte[] bytes = Convert.FromBase64String(encoded);
        if (bytes.Length > MaxUtf8Bytes)
        {
            throw new FormatException("Clipboard text is too large.");
        }

        return StrictUtf8.GetString(bytes);
    }
}
