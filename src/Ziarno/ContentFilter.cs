using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno;

/// <summary>Which side of the call the provider's content filter evaluated.</summary>
public enum ContentFilterSource
{
    /// <summary>Not specified by the provider (for example Gemini in the candidate's <c>safetyRatings</c>, which always refer to the response).</summary>
    Unknown,

    /// <summary>Input: the request was blocked before the model answered (Azure <c>source_type: prompt</c>, Gemini <c>promptFeedback</c>).</summary>
    Prompt,

    /// <summary>Model response (Azure <c>source_type: completion</c>, Gemini candidate <c>safetyRatings</c>).</summary>
    Completion,
}

/// <summary>
/// One category of the provider's content filter. <see cref="Name"/> is the name shared across providers: <c>hate</c>, <c>sexual</c>,
/// <c>violence</c>, <c>self_harm</c>, <c>jailbreak</c>, <c>harassment</c>, <c>dangerous</c>…; <see cref="ProviderName"/> is the
/// provider's own name (<c>self_harm</c>, <c>HARM_CATEGORY_HARASSMENT</c>). Levels are lowercase without provider prefixes
/// (<c>safe</c>, <c>negligible</c>, <c>low</c>, <c>medium</c>, <c>high</c>).
/// </summary>
public sealed record ContentFilterCategory(string Name, string ProviderName)
{
    public ContentFilterSource Source { get; init; }

    /// <summary>Whether this category blocked the content (Azure <c>filtered</c>, Gemini <c>blocked</c>).</summary>
    public bool Filtered { get; init; }

    /// <summary>Detection without a level (Azure <c>jailbreak</c>, protected material: <c>detected</c>); null when the provider did not report it.</summary>
    public bool? Detected { get; init; }

    /// <summary>Severity level (Azure <c>severity</c>, Gemini <c>severity</c> without <c>HARM_SEVERITY_</c>).</summary>
    public string? Severity { get; init; }

    /// <summary>Severity score 0–1 (Gemini <c>severityScore</c>); Azure does not report it.</summary>
    public double? SeverityScore { get; init; }

    /// <summary>Probability as a level (Gemini <c>probability</c>); Azure does not report it.</summary>
    public string? Probability { get; init; }

    /// <summary>Probability 0–1 (Gemini <c>probabilityScore</c>).</summary>
    public double? ProbabilityScore { get; init; }
}

/// <summary>
/// Details of the provider's content filter: categories with levels, and which of them blocked the content. Available on an error
/// (<see cref="LlmException.ContentFilter"/>, when the provider rejected the request: Azure HTTP 400 <c>content_filter</c>, Gemini
/// <c>promptFeedback.blockReason</c>) or on a response with <see cref="ChatFinishReason.ContentFilter"/> (Azure streaming: a ready-made
/// refusal and <c>content_filters</c>; Gemini: a <c>SAFETY</c> candidate with <c>safetyRatings</c>): <see cref="From(ChatResponse)"/>.
/// An application can base decisions on them (for example, <c>self_harm</c> may be a signal to offer care rather than a reason to hide content).
/// </summary>
public sealed record ContentFilterDetails(IReadOnlyList<ContentFilterCategory> Categories)
{
    /// <summary>Block reason given by the provider (Gemini <c>blockReason</c> or <c>finishReason</c>: <c>SAFETY</c>, <c>PROHIBITED_CONTENT</c>…).</summary>
    public string? BlockReason { get; init; }

    /// <summary>
    /// Explanation of the block given by the provider (Anthropic <c>stop_details.explanation</c> on a refusal); null when the provider gave
    /// none. Provider text for logs and messages; it is not always present.
    /// </summary>
    public string? Explanation { get; init; }

    /// <summary>Categories that blocked the content.</summary>
    public IReadOnlyList<ContentFilterCategory> Filtered => [.. Categories.Where(c => c.Filtered)];

    /// <summary>Whether the category (shared name or provider name) blocked the content.</summary>
    public bool IsFiltered(string name) => Categories.Any(c => c.Filtered && Matches(c, name));

    /// <summary>
    /// Finds a category by shared name or provider name. With several entries (input and response), the one that blocked the content comes
    /// first, then the first match.
    /// </summary>
    public ContentFilterCategory? Find(string name) =>
        Categories.FirstOrDefault(c => c.Filtered && Matches(c, name)) ?? Categories.FirstOrDefault(c => Matches(c, name));

    private static bool Matches(ContentFilterCategory category, string name) =>
        string.Equals(category.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(category.ProviderName, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Details from a response (from the assistant message, where the provider stores them under <see cref="ZiarnoKeys.ContentFilter"/>;
    /// the same record is present after assembling a stream with <c>ToChatResponse()</c>); null when the provider reported none.
    /// </summary>
    public static ContentFilterDetails? From(ChatResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (FromProperties(response.AdditionalProperties) is { } own)
        {
            return own;
        }

        for (var i = response.Messages.Count - 1; i >= 0; i--)
        {
            if (From(response.Messages[i]) is { } details)
            {
                return details;
            }
        }

        return null;
    }

    /// <summary>Details from a message (for example one read from history); null when there are none.</summary>
    public static ContentFilterDetails? From(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return FromProperties(message.AdditionalProperties);
    }

    // After history serialization the value comes back as a JsonElement holding text, not as a string.
    private static ContentFilterDetails? FromProperties(AdditionalPropertiesDictionary? properties) =>
        properties?.TryGetValue(ZiarnoKeys.ContentFilter, out var value) != true ? null
        : value switch
        {
            string json => FromJson(json),
            JsonElement { ValueKind: JsonValueKind.String } element => FromJson(element.GetString()),
            _ => null,
        };

    /// <summary>
    /// Writes the details as JSON text (without reflection). This is how they are stored in the message's <c>AdditionalProperties</c>
    /// and survive history serialization.
    /// </summary>
    public string ToJson()
    {
        var categories = new JsonArray();
        foreach (var category in Categories)
        {
            var node = new JsonObject
            {
                ["name"] = category.Name,
                ["provider_name"] = category.ProviderName,
                ["source"] = category.Source.ToString().ToLowerInvariant(),
                ["filtered"] = category.Filtered,
            };
            if (category.Detected is { } detected)
            {
                node["detected"] = detected;
            }

            if (category.Severity is { } severity)
            {
                node["severity"] = severity;
            }

            if (category.SeverityScore is { } severityScore)
            {
                node["severity_score"] = severityScore;
            }

            if (category.Probability is { } probability)
            {
                node["probability"] = probability;
            }

            if (category.ProbabilityScore is { } probabilityScore)
            {
                node["probability_score"] = probabilityScore;
            }

            categories.AddNode(node);
        }

        var root = new JsonObject { ["categories"] = categories };
        if (BlockReason is { } reason)
        {
            root["block_reason"] = reason;
        }

        if (Explanation is { } explanation)
        {
            root["explanation"] = explanation;
        }

        return root.ToJsonString();
    }

    /// <summary>Reads the output of <see cref="ToJson"/>; returns null for any other text.</summary>
    public static ContentFilterDetails? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("categories", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var categories = new List<ContentFilterCategory>();
            foreach (var item in list.EnumerateArray())
            {
                if (Text(item, "name") is not { } name)
                {
                    continue;
                }

                categories.Add(new ContentFilterCategory(name, Text(item, "provider_name") ?? name)
                {
                    Source = Text(item, "source") switch
                    {
                        "prompt" => ContentFilterSource.Prompt,
                        "completion" => ContentFilterSource.Completion,
                        _ => ContentFilterSource.Unknown,
                    },
                    Filtered = Bool(item, "filtered") ?? false,
                    Detected = Bool(item, "detected"),
                    Severity = Text(item, "severity"),
                    SeverityScore = Number(item, "severity_score"),
                    Probability = Text(item, "probability"),
                    ProbabilityScore = Number(item, "probability_score"),
                });
            }

            return new ContentFilterDetails(categories) { BlockReason = Text(root, "block_reason"), Explanation = Text(root, "explanation") };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Azure OpenAI filter results (as recorded in November 2026): the <c>content_filters</c> array, in an HTTP 400 error
    /// (<c>error.content_filters</c>) and in a streamed response (<c>response.content_filters</c>), with <c>source_type</c>
    /// and <c>content_filter_results</c> (<c>{"hate":{"filtered":false,"severity":"low"},"jailbreak":{"detected":false,"filtered":false}}</c>).
    /// Null when there is no array or no category.
    /// </summary>
    public static ContentFilterDetails? FromAzure(JsonElement contentFilters)
    {
        if (contentFilters.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var categories = new List<ContentFilterCategory>();
        foreach (var filter in contentFilters.EnumerateArray())
        {
            if (filter.ValueKind != JsonValueKind.Object || !filter.TryGetProperty("content_filter_results", out var results)
                || results.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var source = Text(filter, "source_type") switch
            {
                "prompt" => ContentFilterSource.Prompt,
                "completion" => ContentFilterSource.Completion,
                _ => ContentFilterSource.Unknown,
            };
            foreach (var result in results.EnumerateObject())
            {
                if (result.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;   // for example a list of custom blocklists, which has no level
                }

                categories.Add(new ContentFilterCategory(result.Name, result.Name)
                {
                    Source = source,
                    Filtered = Bool(result.Value, "filtered") ?? false,
                    Detected = Bool(result.Value, "detected"),
                    Severity = Text(result.Value, "severity")?.ToLowerInvariant(),
                });
            }
        }

        return categories.Count == 0 ? null : new ContentFilterDetails(categories);
    }

    /// <summary>
    /// Gemini safety ratings (as recorded in November 2026 on <c>gemini-3.6-flash</c> in Vertex): <c>safetyRatings</c> of a candidate with
    /// <c>finishReason: SAFETY</c>, containing <c>category</c> (<c>HARM_CATEGORY_HARASSMENT</c>…), <c>probability</c>, <c>probabilityScore</c>,
    /// <c>severity</c>, <c>severityScore</c>, <c>blocked</c>. Google documents the same shape for <c>promptFeedback.safetyRatings</c>.
    /// </summary>
    public static ContentFilterDetails? FromGemini(JsonElement safetyRatings, ContentFilterSource source, string? blockReason)
    {
        var categories = new List<ContentFilterCategory>();
        if (safetyRatings.ValueKind == JsonValueKind.Array)
        {
            foreach (var rating in safetyRatings.EnumerateArray())
            {
                if (Text(rating, "category") is not { } providerName)
                {
                    continue;
                }

                categories.Add(new ContentFilterCategory(GeminiName(providerName), providerName)
                {
                    Source = source,
                    Filtered = Bool(rating, "blocked") ?? false,
                    Probability = Text(rating, "probability")?.ToLowerInvariant(),
                    ProbabilityScore = Number(rating, "probabilityScore"),
                    Severity = Text(rating, "severity") is { } severity
                        ? (severity.StartsWith("HARM_SEVERITY_", StringComparison.Ordinal) ? severity["HARM_SEVERITY_".Length..] : severity).ToLowerInvariant()
                        : null,
                    SeverityScore = Number(rating, "severityScore"),
                });
            }
        }

        return categories.Count == 0 && blockReason is null ? null : new ContentFilterDetails(categories) { BlockReason = blockReason };
    }

    /// <summary>Shared name of a Gemini category: <c>HARM_CATEGORY_HATE_SPEECH</c> → <c>hate</c>, <c>…_SEXUALLY_EXPLICIT</c> → <c>sexual</c>.</summary>
    internal static string GeminiName(string category)
    {
        var name = category.StartsWith("HARM_CATEGORY_", StringComparison.Ordinal) ? category["HARM_CATEGORY_".Length..] : category;
        return name switch
        {
            "HATE_SPEECH" => "hate",
            "SEXUALLY_EXPLICIT" => "sexual",
            "DANGEROUS_CONTENT" => "dangerous",
            _ => name.ToLowerInvariant(),
        };
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? Bool(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static double? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var number)
            ? number
            : null;

    /// <summary>
    /// Short description of the categories that blocked the content, for logs and error messages: "self_harm (medium)", "jailbreak".
    /// Without a blocking category, the provider's reason (for example "SAFETY").
    /// </summary>
    public string Describe()
    {
        var filtered = string.Join(", ", Filtered.Select(c => c.Severity is { } s && s != "safe" ? string.Create(CultureInfo.InvariantCulture, $"{c.Name} ({s})") : c.Name));
        return filtered.Length > 0 ? filtered : BlockReason ?? "";
    }
}
