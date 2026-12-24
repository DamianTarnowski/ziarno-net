using System.Text;
using System.Text.Json;
using Ziarno.Evidence;

namespace Ziarno.Assistant;

internal static class AssistantValues
{
    private const int MaxDepth = 16;

    internal static string Text(string value, string parameter, int maxChars, bool allowLayout = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameter);
        if (value.Length > maxChars) throw new ArgumentException("The text exceeds the character limit.", parameter);
        CheckText(value, parameter, allowLayout);
        return value;
    }

    private static void CheckText(string value, string parameter, bool allowLayout)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsControl(c) && !(allowLayout && (c is '\r' or '\n' or '\t')))
                throw new ArgumentException("The text contains a disallowed control character.", parameter);
            if (!char.IsSurrogate(c)) continue;
            if (!char.IsHighSurrogate(c) || i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                throw new ArgumentException("The text contains an invalid UTF-16 pair.", parameter);
            i++;
        }
    }

    internal static JsonElement CopyData(JsonElement data, string parameter, int maxBytes)
    {
        if (data.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("The context data must be a JSON object.", parameter);
        var raw = data.GetRawText();
        if (raw.Length > maxBytes || Encoding.UTF8.GetByteCount(raw) > maxBytes)
            throw new ArgumentException("The context data exceeds the UTF-8 byte limit.", parameter);
        try { CheckData(data, 0, parameter); }
        catch (InvalidOperationException ex)
        {
            throw new ArgumentException("The context data contains invalid JSON text.", parameter, ex);
        }
        return data.Clone();
    }

    private static void CheckData(JsonElement data, int depth, string parameter)
    {
        if (depth > MaxDepth) throw new ArgumentException("The context data exceeds the JSON depth limit.", parameter);
        switch (data.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in data.EnumerateObject())
                {
                    CheckText(property.Name, parameter, allowLayout: true);
                    if (!names.Add(property.Name)) throw new ArgumentException("The context data contains a repeated JSON field name.", parameter);
                    CheckData(property.Value, depth + 1, parameter);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in data.EnumerateArray()) CheckData(item, depth + 1, parameter);
                break;
            case JsonValueKind.String:
                CheckText(data.GetString()!, parameter, allowLayout: true);
                break;
        }
    }

    internal static IReadOnlyList<AiSourceVersion> CopySources(IReadOnlyList<AiSourceVersion> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count > AssistantContextSnapshot.MaxSources)
            throw new ArgumentException("The assistant snapshot contains too many source versions.", nameof(sources));
        var seen = new HashSet<(string Id, string Version)>();
        var copy = new AiSourceVersion[sources.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            var source = sources[i] ?? throw new ArgumentException("The source list contains null.", nameof(sources));
            Text(source.Id, nameof(sources), 128);
            Text(source.Version, nameof(sources), 100);
            if (!seen.Add((source.Id, source.Version)))
                throw new ArgumentException("The source list contains a repeated ID and version pair.", nameof(sources));
            copy[i] = new AiSourceVersion(source.Id, source.Version);
        }
        Array.Sort(copy, static (left, right) =>
        {
            var id = StringComparer.Ordinal.Compare(left.Id, right.Id);
            return id != 0 ? id : StringComparer.Ordinal.Compare(left.Version, right.Version);
        });
        return Array.AsReadOnly(copy);
    }
}
