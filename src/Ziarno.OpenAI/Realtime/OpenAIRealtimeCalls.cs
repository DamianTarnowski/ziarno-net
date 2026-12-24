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
    private readonly HashSet<string> _argued = new(StringComparer.Ordinal);   // open calls that have come with argument text
    private readonly Dictionary<(string? ResponseId, string ItemId), string> _callIds = [];   // the call id that the first event of an item gave
    private readonly HashSet<(string? ResponseId, string ItemId)> _conflicts = [];   // items that later came with another call id
    private bool _answered;   // the previous response was cut off in a call and the model was told
    private string? _current;   // the last response started; an item without a response id belongs to it

    /// <summary>What to hand over now: nothing for a held item, and at the end of a response its held items followed by the message itself.</summary>
    public IReadOnlyList<RealtimeServerMessage> Apply(RealtimeServerMessage message)
    {
        if (message.Type.Value == "response.function_call_arguments.done" && message.RawRepresentation is JsonElement raw
            && ResponsesParser.GivesArguments(OpenAIRealtimeProtocol.Str(raw, "arguments")) && OpenAIRealtimeProtocol.Str(raw, "call_id") is { } argued)
        {
            _argued.Add(argued);
        }

        if (message.RawRepresentation is JsonElement { ValueKind: JsonValueKind.Object } evt)
        {
            RememberCallId(evt);
        }

        if (message is ResponseOutputItemRealtimeServerMessage { Item: { } item } output && Calls(item).Any())
        {
            if (message.Type == RealtimeServerMessageType.ResponseOutputItemDone)
            {
                _held.Add((output, output.ResponseId ?? _current));
                foreach (var call in Calls(item).Where(c => c.Arguments is not null && !ResponsesParser.HasBlankArguments(c)))
                {
                    _argued.Add(call.CallId);
                }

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

    /// <summary>The events of a response that name a call: its item when it starts and ends, and the fragments and the end of the arguments.</summary>
    private void RememberCallId(JsonElement evt)
    {
        var (item, id) = OpenAIRealtimeProtocol.Str(evt, "type") switch
        {
            "response.output_item.added" or "response.output_item.done" when evt.TryGetProperty("item", out var given)
                && given.ValueKind == JsonValueKind.Object => (given, "id"),
            "response.function_call_arguments.delta" or "response.function_call_arguments.done" => (evt, "item_id"),
            _ => default,
        };
        if (id is null || OpenAIRealtimeProtocol.Str(item, id) is not { } itemId || string.IsNullOrWhiteSpace(itemId)
            || OpenAIRealtimeProtocol.Str(item, "call_id") is not { } callId || string.IsNullOrWhiteSpace(callId))
        {
            return;
        }

        var response = OpenAIRealtimeProtocol.Str(evt, "response_id") ?? _current;
        if (!_callIds.TryAdd((response, itemId), callId) && _callIds[(response, itemId)] != callId)
        {
            _conflicts.Add((response, itemId));
        }
    }

    private List<ResponseOutputItemRealtimeServerMessage> Release(ResponseCreatedRealtimeServerMessage done)
    {
        // Some servers leave the output out of the final record; the items collected on the way are then all there is.
        var final = done.Items is { Count: > 0 } items ? items : null;
        var released = _held.FindAll(h => h.ResponseId == done.ResponseId
            || ((h.ResponseId is null || done.ResponseId is null) && final is not null && Calls(h.Message.Item!).All(c => Find(final, c) is not null)));
        _held.RemoveAll(released.Contains);

        // What the provider has said about the calls, read before the final record replaces the held items.
        var held = released.ConvertAll(r => r.Message.Item!);
        var listed = (final ?? []).Where(i => Calls(i).Any()).ToList();
        var unfinished = held.Concat(listed).Aggregate(
            (string?)null, (earlier, i) => i.RawRepresentation is JsonElement raw ? ResponsesParser.Unfinished(raw, earlier) : earlier);
        var id = done.ResponseId ?? _current;
        // An event without a response id, before any response has started, belongs to the response that names its item.
        var named = held.Concat(listed).Select(i => i.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        bool OfThisResponse((string? ResponseId, string ItemId) key) => key.ResponseId == id || (key.ResponseId is null && named.Contains(key.ItemId));
        var contradictory = _conflicts.RemoveWhere(OfThisResponse) > 0 || ShareAnId(held) || ShareAnId(listed) || held.Any(h => listed.Any(l => Replaces(l, h)))
            || held.Concat(listed).Any(i => i.Id is not null && Calls(i).First().CallId is { Length: > 0 } last
                && _callIds.Any(first => first.Key.ItemId == i.Id && OfThisResponse(first.Key) && first.Value != last))
            || held.Concat(listed).Where(i => !string.IsNullOrEmpty(i.Id)).GroupBy(i => i.Id, StringComparer.Ordinal).Any(DifferentCalls)
            || released.Zip(held).Where(r => r.First.Message.OutputIndex is not null).GroupBy(r => r.First.Message.OutputIndex, r => r.Second)
                .Any(place => place.Any(i => string.IsNullOrEmpty(i.Id)) && DifferentCalls(place))
            || (final is null ? held : listed).SelectMany(Calls).Any(c => ResponsesParser.HasBlankArguments(c) && _argued.Contains(c.CallId));

        foreach (var known in _callIds.Keys.Where(OfThisResponse).ToList())
        {
            _callIds.Remove(known);
        }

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

        _argued.ExceptWith(seen);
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
    /// Different calls under one call id: nobody can tell which of them the provider confirms and which one a result answers. An exact copy of
    /// an item is the same call.
    /// </summary>
    private static bool ShareAnId(IEnumerable<RealtimeConversationItem> items) => items.GroupBy(i => Calls(i).First().CallId, StringComparer.Ordinal)
        .Any(same => ResponsesParser.Differ([.. same.Select(i => i.RawRepresentation).OfType<JsonElement>()]));

    /// <summary>
    /// Whether the final record gives another call under the call id of a held one: another item with another name or other arguments. The final
    /// record may correct the arguments only of the same item.
    /// </summary>
    private static bool Replaces(RealtimeConversationItem listed, RealtimeConversationItem held) =>
        !string.IsNullOrEmpty(listed.Id) && !string.IsNullOrEmpty(held.Id) && listed.Id != held.Id
        && Calls(listed).First().CallId == Calls(held).First().CallId
        && listed.RawRepresentation is JsonElement last && held.RawRepresentation is JsonElement first
        && (OpenAIRealtimeProtocol.Str(last, "name") != OpenAIRealtimeProtocol.Str(first, "name")
            || OpenAIRealtimeProtocol.Str(last, "arguments") != OpenAIRealtimeProtocol.Str(first, "arguments"));

    /// <summary>
    /// One item with different call ids: one occurrence of a call must not run twice. The position in the output tells items apart only when one
    /// of them has no id, because a compatible server may give every item the position 0.
    /// </summary>
    private static bool DifferentCalls(IEnumerable<RealtimeConversationItem> items) =>
        items.Select(i => Calls(i).First().CallId).Distinct(StringComparer.Ordinal).Skip(1).Any();

    /// <summary>The raw item of the final record with this call; null when the record does not list it.</summary>
    private static JsonElement? Find(IList<RealtimeConversationItem> final, FunctionCallContent call) =>
        final.FirstOrDefault(i => Calls(i).Any(c => c.CallId == call.CallId))?.RawRepresentation as JsonElement?;

    private static IEnumerable<FunctionCallContent> Calls(RealtimeConversationItem item) => item.Contents.OfType<FunctionCallContent>();
}
