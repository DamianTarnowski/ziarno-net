using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>Original Claude blocks. The signature covers the content and must go back together with it, in the same order.</summary>
internal sealed class ChatCompletionsThinkingBlocks(string provider, string model)
{
    private readonly SortedDictionary<int, Block> _blocks = [];

    internal static string? Read(JsonElement message, string provider, string model)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("thinking_blocks", out var blocks)
            || blocks.ValueKind == JsonValueKind.Null) return null;
        if (blocks.ValueKind != JsonValueKind.Array) throw Invalid(provider, model);
        foreach (var block in blocks.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object || !UniqueFields(block) || !Complete(
                ChatCompletionsParser.String(block, "type"), ChatCompletionsParser.String(block, "thinking"),
                ChatCompletionsParser.String(block, "signature"), ChatCompletionsParser.String(block, "data")))
                throw Invalid(provider, model);
        }
        return blocks.GetArrayLength() > 0 ? blocks.GetRawText() : null;
    }

    internal void Append(JsonElement pieces)
    {
        if (pieces.ValueKind != JsonValueKind.Array) throw Invalid(provider, model);
        foreach (var piece in pieces.EnumerateArray())
        {
            if (piece.ValueKind != JsonValueKind.Object || !UniqueFields(piece) || !piece.TryGetProperty("index", out var position)
                || position.ValueKind != JsonValueKind.Number || !position.TryGetInt32(out var index) || index < 0)
                throw Invalid(provider, model);
            if (!_blocks.TryGetValue(index, out var block))
                _blocks.Add(index, block = new Block());
            var receivedSignature = block.Fragments.TryGetValue("signature", out var previousSignature) && previousSignature.Length != 0;
            foreach (var property in piece.EnumerateObject())
            {
                if (property.NameEquals("index") || property.Value.ValueKind == JsonValueKind.Null) continue;
                if (property.Name is "thinking" or "data" or "signature")
                {
                    if (property.Value.ValueKind != JsonValueKind.String) throw Invalid(provider, model);
                    var fragment = property.Value.GetString()!;
                    if (property.Name == "thinking" && fragment.Length > 0 && receivedSignature)
                        throw Invalid(provider, model);
                    if (!block.Fragments.TryGetValue(property.Name, out var builder))
                        block.Fragments.Add(property.Name, builder = new StringBuilder());
                    builder.Append(fragment);
                }
                else
                {
                    var value = JsonNode.Parse(property.Value.GetRawText());
                    if (block.Envelope[property.Name] is { } previous && !JsonNode.DeepEquals(previous, value))
                        throw Invalid(provider, model);
                    block.Envelope[property.Name] = value;
                }
            }
        }
    }

    internal string? Finish()
    {
        if (_blocks.Count == 0) return null;
        var result = new JsonArray();
        foreach (var block in _blocks.Values)
        {
            foreach (var field in block.Fragments)
                block.Envelope[field.Key] = field.Value.ToString();
            var envelope = block.Envelope;
            if (envelope["type"] is not JsonValue type || !type.TryGetValue<string>(out var kind)
                || !Complete(kind, (string?)envelope["thinking"], (string?)envelope["signature"], (string?)envelope["data"]))
                throw Invalid(provider, model);
            result.AddNode(envelope);
        }
        return result.ToJsonString();
    }

    private static bool Complete(string? kind, string? text, string? signature, string? data) =>
        kind == "thinking" && text is not null && !string.IsNullOrWhiteSpace(signature)
        || kind == "redacted_thinking" && !string.IsNullOrWhiteSpace(data);

    private static bool UniqueFields(JsonElement block)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return block.EnumerateObject().All(field => names.Add(field.Name));
    }

    private static LlmException Invalid(string provider, string model) => new(LlmErrorKind.Unavailable,
        $"{provider} ({model}): incomplete reasoning block in the response.", provider, model) { ChatRecovery = ChatRecoveryMode.Stop };

    private sealed class Block
    {
        internal JsonObject Envelope { get; } = new();
        internal Dictionary<string, StringBuilder> Fragments { get; } = new(StringComparer.Ordinal);
    }
}
