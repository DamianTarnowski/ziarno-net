using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ziarno.Providers;

namespace Ziarno.Tools;

/// <summary>
/// Shortens a tool result that is too long item by item. In JSON, items of the largest list are dropped from the end, and the field
/// <c>omitted_items</c> (Polish texts: <c>pominieto_pozycji</c>) says how many. The first item that does not fit stays with shortened texts when
/// a meaningful part of them fits. Long texts outside the list are shortened before items are dropped: to half of the limit, or to the space that the whole list leaves.
/// The <c>&lt;/tool_data&gt;</c> tag always stays, also behind a guard warning ("WARNING: ..."). The result is valid JSON and fits the limit together with the tags.
/// </summary>
internal static class ToolResultShortener
{
    private const string EnglishOmittedName = "omitted_items";
    private const string PolishOmittedName = "pominieto_pozycji";
    private const string OpenTag = "<" + UntrustedData.ToolDataTag;
    private const string Footer = "\n</" + UntrustedData.ToolDataTag + ">";

    // Shorter cut texts tell the model nothing; the beginning of the result, cut like plain text, is better then.
    private const int MinTextChars = 16;

    // In the last, shortened item, shorter texts (document name, identifier) stay whole: a cut identifier is misleading.
    private const int MinItemTextChars = 120;

    // The warning that Toolbox puts before the tag after a detected attack or a guard failure. A stored result can be in the other language.
    private const string EnglishWarningStart = "WARNING: ";
    private const string PolishWarningStart = "UWAGA: ";

    // Zero or a larger number was not written by an earlier shortening: it is a field of the tool.
    private const long MaxOmitted = 1_000_000_000_000;

    /// <summary>Whether one data block holds all text after an optional guard warning.</summary>
    internal static bool IsMarked(string text)
    {
        var warning = text.StartsWith(EnglishWarningStart, StringComparison.Ordinal) || text.StartsWith(PolishWarningStart, StringComparison.Ordinal)
            ? text.IndexOf('\n', StringComparison.Ordinal) + 1 : 0;
        var header = text.IndexOf('\n', warning) + 1;
        if (header == 0 || header > text.Length - Footer.Length
            || !text.AsSpan(warning).StartsWith(OpenTag, StringComparison.Ordinal) || !text.EndsWith(Footer, StringComparison.Ordinal))
        {
            return false;
        }

        var inner = text[header..^Footer.Length];
        return inner == UntrustedData.Neutralize(inner);
    }

    public static string OmittedName => ZiarnoTexts.Polish ? PolishOmittedName : EnglishOmittedName;

    public static string Suffix => ZiarnoTexts.Polish ? " …(ucięte)" : " …(truncated)";

    /// <summary>The shortened result, or <see langword="null"/> for plain text without tags (the caller cuts it).</summary>
    public static string? TryShorten(string text, int maxChars)
    {
        var warning = text.StartsWith(EnglishWarningStart, StringComparison.Ordinal) || text.StartsWith(PolishWarningStart, StringComparison.Ordinal)
            ? text.IndexOf('\n', StringComparison.Ordinal) + 1
            : 0;
        if (!text.AsSpan(warning).StartsWith(OpenTag, StringComparison.Ordinal) || !text.EndsWith(Footer, StringComparison.Ordinal))
        {
            return ShortenJson(text, maxChars);
        }

        var headerLength = text.IndexOf('\n', warning) + 1;
        var budget = maxChars - headerLength - Footer.Length;
        if (budget <= Suffix.Length || headerLength > text.Length - Footer.Length)
        {
            // No room for the content (a very long source name): just a closed tag instead of an open one.
            var empty = OpenTag + ">\n" + Suffix.TrimStart() + Footer;
            return warning + empty.Length <= maxChars ? string.Concat(text.AsSpan(0, warning), empty) : empty.Length <= maxChars ? empty : null;
        }

        var inner = text[headerLength..^Footer.Length];
        return string.Concat(text.AsSpan(0, headerLength), ShortenJson(inner, budget) ?? Cut(inner, budget - Suffix.Length) + Suffix, Footer);
    }

    private static string? ShortenJson(string json, int maxChars)
    {
        var start = json.AsSpan().TrimStart();
        if (maxChars <= 0 || start.IsEmpty || start[0] is not ('{' or '['))
        {
            return null;
        }

        try
        {
            var original = json;
            if (!TryTakeOmitted(ref json, out var omittedBefore))
            {
                return ShortenTexts(original, maxChars);
            }

            var bytes = Encoding.UTF8.GetBytes(json);
            if (FindLargestList(bytes, out var rootEnd) is not { } list)
            {
                return ShortenTexts(original, maxChars);
            }

            // All items separately: without the note this can be shorter than the list without its last item.
            var all = Build(bytes, list, rootEnd, list.Items.Count, omittedBefore);
            if (all.Length <= maxChars)
            {
                return all;
            }

            // Long texts next to the list give way first, so that they do not push out items.
            if (ShortenOutside(json, bytes, list, rootEnd, maxChars, omittedBefore) is { } lighter)
            {
                bytes = Encoding.UTF8.GetBytes(lighter.Json);
                rootEnd = bytes.Length;
                list = list.MoveTo(Encoding.UTF8.GetByteCount(lighter.Json.AsSpan(0, lighter.ListStart)));
                all = Build(bytes, list, rootEnd, list.Items.Count, omittedBefore);
                if (all.Length <= maxChars)
                {
                    return all;
                }
            }

            // The largest number of items from the beginning that fits the limit.
            int low = 0, high = list.Items.Count - 1;
            while (low < high)
            {
                var middle = (low + high + 1) / 2;
                if (Build(bytes, list, rootEnd, middle, omittedBefore).Length <= maxChars)
                {
                    low = middle;
                }
                else
                {
                    high = middle - 1;
                }
            }

            // The next item with shortened texts, if enough room is left for it.
            var room = maxChars - Build(bytes, list, rootEnd, low + 1, omittedBefore, "").Length;
            if (room > 0 && ShortenItem(Encoding.UTF8.GetString(bytes, list.Items[low].Start, list.Items[low].End - list.Items[low].Start), room) is { } item)
            {
                return Build(bytes, list, rootEnd, low + 1, omittedBefore, item);
            }

            if (low > 0)
            {
                return Build(bytes, list, rootEnd, low, omittedBefore);
            }

            // What stands outside the list is too large: dropping items does not help, so the list stays whole.
            return (room <= 0 ? ShortenTexts(original, maxChars) : null) ?? ShortenTexts(Build(bytes, list, rootEnd, 1, omittedBefore), maxChars);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;   // not JSON, or repeated field names: plain text
        }
    }

    /// <summary>
    /// The result with shortened texts outside the list: they take at most half of the limit, or as much as the whole list leaves. Null when
    /// they already fit in that or cannot be shortened.
    /// </summary>
    private static (string Json, int ListStart)? ShortenOutside(string json, byte[] bytes, JsonList list, int rootEnd, int maxChars, long omittedBefore)
    {
        if (list.End == rootEnd)
        {
            return null;
        }

        var marker = "list";
        while (json.Contains(marker, StringComparison.Ordinal))
        {
            marker += "_";
        }

        if (marker.Length > MinTextChars)
        {
            return null;   // the marker itself would be cut
        }

        marker = $"\"{marker}\"";
        var items = Encoding.UTF8.GetString(bytes, list.Start, list.End - list.Start);
        var outside = Encoding.UTF8.GetString(bytes, 0, list.Start) + marker + Encoding.UTF8.GetString(bytes, list.End, rootEnd - list.End);
        var note = omittedBefore == 0 ? 0 : $",\"{OmittedName}\":{omittedBefore}".Length;
        var target = Math.Max(maxChars / 2, maxChars - items.Length - note);
        if (outside.Length - marker.Length <= target || ShortenTexts(outside, target + marker.Length) is not { } shortened)
        {
            return null;
        }

        var at = shortened.IndexOf(marker, StringComparison.Ordinal);
        return at >= 0 && at == shortened.LastIndexOf(marker, StringComparison.Ordinal)
            ? (string.Concat(shortened.AsSpan(0, at), items, shortened.AsSpan(at + marker.Length)), at)
            : null;
    }

    private static string? ShortenItem(string item, int maxChars) =>
        ShortenTexts("[" + item + "]", maxChars + 2, MinItemTextChars) is { } shortened ? shortened[1..^1] : null;

    /// <summary>
    /// JSON with the first <paramref name="count"/> items of the list, copied from the original without changing the notation;
    /// <paramref name="last"/> replaces the last of them.
    /// </summary>
    private static string Build(byte[] bytes, JsonList list, int rootEnd, int count, long omittedBefore, string? last = null)
    {
        var omitted = (list.Items.Count - count + omittedBefore).ToString(CultureInfo.InvariantCulture);
        var head = last is null ? Encoding.UTF8.GetString(bytes, 0, list.Items[count - 1].End) : Encoding.UTF8.GetString(bytes, 0, list.Items[count - 1].Start) + last;
        if (list.End == rootEnd)
        {
            return omitted == "0" ? head + "]" : $"{head},{{\"{OmittedName}\":{omitted}}}]";
        }

        // From the closing bracket of the list to the last field of the root, without the bracket of the root.
        var rest = Encoding.UTF8.GetString(bytes, list.End - 1, rootEnd - list.End).TrimEnd();
        return omitted == "0" ? head + rest + "}" : $"{head}{rest},\"{OmittedName}\":{omitted}}}";
    }

    /// <summary>The largest non-empty list reached through objects only (a list inside an item of another list is dropped with that item).</summary>
    private static JsonList? FindLargestList(byte[] bytes, out int rootEnd)
    {
        var reader = new Utf8JsonReader(bytes);
        var open = new Stack<JsonList>();
        JsonList? largest = null;
        rootEnd = 0;
        while (reader.Read())
        {
            var start = (int)reader.TokenStartIndex;
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    continue;
                case JsonTokenType.StartObject or JsonTokenType.StartArray:
                    open.Push(new JsonList(start, reader.TokenType == JsonTokenType.StartArray,
                        !open.TryPeek(out var parent) || (parent.Reachable && !parent.IsArray)));
                    continue;
                case JsonTokenType.EndObject or JsonTokenType.EndArray:
                    var closed = open.Pop();
                    closed.End = (int)reader.BytesConsumed;
                    start = closed.Start;
                    if (closed is { IsArray: true, Reachable: true, Items.Count: > 0 } && (largest is null || closed.End - closed.Start > largest.End - largest.Start))
                    {
                        largest = closed;
                    }

                    break;
            }

            rootEnd = (int)reader.BytesConsumed;
            if (open.TryPeek(out var container) && container is { IsArray: true, Reachable: true })
            {
                container.Items.Add((start, rootEnd));
            }
        }

        return largest;
    }

    /// <summary>
    /// Shortens the longest texts to a common length, the largest at which the whole fits the limit. Null also when this part cannot be
    /// rewritten (half a surrogate pair \ud83d, repeated field names); the caller decides about the rest of the result.
    /// </summary>
    private static string? ShortenTexts(string json, int maxChars, int minTextChars = MinTextChars)
    {
        try
        {
            return ShortenTextsCore(json, maxChars, minTextChars);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? ShortenTextsCore(string json, int maxChars, int minTextChars)
    {
        var root = JsonNode.Parse(json)!;
        var texts = new List<(JsonNode Parent, string? Name, int Index, string Value, int JsonLength)>();
        Collect(root, texts);
        string? best = null;
        int low = minTextChars, high = maxChars;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            foreach (var (parent, name, index, value, jsonLength) in texts)
            {
                // A text slightly longer than the limit stays when the suffix would make it no shorter. The JSON notation counts: a new line takes two characters.
                var cut = value.Length <= middle ? value : Cut(value, middle) + Suffix;
                var shortened = JsonValue.Create(value.Length > middle + Suffix.Length || JsonLength(cut) < jsonLength ? cut : value);
                if (name is null)
                {
                    parent.AsArray()[index] = shortened;
                }
                else
                {
                    parent.AsObject()[name] = shortened;
                }
            }

            var candidate = ZiarnoJson.ToReadableJson(root);
            if (candidate.Length <= maxChars)
            {
                best = candidate;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return best;
    }

    private static int JsonLength(string text) => ZiarnoJson.ToReadableJson(JsonValue.Create(text)).Length;

    private static void Collect(JsonNode node, List<(JsonNode Parent, string? Name, int Index, string Value, int JsonLength)> texts)
    {
        if (node is JsonObject fields)
        {
            foreach (var (name, value) in fields)
            {
                Add(value, name, 0);
            }
        }
        else if (node is JsonArray items)
        {
            for (var i = 0; i < items.Count; i++)
            {
                Add(items[i], null, i);
            }
        }

        void Add(JsonNode? child, string? name, int index)
        {
            if (child is JsonValue value && value.GetValueKind() == JsonValueKind.String)
            {
                var text = value.GetValue<string>();
                texts.Add((node, name, index, text, JsonLength(text)));
            }
            else if (child is JsonObject or JsonArray)
            {
                Collect(child, texts);
            }
        }
    }

    /// <summary>
    /// Removes the note of an earlier shortening, so that the total is right after a second one (the agent, then the summary), also when the
    /// text language changed in between. False: a field with this name belongs to the tool (it is not a number of items), so a second one must not be added.
    /// </summary>
    private static bool TryTakeOmitted(ref string json, out long omitted)
    {
        var added = TryTakeOmitted(ref json, OmittedName, out omitted);

        // A foreign field with the name from the other language does not collide with the note.
        TryTakeOmitted(ref json, ZiarnoTexts.Polish ? EnglishOmittedName : PolishOmittedName, out var other);
        omitted += other;
        return added;
    }

    private static bool TryTakeOmitted(ref string json, string omittedName, out long omitted)
    {
        omitted = 0;
        if (!json.Contains($"\"{omittedName}\"", StringComparison.Ordinal))
        {
            return true;
        }

        var root = JsonNode.Parse(json);
        var holder = root is JsonArray { Count: > 1 } items && items[^1] is JsonObject { Count: 1 } last ? last : root as JsonObject;
        if (holder is null || !holder.TryGetPropertyValue(omittedName, out var note))
        {
            return true;
        }

        if (note is not JsonValue number || !number.TryGetValue(out omitted) || omitted is <= 0 or > MaxOmitted)
        {
            omitted = 0;
            return holder != root;
        }

        if (holder == root)
        {
            holder.Remove(omittedName);
        }
        else
        {
            root!.AsArray().RemoveAt(root.AsArray().Count - 1);
        }

        json = ZiarnoJson.ToReadableJson(root!);
        return true;
    }

    /// <summary>The beginning of the text without splitting a UTF-16 surrogate pair.</summary>
    private static string Cut(string text, int length) =>
        length >= text.Length ? text : text[..(length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    private sealed class JsonList(int start, bool isArray, bool reachable)
    {
        public int Start { get; } = start;

        public int End { get; set; }

        public bool IsArray { get; } = isArray;

        public bool Reachable { get; } = reachable;

        public List<(int Start, int End)> Items { get; private init; } = [];

        /// <summary>The same list, copied unchanged to another position.</summary>
        public JsonList MoveTo(int start)
        {
            var shift = start - Start;
            return new JsonList(start, IsArray, Reachable) { End = End + shift, Items = [.. Items.Select(i => (i.Start + shift, i.End + shift))] };
        }
    }
}
