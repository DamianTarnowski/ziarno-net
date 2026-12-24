using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Audit;
using Ziarno.Tools;

namespace Ziarno.Tests;

public sealed class ProtectedCacheBindingTests
{
    [Fact]
    public void Text_template_matches_the_current_map_and_the_same_field()
    {
        using var origin = new AiAuditContext("qa-firma", "qa-osoba", "qa-sprawa").Use();
        using var first = new AiPseudonymizationSession();
        using var second = new AiPseudonymizationSession();
        const string oldValue = "stary.adres@example.invalid";
        const string newValue = "nowy.adres@example.invalid";

        var oldMarker = first.Protect("kontakt", oldValue);
        var oldInput = first.CacheInput("Zgłoszenie " + oldMarker);
        var normalized = Assert.IsType<ProtectedCacheText>(first.CacheText("Odbiorca to " + oldMarker, oldInput));
        Assert.DoesNotContain(normalized.Chunks, chunk => chunk.Contains(oldValue, StringComparison.Ordinal)
            || chunk.Contains(oldMarker, StringComparison.Ordinal));

        var newMarker = second.Protect("kontakt", newValue);
        var current = second.CacheInput("Zgłoszenie " + newMarker);
        Assert.NotEqual(oldMarker, newMarker);
        Assert.Equal(oldInput.Hash, current.Hash);
        Assert.Equal("Odbiorca to " + newValue, second.RestoreText(normalized.Bind(current)));

        var otherField = second.Protect("rozliczenie", newValue);
        Assert.NotEqual(current.Hash, second.CacheInput("Zgłoszenie " + otherField).Hash);
        Assert.Throws<LlmException>(() => second.CacheInput("Zgłoszenie " + oldMarker));
    }

    [Fact]
    public void Protected_reply_passes_on_only_allowed_content()
    {
        using var origin = new AiAuditContext("qa-firma", "qa-osoba", "qa-sprawa").Use();
        using var session = new AiPseudonymizationSession();
        var marker = session.Protect("kontakt", "kontakt@example.invalid");
        var other = session.Protect("rozliczenie", "platnik@example.invalid");
        var input = session.CacheInput("Kontakt " + marker);
        var answer = new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [new TextContent("Kontakt to " + marker) { RawRepresentation = other },
             new TextReasoningContent(null) { ProtectedData = other }])
        {
            AuthorName = other,
            AdditionalProperties = new() { ["raw"] = other },
        })
        {
            FinishReason = ChatFinishReason.Stop,
            ResponseId = other,
            RawRepresentation = other,
        };

        var safe = AiProtectedResultCache.CaptureReply(session, input, answer, null).Reply(session, input, "qa-model");
        Assert.Equal("Kontakt to kontakt@example.invalid", session.RestoreText(safe.Text));
        Assert.Null(safe.ResponseId);
        Assert.Null(safe.RawRepresentation);
        var message = Assert.Single(safe.Messages);
        Assert.Null(message.AuthorName);
        Assert.Null(message.AdditionalProperties);
        Assert.Null(Assert.IsType<TextContent>(Assert.Single(message.Contents)).RawRepresentation);

        message.Contents[0] = new TextContent(other);
        Assert.Throws<LlmException>(() => AiProtectedResultCache.CaptureReply(session, input, safe, null));
    }

    [Fact]
    public void Protected_arguments_reject_a_marker_from_outside_the_current_text_or_a_parser_error()
    {
        using var origin = new AiAuditContext("qa-firma", "qa-osoba", "qa-sprawa").Use();
        using var session = new AiPseudonymizationSession();
        var active = session.Protect("kontakt", "kontakt@example.invalid");
        var other = session.Protect("rozliczenie", "platnik@example.invalid");
        var input = session.CacheInput("Kontakt " + active);
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"address":{"type":"string"}},"required":["address"],"additionalProperties":false}
            """);
        var tool = AIFunctionFactory.CreateDeclaration("read_contact", "Odczytaj kontakt", schema.RootElement);
        var call = new FunctionCallContent("qa-id", tool.Name, new Dictionary<string, object?> { ["address"] = active });
        var answer = new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])) { FinishReason = ChatFinishReason.ToolCalls };

        Assert.Throws<LlmException>(() => AiProtectedResultCache.CaptureReply(session, input, answer, null));
        _ = AiProtectedResultCache.CaptureReply(session, input, answer, tool);
        using var decoded = JsonDocument.Parse("""{"address":"\u005b""" + other[1..] + "\"}");
        Assert.Throws<LlmException>(() => session.ValidateCacheWire(decoded.RootElement, input));

        call.Exception = new JsonException("Nieczytelne argumenty.");
        Assert.Throws<LlmException>(() => AiProtectedResultCache.CaptureReply(session, input, answer, tool));
    }
}
