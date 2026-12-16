using System.Buffers.Text;

#nullable enable

namespace MihuBot.Helpers;

public static class Base64Helpers
{
    /// <summary>Strict base64 of exactly <paramref name="length"/> bytes. See <see cref="TryDecodeBase64(string?, int, int, out byte[])"/>.</summary>
    public static bool TryDecodeBase64(string? value, int length, out byte[] bytes) => TryDecodeBase64(value, length, length, out bytes);

    /// <summary>Strict unpadded base64url of exactly <paramref name="length"/> bytes. Whitespace and padding are rejected.</summary>
    public static bool TryDecodeBase64Url(string? value, int length, out byte[] bytes)
    {
        bytes = [];

        if (value is null || value.Length != Base64Url.GetEncodedLength(length))
        {
            return false;
        }

        byte[] decoded = new byte[length];

        if (!Base64Url.TryDecodeFromChars(value, decoded, out int written) || written != length)
        {
            return false;
        }

        bytes = decoded;
        return true;
    }

    /// <summary>Strict padded base64. Whitespace and other slack encodings are rejected.</summary>
    public static bool TryDecodeBase64(string? value, int minLength, int maxLength, out byte[] bytes)
    {
        bytes = [];

        if (value is null || value.Length % 4 != 0)
        {
            return false;
        }

        int padding = value.EndsWith("==", StringComparison.Ordinal) ? 2 : value.EndsWith('=') ? 1 : 0;
        int decodedLength = Base64.GetMaxDecodedFromUtf8Length(value.Length) - padding;

        if (decodedLength < minLength || decodedLength > maxLength)
        {
            return false;
        }

        // Convert silently skips whitespace, so the decoded length has to match what the input implies.
        byte[] decoded = new byte[decodedLength];

        if (!Convert.TryFromBase64Chars(value, decoded, out int written) || written != decodedLength)
        {
            return false;
        }

        bytes = decoded;
        return true;
    }
}
