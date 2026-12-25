using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;

namespace Ziarno.Tools;

/// <summary>
/// Texts written in JSON with the sequences <c>\n</c>, <c>\t</c> or <c>\u00A0</c>. In such text the masking rules see the letter "n" right before a
/// digit, so a number at the start of a line is no longer a number for them. This class gives them the text as it was in the object.
/// </summary>
internal static class JsonEscapes
{
    private static readonly SearchValues<char> LiteralEnd = SearchValues.Create(
        [.. Enumerable.Range(0, 0x20).Select(code => (char)code), '"', '\\']);

    /// <summary>
    /// Passes every JSON string with escape sequences, decoded, to <paramref name="change"/>. The text outside the strings and the strings that the
    /// function leaves alone stay as they are. The text does not have to be valid JSON: an unpaired quotation mark does no harm.
    /// </summary>
    /// <param name="text">A tool result, also inside <c>&lt;tool_data&gt;</c>.</param>
    /// <param name="change">Returns the changed text or the same one.</param>
    /// <param name="includePlainStrings">When restoring complete JSON, process plain strings too. A marker by itself contains no escape sequences.</param>
    /// <param name="nested">Only the outer layer of a tool result needs to escape the opening angle bracket.</param>
    public static string Replace(string text, Func<string, string> change, bool includePlainStrings = false, bool nested = false)
    {
        if ((!includePlainStrings && !text.Contains('\\')) || !text.Contains('"'))
        {
            return text;
        }

        StringBuilder? result = null;
        var copied = 0;
        var position = 0;
        while (position < text.Length && text.AsSpan(position).IndexOf('"') is >= 0 and var offset)
        {
            var start = position + offset + 1;
            var closed = TryFindEnd(text, start, out var end, out var escaped);
            if (!closed)
            {
                position = end;
                continue;
            }

            // A stray inch mark in e.g. 5" before a JSON array is a closing quote. Retry the other quote as the opening one.
            // After a complete string, skip its closing quote so the gap between two strings stays plain text.
            var unmatched = !includePlainStrings && start > 1 && char.IsLetterOrDigit(text[start - 2])
                && (!escaped || text.AsSpan(start, end - start).TrimEnd() is [.., '[' or '{' or ':' or ',']);
            position = unmatched ? end : end + 1;
            if (unmatched) continue;
            var decoded = escaped ? Decode(text.AsSpan(start, end - start)) : includePlainStrings ? text[start..end] : null;
            if (decoded is null)
            {
                continue;
            }

            var changed = change(decoded);
            if (string.Equals(changed, decoded, StringComparison.Ordinal))
            {
                continue;
            }

            // "<" stays escaped: the text may already be inside <tool_data>, and the decoded string may contain its closing tag.
            var encoded = JavaScriptEncoder.UnsafeRelaxedJsonEscaping.Encode(changed);
            (result ??= new StringBuilder(text.Length)).Append(text, copied, start - copied)
                .Append(nested ? encoded : encoded.Replace("<", "\\u003C", StringComparison.Ordinal));
            copied = end;
        }

        return result is null ? text : result.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>Looks for the quotation mark that ends the string. Without one, <paramref name="end"/> is the place where the search stopped.</summary>
    private static bool TryFindEnd(string text, int start, out int end, out bool escaped)
    {
        escaped = false;
        for (end = start; end < text.Length; end++)
        {
            var next = text.AsSpan(end).IndexOfAny(LiteralEnd);
            if (next < 0)
            {
                end = text.Length;
                return false;
            }

            end += next;
            if (text[end] != '\\')
            {
                return text[end] == '"';   // a raw control character cannot stand in a JSON string
            }

            escaped = true;
            end++;
            if (end < text.Length && text[end] < ' ')
            {
                return false;   // a backslash does not take a raw line break into the string („C:\” at the end of a line)
            }
        }

        end = text.Length;
        return false;
    }

    /// <summary>Text of the string, or <c>null</c> when a sequence is not valid. Half of a surrogate pair stays a half.</summary>
    private static string? Decode(ReadOnlySpan<char> literal)
    {
        var text = new StringBuilder(literal.Length);
        while (literal.IndexOf('\\') is >= 0 and var slash)
        {
            text.Append(literal[..slash]);
            literal = literal[(slash + 1)..];
            if (literal.IsEmpty)
            {
                return null;
            }

            var code = literal[0];
            literal = literal[1..];
            if (code == 'u')
            {
                if (literal.Length < 4 || !ushort.TryParse(literal[..4], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var unit))
                {
                    return null;
                }

                text.Append((char)unit);
                literal = literal[4..];
                continue;
            }

            var plain = code switch
            {
                '"' or '\\' or '/' => code,
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                'b' => '\b',
                'f' => '\f',
                _ => '\0',
            };
            if (plain == '\0')
            {
                return null;
            }

            text.Append(plain);
        }

        return text.Append(literal).ToString();
    }
}
