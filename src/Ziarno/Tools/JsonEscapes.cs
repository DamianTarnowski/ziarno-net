using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Ziarno.Tools;

/// <summary>
/// Texts written in JSON with the sequences <c>\n</c>, <c>\t</c> or <c>\u00A0</c>. In such text the masking rules see the letter "n" right before a
/// digit, so a number at the start of a line is no longer a number for them. This class gives them the text as it was in the object.
/// </summary>
internal static class JsonEscapes
{
    private static bool LooksLikeScalarArray(ReadOnlySpan<char> text)
    {
        text = text.Trim();
        if (text is not ['[', .., ']']) return false;
        foreach (var ch in text)
        {
            if (ch is '[' or ']' or ',' || char.IsWhiteSpace(ch)) continue;
            return char.IsAsciiDigit(ch) || ch is '-' or 't' or 'f' or 'n';
        }
        return false;
    }

    public static bool IsCollection(string text)
    {
        if (text.AsSpan().Trim() is not ['{' or '[', .., '}' or ']']) return false;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text), new JsonReaderOptions { AllowMultipleValues = true });
            while (reader.Read())
            {
                if (reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray)) return false;
                reader.Skip();
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // Only complete JSON objects and arrays have typed values. Positions refer to UTF-16, as in the masker's matches.
    public static List<(int Start, int End)>? ValueRanges(string text, bool strings = false)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed is not ['{' or '[', .., '}' or ']']) return null;
        var bytes = Encoding.UTF8.GetBytes(text);
        List<(int, int)>? result = null;
        var cursor = 0;
        var offset = 0;
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowMultipleValues = true });
            while (reader.Read())
            {
                if (reader.CurrentDepth == 0 && reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray
                    or JsonTokenType.EndObject or JsonTokenType.EndArray)) return null;
                if (strings ? reader.TokenType != JsonTokenType.String
                    : reader.TokenType is not (JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null))
                    continue;

                var start = (int)reader.TokenStartIndex;
                var end = (int)reader.BytesConsumed;
                offset += Encoding.UTF8.GetCharCount(bytes.AsSpan(cursor, start - cursor));
                var length = strings ? Encoding.UTF8.GetCharCount(bytes.AsSpan(start, end - start)) : end - start;
                (result ??= []).Add((offset, offset + length));
                offset += length;
                cursor = end;
            }
        }
        catch (JsonException)
        {
            return null;
        }
        return result;
    }

    // The masker has already found the numbers in one scan. Only markers outside quoted strings need JSON quotes.
    public static string QuoteRedactions(string original, string masked, ReadOnlySpan<string> markers)
    {
        StringBuilder? result = null;
        var copied = 0;
        var position = 0;
        while (position < masked.Length && masked.AsSpan(position).IndexOfAny('"', '[') is >= 0 and var offset)
        {
            position += offset;
            if (masked[position] == '"')
            {
                if (!TryFindEnd(masked, position + 1, out var end, out _)) return masked;
                position = end + 1;
                continue;
            }

            var size = MarkerLength(masked.AsSpan(position), markers);
            if (size == 0)
            {
                position++;
                continue;
            }
            if (result is null)
            {
                if (!IsCollection(original)) return masked;
                result = new StringBuilder(masked.Length);
            }

            var start = position;
            while (start > copied && NumberPart(masked[start - 1])) start--;
            do
            {
                position += size;
                while (position < masked.Length && NumberPart(masked[position])) position++;
                size = MarkerLength(masked.AsSpan(position), markers);
            } while (size != 0);

            result.Append(masked, copied, start - copied).Append('"').Append(masked, start, position - start).Append('"');
            copied = position;
        }
        return result is null ? masked : result.Append(masked, copied, masked.Length - copied).ToString();

        static int MarkerLength(ReadOnlySpan<char> rest, ReadOnlySpan<string> values)
        {
            if (rest.Length < 2 || rest[0] != '[' || !char.IsAsciiLetter(rest[1])) return 0;
            foreach (var marker in values)
                if (rest.StartsWith(marker, StringComparison.Ordinal)) return marker.Length;
            return 0;
        }

        static bool NumberPart(char value) => char.IsAsciiDigit(value) || value is '-' or '+' or '.' or 'e' or 'E';
    }

    // Preserve offsets for the dictionary. A comma in a string can be a decimal separator, the one between two array items cannot.
    public static string WithoutSyntax(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] == '"')
            {
                if (!TryFindEnd(text, i + 1, out var end, out var escaped)) return text;
                var part = text.AsSpan(i + 1, end - i - 1);
                if (escaped || (LooksLikeScalarArray(part) && ValueRanges(part.ToString()) is not null))
                    chars.AsSpan(i, end - i + 1).Fill('\0');
                else
                    chars[i] = chars[end] = '\0';
                i = end;
            }
            else if (char.IsWhiteSpace(chars[i]) || chars[i] is '[' or ']' or '{' or '}' or ',' or ':')
            {
                chars[i] = '\0';
            }
        }
        return new string(chars);
    }

    private static string EncodeLiteral(string value, ReadOnlySpan<char> source)
    {
        if (!source.ContainsAny('\u00A0', '\u202F')) return JavaScriptEncoder.UnsafeRelaxedJsonEscaping.Encode(value);

        var encoded = new StringBuilder(value.Length);
        var start = 0;
        while (value.AsSpan(start).IndexOfAny('\u00A0', '\u202F') is >= 0 and var offset)
        {
            var end = start + offset;
            if (start < end) encoded.Append(JavaScriptEncoder.UnsafeRelaxedJsonEscaping.Encode(value[start..end]));
            encoded.Append(value[end]);
            start = end + 1;
        }
        if (start < value.Length) encoded.Append(JavaScriptEncoder.UnsafeRelaxedJsonEscaping.Encode(value[start..]));
        return encoded.ToString();
    }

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
        if ((!includePlainStrings && !text.Contains('\\') && !text.Contains('[')) || !text.Contains('"'))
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
            // An array of numbers in a JSON string can contain no escapes at all.
            var decoded = escaped ? Decode(text.AsSpan(start, end - start)) : includePlainStrings ? text[start..end] : null;
            if (decoded is null && !escaped && LooksLikeScalarArray(text.AsSpan(start, end - start)))
            {
                var array = text[start..end];
                if (ValueRanges(array) is not null) decoded = array;
            }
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
            var encoded = EncodeLiteral(changed, text.AsSpan(start, end - start));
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
