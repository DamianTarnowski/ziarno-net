using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Ziarno.Providers;

/// <summary>
/// The request fields that the application adds with <c>ChatOptions.RawRepresentationFactory</c>. The same file is linked into the provider packages.
/// </summary>
internal static class RawRequest
{
    /// <summary>
    /// The raw object of the application, or null. <c>model</c> and <c>stream</c> are refused, also with null or the same value: data residency,
    /// prices and the way the answer is read follow the configuration. Case does not matter, because some servers ignore it in field names.
    /// </summary>
    public static JsonObject? Read(ChatOptions? options, IChatClient? client, string provider, string model)
    {
        if (client is null || options?.RawRepresentationFactory?.Invoke(client) is not JsonObject raw)
        {
            return null;
        }

        foreach (var (key, _) in raw)
        {
            if (key.Equals("model", StringComparison.OrdinalIgnoreCase))
            {
                throw Refused(key, "add that model to the configuration and use it in the task or by its alias", provider, model);
            }

            if (key.Equals("stream", StringComparison.OrdinalIgnoreCase))
            {
                throw Refused(key, "call GetStreamingResponseAsync for a stream or GetResponseAsync for a whole response", provider, model);
            }
        }

        return raw;
    }

    internal static LlmException Refused(string field, string instead, string? provider, string? model) => new(
        LlmErrorKind.InvalidRequest,
        $"{provider} ({model}): RawRepresentationFactory may not set '{field}'; the model and streaming are chosen by the configuration and the call. Instead, {instead}.",
        provider,
        model);
}
