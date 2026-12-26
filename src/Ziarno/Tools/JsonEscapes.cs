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
    public static List<(int Start, int End)>? ValueRanges(string text, bool strings = false) =>
        Ranges(text, strings, phoneFields: false);

    private static List<(int Start, int End)>? Ranges(string text, bool strings, bool phoneFields)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed is not ['{' or '[', .., '}' or ']']) return null;
        var bytes = Encoding.UTF8.GetBytes(text);
        List<(int, int)>? result = null;
        var phone = false;
        Stack<int>? phoneArrays = null;
        var cursor = 0;
        var offset = 0;
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowMultipleValues = true });
            while (reader.Read())
            {
                if (reader.CurrentDepth == 0 && reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray
                    or JsonTokenType.EndObject or JsonTokenType.EndArray)) return null;
                if (phoneFields)
                {
                    if (reader.TokenType == JsonTokenType.PropertyName)
                    {
                        phone = PhoneKey(ref reader);
                        continue;
                    }
                    var labeled = phone;
                    phone = false;
                    if (labeled && reader.TokenType == JsonTokenType.StartArray)
                    {
                        (phoneArrays ??= new()).Push(reader.CurrentDepth);
                        continue;
                    }
                    if (phoneArrays is { Count: > 0 })
                    {
                        var depth = phoneArrays.Peek();
                        if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == depth)
                        {
                            phoneArrays.Pop();
                            continue;
                        }
                        // A phone list does not label members of nested objects or nested arrays.
                        labeled |= reader.CurrentDepth == depth + 1;
                    }
                    if (!labeled) continue;
                    if (reader.TokenType == JsonTokenType.Number)
                    {
                        var digits = reader.ValueSpan;
                        if (digits.Length != 9 || digits[0] == '0' || digits.ContainsAnyExceptInRange((byte)'0', (byte)'9')) continue;
                    }
                    else if (reader.TokenType != JsonTokenType.String || reader.ValueSpan.Length < 9
                        || !reader.ValueSpan.ContainsAnyInRange((byte)'0', (byte)'9')) continue;
                }
                else if (strings ? reader.TokenType != JsonTokenType.String
                    : reader.TokenType is not (JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null))
                    continue;

                var start = (int)reader.TokenStartIndex;
                var end = (int)reader.BytesConsumed;
                offset += Encoding.UTF8.GetCharCount(bytes.AsSpan(cursor, start - cursor));
                var length = reader.TokenType == JsonTokenType.String ? Encoding.UTF8.GetCharCount(bytes.AsSpan(start, end - start)) : end - start;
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

    private static string EncodeLiteral(string value, ReadOnlySpan<char> source, bool nested)
    {
        var encoded = EncodePreservingSpaces(value, source);
        return nested ? encoded : encoded.Replace("<", "\\u003C", StringComparison.Ordinal);
    }

    private static string EncodePreservingSpaces(string value, ReadOnlySpan<char> source)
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

    // A field label applies only to its own value. Decode both the name and the value.
    public static string MaskValues(string text, Func<string, bool, string> change, Func<string, string>? numericPhone, bool nested = false)
    {
        string Ordinary(string value) => change(value, false);
        var fields = numericPhone is not null && text.Contains('{') && text.Contains(':') && text.AsSpan().ContainsAny(PhoneHints)
            ? Ranges(text, strings: false, phoneFields: true) : null;
        if (fields is null) return Replace(text, Ordinary, nested: nested);

        var result = new StringBuilder(text.Length);
        var copied = 0;
        foreach (var (start, end) in fields)
        {
            result.Append(Replace(text[copied..start], Ordinary, nested: nested));
            if (text[start] == '"')
            {
                var literal = text.AsSpan(start + 1, end - start - 2);
                var value = Decode(literal)!;
                var changed = change(value, true);
                if (string.Equals(value, changed, StringComparison.Ordinal))
                    result.Append(text, start, end - start);
                else
                    result.Append('"').Append(EncodeLiteral(changed, literal, nested)).Append('"');
            }
            else
            {
                result.Append('"').Append(numericPhone!(text[start..end])).Append('"');
            }
            copied = end;
        }

        result.Append(Replace(text[copied..], Ordinary, nested: nested));
        return result.ToString();
    }

    // An escaped property name can still be a phone label. The JSON reader makes the final decision.
    private static readonly SearchValues<string> PhoneHints = SearchValues.Create(
        ["tel", "gsm", "fax", "faks", "mobile", "phone", @"\u"], StringComparison.OrdinalIgnoreCase);

    private static bool PhoneKey(ref Utf8JsonReader reader)
    {
        // The longest label fits even with a Unicode escape for every letter.
        Span<char> buffer = stackalloc char[96];
        if (reader.ValueSpan.Length > buffer.Length) return false;
        int length;
        try { length = reader.CopyString(buffer); }
        catch (InvalidOperationException) { return false; }
        ReadOnlySpan<char> key = buffer[..length].Trim();
        return key.Equals("tel", StringComparison.OrdinalIgnoreCase) || key.Equals("telefon", StringComparison.OrdinalIgnoreCase)
            || key.Equals("nr telefonu", StringComparison.OrdinalIgnoreCase) || key.Equals("numer telefonu", StringComparison.OrdinalIgnoreCase)
            || key.Equals("gsm", StringComparison.OrdinalIgnoreCase) || key.Equals("fax", StringComparison.OrdinalIgnoreCase)
            || key.Equals("faks", StringComparison.OrdinalIgnoreCase) || key.Equals("mobile", StringComparison.OrdinalIgnoreCase)
            || key.Equals("phone", StringComparison.OrdinalIgnoreCase) || key.Equals("telephone", StringComparison.OrdinalIgnoreCase)
            || key.Equals("phoneNumber", StringComparison.OrdinalIgnoreCase) || key.Equals("phone_number", StringComparison.OrdinalIgnoreCase)
            || key.Equals("phones", StringComparison.OrdinalIgnoreCase) || key.Equals("telefony", StringComparison.OrdinalIgnoreCase)
            || key.Equals("phoneNumbers", StringComparison.OrdinalIgnoreCase) || key.Equals("phone_numbers", StringComparison.OrdinalIgnoreCase);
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
            var encoded = EncodeLiteral(changed, text.AsSpan(start, end - start), nested);
            (result ??= new StringBuilder(text.Length)).Append(text, copied, start - copied)
                .Append(encoded);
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
