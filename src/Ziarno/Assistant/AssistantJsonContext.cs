using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ziarno.Evidence;

namespace Ziarno.Assistant;

internal sealed record AssistantContextMessage(string Schema, string Content, AssistantClientData Client, AssistantServerData Server);
internal sealed record AssistantClientData(string Origin, string Screen, string Revision, JsonElement Data);
internal sealed record AssistantServerData(string Origin, string Revision, JsonElement Data, IReadOnlyList<AiSourceVersion> Sources);

internal sealed record AssistantScreenWire(
    string Schema,
    string Area,
    string? Section,
    string? ResourceId,
    string? Title,
    string? Activity,
    bool? HasUnsavedChanges,
    string? Filter,
    IReadOnlyList<AssistantScreenStepWire>? Trail);

internal sealed record AssistantScreenStepWire(
    string Area,
    string? Section,
    string? ResourceId,
    string? Title,
    string? Activity,
    string? VisitedAt);

internal sealed record AssistantAppActionWire(
    string Schema,
    string Place,
    string? Section,
    string? ResourceId,
    string Label,
    string? Route,
    IReadOnlyDictionary<string, string>? PrefillFields,
    IReadOnlyList<string>? Warnings);

internal sealed record AssistantSourceAnchorWire(
    string Schema,
    string Token,
    int Number,
    string Kind,
    string ResourceId,
    string Label,
    string? Route,
    string? Subtitle);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AssistantContextMessage))]
[JsonSerializable(typeof(AssistantContextClaim))]
[JsonSerializable(typeof(AssistantContextSnapshot))]
[JsonSerializable(typeof(AssistantFeedback))]
[JsonSerializable(typeof(AssistantScreenWire))]
[JsonSerializable(typeof(AssistantScreenStepWire))]
[JsonSerializable(typeof(AssistantAppActionWire))]
[JsonSerializable(typeof(AssistantSourceAnchorWire))]
internal sealed partial class AssistantJsonContext : JsonSerializerContext
{
    // The message is chat data, not HTML. Not escaping non-ASCII letters into six-byte sequences preserves the context limit.
    internal static AssistantJsonContext Wire { get; } = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = 24,
    });

    internal static AssistantJsonContext ScreenWire { get; } = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 16,
    });
}
