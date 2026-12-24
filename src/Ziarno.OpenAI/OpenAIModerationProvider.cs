using System.Text.Json;
using System.Text.Json.Nodes;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// OpenAI moderation classifier: <c>POST /v1/moderations</c> with <c>omni-moderation-latest</c> (free of charge), several texts in one
/// request (<c>input</c> as an array). The response contains <c>results[]</c> with <c>flagged</c>, <c>categories</c> (flags based on
/// OpenAI thresholds) and <c>category_scores</c> (0–1), in the order of the texts (as of November 2026). Azure OpenAI does not have
/// this endpoint (moderation in Azure is the separate Content Safety service).
/// </summary>
internal sealed class OpenAIModerationProvider(OpenAISettings settings, IHttpClientFactory httpClientFactory) : IModerationProvider
{
    /// <summary>Timeout of one moderation request; the classifier answers in a fraction of a second, so waiting longer does not help.</summary>
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    public async Task<ModerationModelResponse> ModerateAsync(string modelId, IReadOnlyList<string> inputs, CancellationToken cancellationToken)
    {
        var input = new JsonArray();
        foreach (var text in inputs)
        {
            input.AddNode(JsonValue.Create(text));
        }

        var body = new JsonObject { ["model"] = modelId, ["input"] = input };
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var request = await settings.CreateRequestAsync("moderations", body.ToJsonString(), stream: false, cancellationToken).ConfigureAwait(false);
        using var response = await ProviderHttp.SendAsync(http, request, RequestTimeout, settings.ProviderName, modelId, cancellationToken).ConfigureAwait(false);
        string payload;
        try
        {
            payload = await ProviderHttp.ReadStringAsync(response, RequestTimeout, settings.ProviderName, modelId, cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException) when (!response.IsSuccessStatusCode)
        {
            payload = "";
        }

        if (!response.IsSuccessStatusCode)
        {
            throw OpenAIErrors.FromHttp((int)response.StatusCode, response.Headers, payload, settings.ProviderName, modelId);
        }

        try
        {
            return Parse(payload);
        }
        catch (JsonException ex)
        {
            throw ProviderHttp.InvalidJson("the moderation response", payload.Length, ex, settings.ProviderName, modelId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            throw new LlmException(
                LlmErrorKind.ServerError, $"{settings.ProviderName} ({modelId}): unexpected moderation response ({ex.Message}).",
                settings.ProviderName, modelId, innerException: ex);
        }
    }

    internal static ModerationModelResponse Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException("missing results array");
        }

        var list = new List<ModerationModelResult>();
        foreach (var result in results.EnumerateArray())
        {
            var scores = new Dictionary<string, double>(StringComparer.Ordinal);
            if (result.TryGetProperty("category_scores", out var categoryScores) && categoryScores.ValueKind == JsonValueKind.Object)
            {
                foreach (var score in categoryScores.EnumerateObject())
                {
                    if (score.Value.ValueKind == JsonValueKind.Number)
                    {
                        scores[score.Name] = score.Value.GetDouble();
                    }
                }
            }

            var flagged = new List<string>();
            if (result.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Object)
            {
                foreach (var category in categories.EnumerateObject())
                {
                    if (category.Value.ValueKind == JsonValueKind.True)
                    {
                        flagged.Add(category.Name);
                    }
                }
            }

            list.Add(new ModerationModelResult(
                result.TryGetProperty("flagged", out var f) && f.ValueKind == JsonValueKind.True, scores, flagged));
        }

        return new ModerationModelResponse(ResponsesParser.String(root, "model"), list);
    }
}
