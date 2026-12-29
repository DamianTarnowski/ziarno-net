using System.Diagnostics.CodeAnalysis;

namespace Ziarno.Usage.PostgreSql;

/// <summary>
/// Text that PostgreSQL accepts. It refuses U+0000, and Npgsql refuses half of a surrogate pair, such as an emoji cut in the middle. One such
/// character would stop the whole batch.
/// </summary>
internal static class StorableText
{
    /// <summary>Without U+0000 and with U+FFFD in place of half a character. Correct text is returned without copying.</summary>
    [return: NotNullIfNotNull(nameof(text))]
    public static string? Clean(string? text)
    {
        if (text is null)
        {
            return null;
        }

        if (text.Contains('\0', StringComparison.Ordinal))
        {
            text = text.Replace("\0", "", StringComparison.Ordinal);
        }

        char[]? copy = null;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                (copy ??= text.ToCharArray())[i] = '\uFFFD';
            }
        }

        return copy is null ? text : new string(copy);
    }
}
