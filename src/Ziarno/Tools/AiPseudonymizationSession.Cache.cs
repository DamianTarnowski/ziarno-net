using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ziarno.Providers;

namespace Ziarno.Tools;

public sealed partial class AiPseudonymizationSession
{
    internal ProtectedCacheInput CacheInput(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (_sync)
        {
            RequireCurrent();
            CheckProtected(text);
            var markers = Marker().Matches(text).Select(match => match.Value).Distinct(StringComparer.Ordinal).ToArray();
            var lookup = new Dictionary<string, int>(markers.Length, StringComparer.Ordinal);
            for (var index = 0; index < markers.Length; index++)
                lookup.Add(markers[index], index);
            var parts = SplitCacheText(text, lookup) ?? throw Refused("The text contains an unrecognized cache marker.");
            var bytes = new ArrayBufferWriter<byte>();
            using (var json = new Utf8JsonWriter(bytes))
            {
                json.WriteStartArray();
                for (var index = 0; index < parts.Slots.Length; index++)
                {
                    json.WriteStringValue(parts.Chunks[index]);
                    var slot = parts.Slots[index];
                    var provenance = _tokens[markers[slot]];
                    json.WriteNumberValue(slot);
                    json.WriteStringValue(provenance.Field);
                    json.WriteStringValue(provenance.Kind);
                    if (provenance.JsonScalar) json.WriteBooleanValue(true);
                }
                json.WriteStringValue(parts.Chunks[^1]);
                json.WriteEndArray();
            }
            return new(Convert.ToHexStringLower(SHA256.HashData(bytes.WrittenSpan)), markers, lookup);
        }
    }

    internal ProtectedCacheText? CacheText(string text, ProtectedCacheInput input)
    {
        lock (_sync)
        {
            RequireCurrent();
            try { CheckProtected(text); }
            catch (LlmException) { return null; }
            return SplitCacheText(text, input.Lookup);
        }
    }

    internal void ValidateCacheText(string text)
    {
        lock (_sync)
        {
            RequireCurrent();
            CheckProtected(text);
        }
    }

    internal void ValidateCacheWire(JsonElement data, ProtectedCacheInput input)
    {
        lock (_sync)
        {
            RequireCurrent();
            foreach (var text in Strings(data))
            {
                CheckProtected(text);
                if (SplitCacheText(text, input.Lookup) is null)
                    throw Refused("An argument contains a marker from outside the current text.");
            }
        }
    }

    internal (string Hash, IDisposable Scope) UseForCacheEmbedding(AiClassificationResult classification, string text)
    {
        lock (_sync)
        {
            RequireCurrent();
            CheckProtected(text);
            var proof = classification.ProofFor(text);
            return (proof.Sha256, AiDataClassScope.Use(classification.Class));
        }
    }

    private static ProtectedCacheText? SplitCacheText(string value, IReadOnlyDictionary<string, int> lookup)
    {
        var hits = Marker().Matches(value);
        var chunks = new string[hits.Count + 1];
        var slots = new int[hits.Count];
        var start = 0;
        for (var index = 0; index < hits.Count; index++)
        {
            var hit = hits[index];
            if (!lookup.TryGetValue(hit.Value, out var slot))
                return null;
            chunks[index] = value[start..hit.Index];
            slots[index] = slot;
            start = hit.Index + hit.Length;
        }
        chunks[^1] = value[start..];
        return chunks.Any(chunk => chunk.Contains("[[ZP", StringComparison.OrdinalIgnoreCase)) ? null : new(chunks, slots);
    }
}

internal sealed record ProtectedCacheInput(string Hash, string[] Markers, IReadOnlyDictionary<string, int> Lookup);

internal sealed record ProtectedCacheText(string[] Chunks, int[] Slots)
{
    internal long EstimatedBytes => Chunks.Sum(chunk => (long)chunk.Length * sizeof(char) + 32) + (long)Slots.Length * sizeof(int);

    internal string Bind(ProtectedCacheInput input)
    {
        var text = new StringBuilder();
        for (var index = 0; index < Slots.Length; index++)
            text.Append(Chunks[index]).Append(input.Markers[Slots[index]]);
        return text.Append(Chunks[^1]).ToString();
    }
}
