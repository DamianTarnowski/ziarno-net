using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Ziarno.OpenAI;

/// <summary>
/// Function calls of a realtime response reach the application only after <c>response.done</c> reports the response as completed. The MEAI
/// tool loop runs a call as soon as it sees <c>ResponseOutputItemDone</c>, and the end of an item does not say yet whether the response was
/// cut off by the output limit, blocked or cancelled. Such an item therefore waits for the end of its own response, whose final record
/// decides about the name and the arguments. In a response that does not confirm a call, the item loses the call and the final record only
/// informs about it. A call cut off by the output limit stays, with an error in place of the arguments, so that the model learns about it.
/// Not thread-safe: one session has one reader.
/// </summary>
internal sealed class OpenAIRealtimeCalls(string provider, string model)
{
    private readonly List<(ResponseOutputItemRealtimeServerMessage Message, string? ResponseId)> _held = [];
    private readonly List<Said> _said = [];   // what the events of the open responses have said about their calls
    private bool _answered;   // the previous response was cut off in a call and the model was told
    private string? _current;   // the last response started; an event without a response id belongs to it

    private enum Source { Start, Arguments, Item, Final }

    /// <summary>What one event said about a call; null where it said nothing. <c>Argued</c>: it carried text of the arguments.</summary>
    private sealed record Said(Source Source, string? ResponseId, string? Item, string? CallId, string? Name, JsonElement? Arguments, bool Argued);

    /// <summary>What to hand over now: nothing for a held item, and at the end of a response its held items followed by the message itself.</summary>
    public IReadOnlyList<RealtimeServerMessage> Apply(RealtimeServerMessage message)
    {
        if (message.RawRepresentation is JsonElement { ValueKind: JsonValueKind.Object } evt)
        {
            Listen(evt);
        }

        if (message is ResponseOutputItemRealtimeServerMessage { Item: { } item } output && Calls(item).Any())
        {
            if (message.Type == RealtimeServerMessageType.ResponseOutputItemDone)
            {
                _held.Add((output, output.ResponseId ?? _current));
                return [];
            }

            // Items being created and items of the conversation only inform about a call; it arrives for execution once, in the output item.
            foreach (var call in Calls(item))
            {
                call.InformationalOnly = true;
            }
        }

        if (message is not ResponseCreatedRealtimeServerMessage response)
        {
            return [message];
        }

        if (message.Type == RealtimeServerMessageType.ResponseCreated)
        {
            _current = response.ResponseId;
        }

        return message.Type == RealtimeServerMessageType.ResponseDone ? [.. Release(response), response] : [message];
    }

    /// <summary>Remembers what the event says about a call: its item when it starts and ends, and the fragments and the end of the arguments.</summary>
    private void Listen(JsonElement evt)
    {
        var response = OpenAIRealtimeProtocol.Str(evt, "response_id") ?? _current;
        var said = OpenAIRealtimeProtocol.Str(evt, "type") switch
        {
            "response.output_item.added" when CallItem(evt) is { } item => Read(Source.Start, response, item, "id"),
            "response.output_item.done" when CallItem(evt) is { } item => Read(Source.Item, response, item, "id"),
            "response.function_call_arguments.done" => Read(Source.Arguments, response, evt, "item_id"),
            "response.function_call_arguments.delta" => Read(Source.Arguments, response, evt, "item_id") with
            {
                Argued = ResponsesParser.GivesArguments(OpenAIRealtimeProtocol.Str(evt, "delta")),
            },
            _ => null,
        };
        if (said is not null && (said.Arguments is not null || !_said.Contains(said)))   // the many fragments of one call say the same
        {
            _said.Add(said);
        }

        static JsonElement? CallItem(JsonElement evt) =>
            evt.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object && OpenAIRealtimeProtocol.Str(item, "type") == "function_call" ? item : null;
    }

    private static Said Read(Source source, string? responseId, JsonElement owner, string id)
    {
        var arguments = Arguments(owner);
        return new(source, responseId, Text(owner, id), Text(owner, "call_id"), Text(owner, "name"), arguments, arguments is not null);

        static string? Text(JsonElement owner, string name) =>
            OpenAIRealtimeProtocol.Str(owner, name) is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
    }

    /// <summary>The value of the arguments, given as text or as the object itself; null when the event does not give them. Unreadable text stays text.</summary>
    private static JsonElement? Arguments(JsonElement owner)
    {
        if (!owner.TryGetProperty("arguments", out var given) || given.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (given.ValueKind != JsonValueKind.String)
        {
            return given;
        }

        if (!ResponsesParser.GivesArguments(given.GetString()))
        {
            return null;
        }

        try
        {
            using var parsed = JsonDocument.Parse(given.GetString()!);
            return parsed.RootElement.Clone();
        }
        catch (JsonException)
        {
            return given;
        }
    }

    /// <summary>
    /// Whether the events of one response contradict each other about a call. Nobody can tell then what the provider confirms and which call
    /// a result answers, so nothing runs. The final record may correct the arguments of an item, and nothing more.
    /// </summary>
    private static bool Contradict(List<Said> said)
    {
        // One item is one call of one function.
        if (said.Where(s => s.Item is not null).GroupBy(s => s.Item).Any(item => Several(item.Select(s => s.CallId)) || Several(item.Select(s => s.Name))))
        {
            return true;
        }

        var final = said.Exists(s => s.Source == Source.Final) ? Source.Final : Source.Item;
        foreach (var call in said.Where(s => s.CallId is not null || s.Source >= Source.Item).GroupBy(s => s.CallId))
        {
            // One call id is one call: one function, one item in the output, and the same arguments under every item id it was given.
            if (Several(call.Select(s => s.Name))
                || call.Where(s => s.Source >= Source.Item).GroupBy(s => s.Source).Any(output => Several(output.Select(s => s.Item)) || Differ(output))
                || call.Any(a => call.Any(b => a.Item is not null && b.Item is not null && a.Item != b.Item && a.Arguments is not null && b.Arguments is not null && Differ([a, b]))))
            {
                return true;
            }

            // Arguments that came on the way and are gone at the end.
            if (call.Any(s => s.Source == final && s.Arguments is null && said.Exists(o => o.Argued && (o.CallId == s.CallId || (o.Item is not null && o.Item == s.Item)))))
            {
                return true;
            }
        }

        return false;

        static bool Several(IEnumerable<string?> values) => values.OfType<string>().Distinct(StringComparer.Ordinal).Skip(1).Any();

        static bool Differ(IEnumerable<Said> calls)
        {
            var first = calls.First().Arguments;
            return calls.Skip(1).Any(s => s.Arguments is { } other ? first is null || !JsonElement.DeepEquals(first.Value, other) : first is not null);
        }
    }

    private List<ResponseOutputItemRealtimeServerMessage> Release(ResponseCreatedRealtimeServerMessage done)
    {
        // Some servers leave the output out of the final record; the items collected on the way are then all there is.
        var final = done.Items is { Count: > 0 } items ? items : null;
        var id = done.ResponseId ?? _current;
        var released = _held.FindAll(h => h.ResponseId == id
            || ((h.ResponseId is null || done.ResponseId is null) && final is not null && Calls(h.Message.Item!).All(c => Find(final, c) is not null)));
        _held.RemoveAll(released.Contains);

        // What the provider has said about the calls, read before the final record replaces the held items.
        var held = released.ConvertAll(r => r.Message.Item!);
        var listed = (final ?? []).Where(i => Calls(i).Any()).ToList();
        var unfinished = held.Concat(listed).Aggregate(
            (string?)null, (earlier, i) => i.RawRepresentation is JsonElement raw ? ResponsesParser.Unfinished(raw, earlier) : earlier);
        // An event without a response id, before any response has started, belongs to the response that names its item or its call.
        var said = held.Concat(listed).Select(i => i.RawRepresentation).OfType<JsonElement>().Select(i => Read(Source.Final, id, i, "id")).ToList();
        bool OfThisResponse(Said s) => s.ResponseId == id || (s.ResponseId is null && said.Exists(o => (o.Item is not null && o.Item == s.Item) || (o.CallId is not null && o.CallId == s.CallId)));
        var earlier = _said.FindAll(OfThisResponse);
        _said.RemoveAll(OfThisResponse);
        var contradictory = Contradict([.. earlier, .. listed.Select(i => i.RawRepresentation).OfType<JsonElement>().Select(i => Read(Source.Final, id, i, "id"))])
            || released.Zip(held).Where(r => r.First.Message.OutputIndex is not null).GroupBy(r => r.First.Message.OutputIndex, r => r.Second)
                .Any(place => place.Any(i => string.IsNullOrEmpty(i.Id)) && DifferentCalls(place));

        if (final is null && released.Count > 0)
        {
            // The session must see that this response was a step of a turn, not its end.
            done.Items = [.. held.Select(static i => i.RawRepresentation).OfType<JsonElement>().Select(OpenAIRealtimeProtocol.Item)];
            foreach (var call in done.Items.SelectMany(Calls))
            {
                call.InformationalOnly = true;
            }
        }

        var unlisted = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (message, _) in released)
        {
            if (!seen.Add(Calls(message.Item!).First().CallId))
            {
                Withdraw(message.Item!);   // the same item sent again
                continue;
            }

            if (final is null)
            {
                continue;
            }

            if (Find(final, Calls(message.Item!).First()) is { } recorded)
            {
                message.Item = OpenAIRealtimeProtocol.Item(recorded);
            }
            else
            {
                unlisted = true;
                Withdraw(message.Item!);
            }
        }

        var withCalls = released.Select(r => r.Message.Item!).Concat(listed).Where(i => Calls(i).Any()).ToList();
        var reason = done.AdditionalProperties?.TryGetValue("status_reason", out var given) == true ? given as string : null;
        var confirmed = done.Status == "completed" && unfinished is null && reason is null && !contradictory;
        var (kind, text) = Reason(done.Status, unfinished, reason);

        // Without a result the model waits, and the conversation is silent until the user speaks. A second call cut off right after the first
        // one means that the limit is too low for this tool: another answer would only repeat the paid response.
        // A call only in the final record never reaches the tool loop, so there is nothing to answer.
        var answer = !confirmed && released.Any(r => Calls(r.Message.Item!).Any()) && !contradictory && !_answered && done.Status is not ("cancelled" or "failed") && kind == LlmErrorKind.OutputTruncated;
        _answered = answer;
        if (answer)
        {
            foreach (var call in withCalls.SelectMany(Calls))
            {
                call.Arguments = null;
                call.Exception = new LlmException(kind, text, provider, model);
            }
        }
        else if (!confirmed)
        {
            released.ForEach(r => Withdraw(r.Message.Item!));
            foreach (var call in listed.SelectMany(Calls))
            {
                call.InformationalOnly = true;   // the session still sees that this response was a step of a turn, not its end
            }
        }

        // An error in the message, not an exception: the conversation goes on and the usage of the response still has to be recorded.
        // Cancelling is not an error: the user interrupted the response, or the application did.
        if (done.Error is null && done.Status != "cancelled" && (unlisted || (!confirmed && withCalls.Count > 0)))
        {
            done.Error = new ErrorContent($"{provider} ({model}) realtime: {text}") { ErrorCode = kind.ToString() };
        }

        return [.. released.Select(r => r.Message)];
    }

    private static (LlmErrorKind Kind, string Text) Reason(string? status, string? unfinished, string? reason) =>
        reason == "content_filter"
            ? (LlmErrorKind.ContentFiltered, "the content filter interrupted the response during a tool call; the call was not run.")
            : status == "incomplete" || unfinished == "incomplete" || (status == "completed" && reason is not null)
                ? (LlmErrorKind.OutputTruncated, "the response was truncated during a tool call; the call was not run. Increase MaxOutputTokens.")
                : (LlmErrorKind.ServerError, "the response did not confirm its tool call; the call was not run.");

    private static void Withdraw(RealtimeConversationItem item) => item.Contents = [.. item.Contents.Where(c => c is not FunctionCallContent)];

    /// <summary>
    /// One place of the output with different call ids: one occurrence of a call must not run twice. The position in the output tells items apart only when one
    /// of them has no id, because a compatible server may give every item the position 0.
    /// </summary>
    private static bool DifferentCalls(IEnumerable<RealtimeConversationItem> items) =>
        items.Select(i => Calls(i).First().CallId).Distinct(StringComparer.Ordinal).Skip(1).Any();

    /// <summary>The raw item of the final record with this call; null when the record does not list it.</summary>
    private static JsonElement? Find(IList<RealtimeConversationItem> final, FunctionCallContent call) =>
        final.FirstOrDefault(i => Calls(i).Any(c => c.CallId == call.CallId))?.RawRepresentation as JsonElement?;

    private static IEnumerable<FunctionCallContent> Calls(RealtimeConversationItem item) => item.Contents.OfType<FunctionCallContent>();
}
