using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Ziarno.Tests.Tokens;

/// <summary>Shared request samples of the token counter tests: an English support conversation and its tools.</summary>
internal static class TokenCorpus
{
    /// <summary>Three tools of a support desk (<c>Fixtures/tokens/tools.json</c>) as MEAI function declarations.</summary>
    public static IReadOnlyList<AITool> Tools(string fixtures) =>
        [.. JsonNode.Parse(File.ReadAllText(Path.Combine(fixtures, "tokens", "tools.json")))!.AsArray()
            .Select(t => (AITool)AIFunctionFactory.CreateDeclaration(
                t!["name"]!.GetValue<string>(), t["description"]!.GetValue<string>(), JsonDocument.Parse(t["parameters"]!.ToJsonString()).RootElement.Clone()))];

    /// <summary>
    /// A tool with optional parameters (a schema with <c>["integer","null"]</c> types, as produced from C# methods with <c>int?</c>), which Vertex
    /// does not accept in the <c>parameters</c> field.
    /// </summary>
    public static AITool NullableTool() =>
        AIFunctionFactory.Create((string city, int? days, string? unit) => "sunny", "weather", "Weather in a city for the coming days.");

    /// <summary>The conversation recorded from the counting endpoints of GPT, Gemini and Claude.</summary>
    public static List<ChatMessage> Conversation() =>
    [
        new(ChatRole.User, "Hi! Show me the open tickets of Jan Kowalski."),
        new(ChatRole.Assistant, "Let me check the open tickets."),
        new(ChatRole.User, "And tell me which of them is due first."),
    ];

    public static ChatOptions LiveOptions(string fixtures, string model) => new()
    {
        ModelId = model,
        Instructions = "You are a support desk assistant. Answer briefly.",
        Tools = [.. Tools(fixtures), NullableTool()],
        Reasoning = new() { Effort = ReasoningEffort.Low },
    };
}
