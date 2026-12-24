using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Audit;
using Ziarno.Providers;
using Ziarno.Tools;

namespace Ziarno.Extraction;

/// <summary>A document whose ownership by a single subject the application has verified, together with its visible content.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed record UntrustedReadDocument(string SubjectId, string DocumentId, string VisibleText);

/// <summary>Extraction from external data sent in the user role. Accepts a closed response schema and excludes tools.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public static class UntrustedStructuredRead
{
    private const int MaxCharacters = 384_000;
    private const int MaxWireBytes = 4 * 1024 * 1024;
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "model", "messages", "input", "system", "instructions", "temperature", "top_p", "max_tokens", "max_completion_tokens",
        "max_output_tokens", "reasoning_effort", "output_config", "thinking", "reasoning", "response_format", "text", "stop", "stop_sequences",
    };

    private sealed record Boundary(string System, string User);
    internal static bool IsActive => AiAuditAmbient<Boundary>.Current is not null;

    /// <summary>
    /// The application determines the owner of every source before the call, also for files from public registries.
    /// Only the output limit and temperature are taken from the options. The application supplies the instructions and schema.
    /// </summary>
    public static async Task<JsonElement> ExtractUntrustedAsync(this IZiarno ai, string task, string subjectId,
        IReadOnlyList<UntrustedReadDocument> documents, string instructions, JsonElement schema,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ai);
        ArgumentException.ThrowIfNullOrWhiteSpace(task);
        ArgumentException.ThrowIfNullOrWhiteSpace(instructions);
        if (options?.Tools is { Count: > 0 } || options?.ToolMode is { } toolMode && toolMode != ChatToolMode.None)
            throw Refused("Extraction from untrusted content requires a call without tools.");
        if (options?.ConversationId is not null || options?.RawRepresentationFactory is not null
            || options?.AdditionalProperties is { Count: > 0 })
            throw Refused("Untrusted extraction requires a stateless request without additional provider parameters.");
        if (!ValidLabel(subjectId) || documents is not { Count: > 0 and <= 64 })
            throw Refused("One subject and at least one document are required.");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var text = new StringBuilder();
        foreach (var document in documents)
        {
            if (document is null || !string.Equals(subjectId, document.SubjectId, StringComparison.Ordinal)
                || !ValidLabel(document.DocumentId) || !ids.Add(document.DocumentId)
                || string.IsNullOrWhiteSpace(document.VisibleText) || document.VisibleText.Length > MaxCharacters - text.Length)
                throw Refused("Every source must have visible content, a unique identifier and the same subject.");

            if (text.Length != 0)
                text.Append("\n\n");
            text.Append(UntrustedData.Wrap(document.VisibleText, document.DocumentId));
            if (text.Length > MaxCharacters)
                throw Refused("The extraction content exceeds the allowed size.");
        }

        if (schema.ValueKind == JsonValueKind.Undefined || schema.GetRawText().Length > 16_384)
            throw Refused("A closed extraction schema within the allowed size is required.");
        if (ai is not ZiarnoClient { LiteLlmOnlyActive: true })
            throw Refused("Untrusted extraction requires the controlled LiteLLM transport.");
        schema = schema.Clone();
        var contract = UntrustedResultSchema.Read(schema);
        var format = ChatResponseFormat.ForJsonSchema(schema, "untrusted_document_read");
        var expected = new Boundary(instructions + "\n\n" + UntrustedData.Instructions, text.ToString());
        using var boundary = AiAuditAmbient<Boundary>.Use(expected);
        var response = await ai.Chat(task).GetResponseAsync(
            [new ChatMessage(ChatRole.System, expected.System), new ChatMessage(ChatRole.User, expected.User)],
            new ChatOptions { ResponseFormat = format, MaxOutputTokens = options?.MaxOutputTokens, Temperature = options?.Temperature },
            cancellationToken).ConfigureAwait(false);

        if (response.FinishReason != ChatFinishReason.Stop || response.Text is not { Length: > 0 and <= MaxCharacters } output
            || response.Messages.Any(message => message.Role != ChatRole.Assistant)
            || response.Messages.SelectMany(message => message.Contents).Any(content =>
                content is not (TextContent or TextReasoningContent or UsageContent) || content.Annotations is { Count: > 0 }))
            throw InvalidOutput("There is no complete extraction that ended with a valid text response.");

        try
        {
            using var json = JsonDocument.Parse(output, new() { MaxDepth = 32 });
            if (!contract.Matches(json.RootElement))
                throw InvalidOutput("The extraction does not match the closed schema.");
            return json.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw InvalidOutput("The extraction does not contain a complete JSON object.");
        }
    }

    internal static async Task CheckRequestAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Content is not { } content || content.Headers.ContentEncoding.Count != 0
            || content.Headers.ContentType?.MediaType != "application/json")
            throw Refused("Extraction from untrusted content requires a JSON request without compression.");
        try
        {
            await content.LoadIntoBufferAsync(MaxWireBytes, ct).ConfigureAwait(false);
            using var json = JsonDocument.Parse(await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw Refused("Extraction from untrusted content requires a JSON object.");

            LiteLlmPinnedRequest.RequireUniqueKeys(json.RootElement);
            foreach (var field in json.RootElement.EnumerateObject())
            {
                if (!Allowed(field))
                    throw Refused("The untrusted extraction request contains a disallowed transport field.");
            }

            if (AiAuditAmbient<Boundary>.Current is { } expected && !MatchesMessages(json.RootElement, expected))
                throw Refused("The untrusted extraction request changed the content or the instruction.");
        }
        catch (Exception error) when (error is JsonException or IOException or HttpRequestException or InvalidOperationException or NotSupportedException)
        {
            throw Refused("The extraction request could not be verified to contain no tools.");
        }
    }

    private static bool Allowed(JsonProperty field) => field.Name switch
    {
        "tools" or "functions" => field.Value.ValueKind == JsonValueKind.Null
            || field.Value.ValueKind == JsonValueKind.Array && field.Value.GetArrayLength() == 0,
        "stream" or "store" or "parallel_tool_calls" => field.Value.ValueKind == JsonValueKind.False,
        "tool_choice" => field.Value.ValueKind == JsonValueKind.String && field.Value.GetString() == "none",
        _ => Fields.Contains(field.Name),
    };

    private static bool MatchesMessages(JsonElement body, Boundary expected)
    {
        var systems = new List<string>();
        var users = new List<string>();
        foreach (var field in new[] { "system", "instructions" })
        {
            if (!body.TryGetProperty(field, out var value)) continue;
            var text = ReadText(value);
            if (text is null) return false;
            systems.Add(text);
        }

        var hasMessages = body.TryGetProperty("messages", out var messages);
        var hasInput = body.TryGetProperty("input", out var input);
        if (hasMessages == hasInput) return false;
        var payload = hasMessages ? messages : input;
        if (hasInput && payload.ValueKind == JsonValueKind.String)
            users.Add(payload.GetString()!);
        else
        {
            if (payload.ValueKind != JsonValueKind.Array) return false;
            foreach (var item in payload.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("role", out var role)
                    || role.ValueKind != JsonValueKind.String || !item.TryGetProperty("content", out var content)
                    || item.EnumerateObject().Any(field => field.Name is not ("role" or "content" or "type"))
                    || item.TryGetProperty("type", out var type) && (type.ValueKind != JsonValueKind.String || type.GetString() != "message")
                    || ReadText(content) is not { } text)
                    return false;
                switch (role.GetString())
                {
                    case "user": users.Add(text); break;
                    case "system" or "developer": systems.Add(text); break;
                    default: return false;
                }
            }
        }
        return users is [var user] && user == expected.User && string.Join("\n\n", systems) == expected.System;
    }

    private static string? ReadText(JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.String) return data.GetString();
        if (data.ValueKind != JsonValueKind.Array) return null;
        var output = new StringBuilder();
        foreach (var part in data.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String || type.GetString() is not ("text" or "input_text")
                || !part.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String
                || part.EnumerateObject().Any(field => field.Name is not ("type" or "text")))
                return null;
            output.Append(text.GetString());
        }
        return output.ToString();
    }

    private static bool ValidLabel(string? value) => value is { Length: > 0 and <= 128 }
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    internal static LlmException Refused(string reason) =>
        new(LlmErrorKind.InvalidRequest, reason) { ChatRecovery = ChatRecoveryMode.Stop };

    private static InvalidDataException InvalidOutput(string reason) => new(reason);
}
