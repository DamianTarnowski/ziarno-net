using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Ziarno.Providers;

/// <summary>
/// The request fields that the application adds with <c>ChatOptions.RawRepresentationFactory</c>. The same file is linked into the provider packages.
/// </summary>
internal static class RawRequest
{
    /// <summary>
    /// The raw object of the application, or null. <c>model</c> and <c>stream</c> may not change the request in <paramref name="body"/>, because data
    /// residency, prices and the way the answer is read follow the configuration. Only a value equal to the one in the request passes: an
    /// application that builds the whole request itself always gives these fields. A name in another letter case is refused, because some servers
    /// read it as the same field. When <paramref name="body"/> has no <c>model</c> field (Gemini has the model and the mode in the address), both
    /// fields are always refused.
    /// </summary>
    public static JsonObject? Read(ChatOptions? options, IChatClient? client, string provider, string model, JsonObject body, bool stream)
    {
        if (client is null || options?.RawRepresentationFactory?.Invoke(client) is not JsonObject raw)
        {
            return null;
        }

        foreach (var (key, value) in raw)
        {
            if (key.Equals("model", StringComparison.OrdinalIgnoreCase))
            {
                if (key == "model" && body["model"] is { } used && JsonNode.DeepEquals(value, used))
                {
                    continue;
                }

                throw Refused(key, "add that model to the configuration and use it in the task or by its alias", provider, model);
            }

            if (key.Equals("stream", StringComparison.OrdinalIgnoreCase))
            {
                if (key == "stream" && body.ContainsKey("model") && value?.GetValueKind() == (stream ? JsonValueKind.True : JsonValueKind.False))
                {
                    continue;
                }

                throw Refused(key, "call GetStreamingResponseAsync for a stream or GetResponseAsync for a whole response", provider, model);
            }
        }

        return raw;
    }

    internal static LlmException Refused(string field, string instead, string? provider, string? model) => new(
        LlmErrorKind.InvalidRequest,
        $"{provider} ({model}): RawRepresentationFactory may not change '{field}'; the model and streaming are chosen by the configuration and the call. Instead, {instead}.",
        provider,
        model);
}
