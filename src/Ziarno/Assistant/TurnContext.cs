using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Ziarno.Assistant;

/// <summary>Request for application content for the current turn (<see cref="TurnContextChatClient"/>).</summary>
/// <param name="Question">The user's question in this turn; the result is saved with it.</param>
/// <param name="Messages">Request history without the messages added by Ziarno (turn context, screen data; see <see cref="TurnContext.GeneratedKey"/>).</param>
/// <param name="Options">Call options (for example the payer or the task).</param>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed record TurnContextRequest(ChatMessage Question, IReadOnlyList<ChatMessage> Messages, ChatOptions? Options);

/// <summary>
/// Content that the application adds to a conversation turn: long-term memory, card events, the current date, account state, that is,
/// everything the model should see that is not in the user's question itself. Ziarno saves it with the question of the turn (in
/// <see cref="AIContent.AdditionalProperties"/> of the question's content, preferring content that survives approval removal, under <see cref="Key"/>, as JSON text). On every
/// following turn, also after the thread has been saved and restored, Ziarno inserts it byte for byte in the same place of the history:
/// as one user message right before the question. The history sent to the model is therefore append-only, so Claude reasoning blocks
/// (bound to the whole preceding part of the conversation) stay valid in later turns, and the prompt cache covers the whole conversation.
/// <para>
/// The content is stored in the conversation thread together with the question, and there is no separate switch to turn this off. If the
/// UI layer limits the size of a thread snapshot (for example to 4 MiB), the content counts toward that limit. The application decides
/// what goes in; personal data in the assistant's memory stays in the saved thread as long as the conversation itself.
/// </para>
/// <para>
/// The system prompt (instructions) and the tool set of a conversation with reasoning must stay constant between turns: no date,
/// counters, memory or state. Variable content belongs here.
/// </para>
/// </summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public static class TurnContext
{
    /// <summary>Key of the entry saved with the question: JSON text of an array of strings (an empty array means a turn with no additions; the decision is saved).</summary>
    public const string Key = "ziarno.turn_context";

    /// <summary>
    /// Marker of a message added by a Ziarno layer (<see cref="ChatMessage.AdditionalProperties"/>, value <c>true</c>): turn context
    /// and screen data from a UI layer. Such a message is not a user question and is not stored in the thread.
    /// </summary>
    public const string GeneratedKey = "ziarno.generated";

    /// <summary>Maximum number of characters in all content of one turn. Protects the thread, because a snapshot size limit covers the whole conversation.</summary>
    public const int MaxChars = 200_000;

    /// <summary>
    /// Saves the turn context with the question and overwrites the previous entry. An empty list or null means a turn with no additions.
    /// That decision is saved too, so that another call of the same turn (for example after a tool approval) does not add content retroactively.
    /// </summary>
    /// <exception cref="ArgumentException">The texts together are longer than <see cref="MaxChars"/>, or the list contains an empty text.</exception>
    public static void Set(ChatMessage question, IEnumerable<string>? texts)
    {
        ArgumentNullException.ThrowIfNull(question);
        var list = texts is null ? [] : texts.ToList();
        var total = 0L;
        foreach (var text in list)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new ArgumentException("The turn context text must not be empty.", nameof(texts));
            }

            total += text.Length;
        }

        if (total > MaxChars)
        {
            throw new ArgumentException($"The turn context has {total} characters; the limit is {MaxChars} (TurnContext.MaxChars).", nameof(texts));
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var text in list)
            {
                writer.WriteStringValue(text);
            }

            writer.WriteEndArray();
        }

        // Text, not an object: it survives every way of saving the thread, including serializers that turn objects into JsonElement.
        var json = System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
        // Keep the context with the user message when the application removes completed approvals.
        var target = question.Contents.FirstOrDefault(static c =>
            c is not ToolApprovalResponseContent && c.AdditionalProperties?.ContainsKey(Key) == true)
            ?? question.Contents.FirstOrDefault(static c => c is not ToolApprovalResponseContent)
            ?? question.Contents.FirstOrDefault();
        if (target is not null)
        {
            // Another call may still be reading the old dictionary.
            target.AdditionalProperties = With(target.AdditionalProperties, json);
            foreach (var content in question.Contents)
            {
                if (!ReferenceEquals(content, target) && content.AdditionalProperties?.ContainsKey(Key) == true)
                {
                    var copy = content.AdditionalProperties.Clone();
                    copy.Remove(Key);
                    content.AdditionalProperties = copy;
                }
            }

            if (question.AdditionalProperties?.ContainsKey(Key) == true)
            {
                // A single entry: TryGet reads the contents first, but an old entry must not come back.
                var properties = question.AdditionalProperties.Clone();
                properties.Remove(Key);
                question.AdditionalProperties = properties;
            }
        }
        else
        {
            question.AdditionalProperties = With(question.AdditionalProperties, json);
        }

        static AdditionalPropertiesDictionary With(AdditionalPropertiesDictionary? properties, string json)
        {
            var copy = properties?.Clone() ?? [];
            copy[Key] = json;
            return copy;
        }
    }

    /// <summary>
    /// Content saved with the question. False: the question has no entry (for example it comes from a conversation older than this
    /// mechanism). Empty list: a turn with no additions. Damaged entry: true and an empty list (nothing is inserted, nothing is computed again).
    /// </summary>
    public static bool TryGet(ChatMessage question, out IReadOnlyList<string> texts)
    {
        ArgumentNullException.ThrowIfNull(question);
        foreach (var properties in question.Contents.Select(static c => c.AdditionalProperties).Append(question.AdditionalProperties))
        {
            if (properties?.TryGetValue(Key, out var value) == true)
            {
                texts = Read(value);
                return true;
            }
        }

        texts = [];
        return false;
    }

    /// <summary>Whether the message was added by a Ziarno layer (<see cref="GeneratedKey"/>).</summary>
    public static bool IsGenerated(ChatMessage message) =>
        (message ?? throw new ArgumentNullException(nameof(message))).AdditionalProperties?.TryGetValue(GeneratedKey, out var value) == true
        && value switch
        {
            bool flag => flag,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            _ => false,
        };

    /// <summary>
    /// History for the model: before each question with saved content comes one user message with that content (each text as a separate
    /// <see cref="TextContent"/>), marked with <see cref="GeneratedKey"/>. Questions without an entry stay as they were.
    /// </summary>
    public static List<ChatMessage> Expand(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var result = new List<ChatMessage>();
        foreach (var message in messages)
        {
            // Idempotent: history that is already expanded (the same content message right before the question) does not get a second copy.
            if (IsQuestion(message) && TryGet(message, out var texts) && texts.Count > 0
                && !(result.Count > 0 && IsGenerated(result[^1]) && result[^1].Contents.OfType<TextContent>().Select(static t => t.Text).SequenceEqual(texts)))
            {
                // Responses stay right behind their requests, and the content goes before the text of the user.
                var responses = message.Contents.Where(static c => c is ToolApprovalResponseContent).ToList();
                var question = message;
                if (responses.Count > 0)
                {
                    result.Add(new ChatMessage(message.Role, responses));
                    question = message.Clone();
                    question.Contents = [.. message.Contents.Where(static c => c is not ToolApprovalResponseContent)];
                }

                result.Add(new ChatMessage(ChatRole.User, [.. texts.Select(static t => (AIContent)new TextContent(t))])
                {
                    AdditionalProperties = new() { [GeneratedKey] = true },
                });
                result.Add(question);
                continue;
            }

            result.Add(message);
        }

        return result;
    }

    /// <summary>
    /// A user question: role user, no tool result, not added by Ziarno. A message with only approval responses is not one, but a message with
    /// a response and the user's text is ("Forget it. Show my invoices.").
    /// </summary>
    internal static bool IsQuestion(ChatMessage message) =>
        message.Role == ChatRole.User
        && !IsGenerated(message)
        && !message.Contents.Any(static c => c is FunctionResultContent)
        && (!message.Contents.Any(static c => c is ToolApprovalResponseContent) || message.Contents.Any(Tools.ChatTurns.IsContent));

    private static IReadOnlyList<string> Read(object? value)
    {
        try
        {
            switch (value)
            {
                case string text:
                    using (var document = JsonDocument.Parse(text))
                    {
                        return Strings(document.RootElement);
                    }

                case JsonElement { ValueKind: JsonValueKind.String } element:
                    using (var document = JsonDocument.Parse(element.GetString() ?? "[]"))
                    {
                        return Strings(document.RootElement);
                    }

                case JsonElement { ValueKind: JsonValueKind.Array } array:
                    return Strings(array);
                case System.Text.Json.Nodes.JsonNode node:
                    using (var document = JsonDocument.Parse(node is System.Text.Json.Nodes.JsonValue scalar && scalar.TryGetValue<string>(out var inner)
                        ? inner : node.ToJsonString()))
                    {
                        return Strings(document.RootElement);
                    }

                default:
                    return [];
            }
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<string> Strings(JsonElement array)
    {
        var result = new List<string>();
        if (array.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
            {
                result.Add(text);
            }
        }

        return result;
    }
}

/// <summary>
/// Chat layer that adds application content to a turn (<see cref="TurnContext"/>). For the question of the current turn it calls
/// <c>provider</c> once, saves the result with the question and sends the history with the content of all turns in their places. Another
/// call of the same turn (for example after a tool approval) and every later turn use the saved entry and do not call <c>provider</c>
/// again. A question that already has an answer in the history but no entry (a conversation started before this layer was enabled) gets
/// an empty entry: content is never inserted retroactively before an answer that already exists.
/// </summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed class TurnContextChatClient(
    IChatClient innerClient,
    Func<TurnContextRequest, CancellationToken, ValueTask<IReadOnlyList<string>?>> provider) : DelegatingChatClient(innerClient)
{
    private readonly Func<TurnContextRequest, CancellationToken, ValueTask<IReadOnlyList<string>?>> _provider =
        provider ?? throw new ArgumentNullException(nameof(provider));

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var prepared = await PrepareAsync(messages, options, cancellationToken).ConfigureAwait(false);
        return await base.GetResponseAsync(prepared, options, cancellationToken).ConfigureAwait(false);
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var prepared = await PrepareAsync(messages, options, cancellationToken).ConfigureAwait(false);
        await foreach (var update in base.GetStreamingResponseAsync(prepared, options, cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    private async ValueTask<List<ChatMessage>> PrepareAsync(IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken ct)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var index = -1;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (TurnContext.IsQuestion(list[i]))
            {
                index = i;
                break;
            }
        }

        if (index >= 0 && !TurnContext.TryGet(list[index], out _))
        {
            var question = list[index];
            var answered = false;
            for (var i = index + 1; i < list.Count; i++)
            {
                answered |= list[i].Role == ChatRole.Assistant;
            }

            var texts = answered
                ? null
                : await _provider(new TurnContextRequest(question, [.. list.Where(static m => !TurnContext.IsGenerated(m))], options), ct).ConfigureAwait(false);
            TurnContext.Set(question, texts);
        }

        return TurnContext.Expand(list);
    }
}
