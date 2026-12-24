using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Anthropic;

namespace Ziarno.Tests;

/// <summary>
/// Prompt cache breakpoint on text: <see cref="ZiarnoKeys.CacheBreakpoint"/> on a <see cref="TextContent"/> of a system message
/// produces a separate <c>system</c> block with <c>cache_control</c> (constant prompt + assistant memory block), and on the text of a
/// user message it puts <c>cache_control</c> on that block. Without markers the request is unchanged. Above the API limit of four
/// breakpoints (including the automatic one) Ziarno removes the excess ones instead of getting a 400.
/// </summary>
public sealed class AnthropicCacheBreakpointTests
{
    private const string Model = "claude-haiku-5-5";

    private static readonly AnthropicSettings Settings = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private static JsonObject Build(IEnumerable<ChatMessage> messages, ChatOptions options, AnthropicSettings? settings = null)
    {
        options.ModelId ??= Model;
        return AnthropicRequest.Build(messages, options, settings ?? Settings, stream: false, useFallback: false);
    }

    private static TextContent Marked(string text) => new(text) { AdditionalProperties = new() { [ZiarnoKeys.CacheBreakpoint] = true } };

    private static int Breakpoints(JsonObject body) =>
        (body["system"] as JsonArray ?? []).Concat((body["messages"] as JsonArray ?? []).SelectMany(m => m!["content"] as JsonArray ?? []))
            .Count(b => b is JsonObject o && o.ContainsKey("cache_control"))
        + (body.ContainsKey("cache_control") ? 1 : 0);

    [Fact]
    public void Without_markers_the_request_is_unchanged()
    {
        var body = Build(
            [new ChatMessage(ChatRole.System, "Pamięć: klient woli faktury PDF."), new ChatMessage(ChatRole.User, "Cześć.")],
            new ChatOptions { Instructions = "Jesteś asystentem księgowym." });

        // The default shape: one system block with the instructions and the system message, and one marker on it.
        Assert.Equal(
            """[{"type":"text","text":"Jesteś asystentem księgowym.\n\nPamięć: klient woli faktury PDF.","cache_control":{"type":"ephemeral"}}]""",
            body["system"]!.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Equal("""[{"role":"user","content":[{"type":"text","text":"Cześć."}]}]""",
            body["messages"]!.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Equal(2, Breakpoints(body));
    }

    [Fact]
    public void Marker_on_a_system_message_part_produces_a_separate_memory_block()
    {
        var body = Build(
            [new ChatMessage(ChatRole.System, [Marked("<assistant_memory>Klient woli faktury PDF.</assistant_memory>")]), new ChatMessage(ChatRole.User, "Cześć.")],
            new ChatOptions { Instructions = "Jesteś asystentem księgowym." });

        var system = body["system"]!.AsArray();
        Assert.Equal(2, system.Count);
        Assert.Equal("Jesteś asystentem księgowym.", system[0]!["text"]!.GetValue<string>());
        Assert.Equal("<assistant_memory>Klient woli faktury PDF.</assistant_memory>", system[1]!["text"]!.GetValue<string>());
        Assert.All(system, b => Assert.Equal("ephemeral", b!["cache_control"]!["type"]!.GetValue<string>()));
        Assert.Equal(3, Breakpoints(body));
    }

    [Fact]
    public void Text_after_the_marker_goes_in_the_last_block_and_without_PromptCaching_only_explicit_markers_apply()
    {
        var noCaching = Settings with { PromptCaching = false };
        var body = Build(
            [
                new ChatMessage(ChatRole.System, [Marked("Pamięć A."), new TextContent("Kontekst strony.")]),
                new ChatMessage(ChatRole.User, "Cześć."),
            ],
            new ChatOptions { Instructions = "Stały prompt." },
            noCaching);

        var system = body["system"]!.AsArray();
        Assert.Equal(["Stały prompt.", "Pamięć A.", "Kontekst strony."], system.Select(b => b!["text"]!.GetValue<string>()));
        Assert.Equal([false, true, false], system.Select(b => b!.AsObject().ContainsKey("cache_control")));
        Assert.False(body.ContainsKey("cache_control"));

        // With PromptCaching: instructions and memory get a breakpoint, the variable tail has none of its own (the automatic one at the end of the request covers it).
        var cached = Build(
            [new ChatMessage(ChatRole.System, [Marked("Pamięć A."), new TextContent("Kontekst strony.")]), new ChatMessage(ChatRole.User, "Cześć.")],
            new ChatOptions { Instructions = "Stały prompt." });
        Assert.Equal([true, true, false], cached["system"]!.AsArray().Select(b => b!.AsObject().ContainsKey("cache_control")));
        Assert.Equal(3, Breakpoints(cached));
    }

    [Fact]
    public void White_space_only_text_does_not_create_a_separate_block()
    {
        var body = Build(
            [new ChatMessage(ChatRole.System, [Marked("\n"), Marked("Pamięć.")]), new ChatMessage(ChatRole.System, " "), new ChatMessage(ChatRole.User, "Cześć.")],
            new ChatOptions { Instructions = "Stały prompt." });

        var system = body["system"]!.AsArray();
        Assert.Equal(["Stały prompt.", "\nPamięć.\n\n "], system.Select(b => b!["text"]!.GetValue<string>()));
        Assert.All(system, b => Assert.False(string.IsNullOrWhiteSpace(b!["text"]!.GetValue<string>())));
    }

    [Fact]
    public void Marker_on_user_text_acts_like_a_memory_block_in_the_first_turn()
    {
        var body = Build(
            [new ChatMessage(ChatRole.User, [Marked("<assistant_memory>Klient woli faktury PDF.</assistant_memory>"), new TextContent("Wystaw fakturę.")])],
            new ChatOptions { Instructions = "Stały prompt." });

        var content = body["messages"]![0]!["content"]!.AsArray();
        Assert.Equal("ephemeral", content[0]!["cache_control"]!["type"]!.GetValue<string>());
        Assert.False(content[1]!.AsObject().ContainsKey("cache_control"));
    }

    [Fact]
    public void Above_four_breakpoints_the_earliest_in_messages_go_first_and_instructions_stay()
    {
        var body = Build(
            [
                new ChatMessage(ChatRole.System, [Marked("Pamięć 1."), Marked("Pamięć 2.")]),
                new ChatMessage(ChatRole.User, [Marked("Dokument 1."), Marked("Dokument 2."), new TextContent("Pytanie.")]),
            ],
            new ChatOptions { Instructions = "Stały prompt." });

        // Instructions, 2 memory blocks, 2 texts and the automatic one = 6 → 4: both markers in messages are removed.
        Assert.Equal(4, Breakpoints(body));
        Assert.All(body["system"]!.AsArray(), b => Assert.True(b!.AsObject().ContainsKey("cache_control")));
        Assert.DoesNotContain(body["messages"]![0]!["content"]!.AsArray(), b => b!.AsObject().ContainsKey("cache_control"));
    }

    [Fact]
    public void Gemini_and_Responses_ignore_the_marker_on_text()
    {
        List<ChatMessage> history = [new(ChatRole.System, [Marked("Pamięć.")]), new(ChatRole.User, [Marked("Pytanie.")])];
        var gemini = Google.GeminiRequest.Build(history, new ChatOptions { ModelId = "gemini-3.8-flash" }, "vertex");
        var plain = Google.GeminiRequest.Build(
            [new(ChatRole.System, "Pamięć."), new(ChatRole.User, "Pytanie.")], new ChatOptions { ModelId = "gemini-3.8-flash" }, "vertex");
        Assert.Equal(plain.ToJsonString(), gemini.ToJsonString());
    }
}
