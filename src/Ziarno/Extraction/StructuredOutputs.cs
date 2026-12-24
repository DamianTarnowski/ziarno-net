using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Ziarno.Extraction;

/// <summary>Shared by structured extraction and generation: checking JSON metadata before the call, and truncation by the limit.</summary>
internal static class StructuredOutputs
{
    /// <summary>
    /// Result type metadata in the JSON options; without it the schema cannot be built and the response cannot be read. Checked before
    /// a paid model call, with a message saying what to set (instead of a System.Text.Json resolver exception from deep inside MEAI).
    /// </summary>
    public static void EnsureTypeInfo<T>(JsonSerializerOptions options, string method)
    {
        try
        {
            _ = options.GetTypeInfo(typeof(T));
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            var name = typeof(T).Name;
            var cause = options.TypeInfoResolver is null
                ? "the supplied JsonSerializerOptions have no TypeInfoResolver"
                : $"the TypeInfoResolver of the supplied JsonSerializerOptions ({options.TypeInfoResolver.GetType().Name}) does not know type {name}";
            throw new ArgumentException(
                $"{method}<{name}>: {cause}, so the schema cannot be built and the response cannot be read. Pass options from a source generator "
                + $"context that has [JsonSerializable(typeof({name}))] (for example MyJsonContext.Default.Options), or "
                + $"JsonSerializerOptions with a TypeInfoResolver that knows {name} (in Native AOT only a generator context). The model was not called.",
                "serializerOptions", ex);
        }
    }

    /// <summary>
    /// Required fields of the schema root when the response has <b>none</b> of them: this is a different object than requested (with a format
    /// enforced by instruction, a model may return the schema itself), which deserialization accepts with empty fields. Missing only some
    /// of the fields is not an error here (they get default values and the application validator judges them). Null when the object has some
    /// required field or this cannot be determined (the schema root is not an object, the text is not JSON, also inside a ```json code block).
    /// </summary>
    public static string? MissingRequired<T>(ChatResponse response, JsonSerializerOptions options, Tools.StructuredUnionOutput? unions)
    {
        var text = response.Text?.Trim();
        if (text is not null && text.StartsWith("```", StringComparison.Ordinal) && text.IndexOf('\n') is > 0 and var firstLine
            && text.LastIndexOf("```", StringComparison.Ordinal) is var fence && fence > firstLine)
        {
            text = text[(firstLine + 1)..fence].Trim();
        }

        if (string.IsNullOrEmpty(text) || text[0] != '{')
        {
            return null;
        }

        try
        {
            var schema = unions?.Format.Schema ?? ChatResponseFormat.ForJsonSchema<T>(options).Schema;
            if (schema is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("required", out var required)
                || required.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var names = new HashSet<string>(document.RootElement.EnumerateObject().Select(p => p.Name),
                options.PropertyNameCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var requiredNames = required.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString()!).ToList();
            return requiredNames.Count > 0 && !requiredNames.Any(names.Contains) ? string.Join(", ", requiredNames) : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The response was truncated by the output token limit.</summary>
    public static bool IsTruncated(ChatResponse response) => response.FinishReason == ChatFinishReason.Length;

    /// <summary>Output limit of the call: from chat options, or otherwise from the task route (the model that answered, or the primary one).</summary>
    public static int? OutputLimit(IZiarno ai, string task, ChatOptions? options, string? modelAlias)
    {
        if (options?.MaxOutputTokens is { } explicitLimit)
        {
            return explicitLimit;
        }

        try
        {
            if (!ai.TryRoute(task, out var route))
            {
                return null;
            }

            var model = (modelAlias is null
                ? null
                : route.Candidates.FirstOrDefault(c => string.Equals(c.ModelAlias, modelAlias, StringComparison.OrdinalIgnoreCase)))
                ?? route.Candidates.FirstOrDefault();
            return model?.MaxOutputTokens;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Truncation message: the limit, output and reasoning tokens, and whether there was any text.</summary>
    public static string TruncatedMessage(ChatResponse response, int? limit)
    {
        var usage = response.Usage;
        var text = string.IsNullOrWhiteSpace(response.Text)
            ? "no response text"
            : $"{response.Text.Length.ToString(CultureInfo.InvariantCulture)} characters of the beginning of the JSON";
        var details = string.Join(", ", new[]
        {
            limit is { } l ? $"limit {l.ToString(CultureInfo.InvariantCulture)}" : null,
            usage?.OutputTokenCount is { } o ? $"output {o.ToString(CultureInfo.InvariantCulture)} tokens" : null,
            usage?.ReasoningTokenCount is { } r ? $"including reasoning {r.ToString(CultureInfo.InvariantCulture)}" : null,
            text,
        }.OfType<string>());
        return $"the response was truncated by the output token limit ({details}); raise MaxOutputTokens, because a retry with the same limit does not help";
    }
}
