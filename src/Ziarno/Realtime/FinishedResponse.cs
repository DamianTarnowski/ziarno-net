using Microsoft.Extensions.AI;

namespace Ziarno;

/// <summary>
/// A finished response that a provider session hands over ahead of the messages that come out together with it. Calls, items and the ends of
/// the text and audio have to come before <c>ResponseDone</c>, but the session accounting must have the bill and the decision about the
/// limits first: the application may stop reading at any of them. This file is compiled into every assembly that
/// needs it; the message never leaves the Ziarno session.
/// </summary>
internal static class FinishedResponse
{
    private static readonly RealtimeServerMessageType Type = new("ziarno.response_finished");

    /// <summary>The batch with the announcement in front of it when anything precedes the end of the response, otherwise the batch itself.</summary>
    public static IEnumerable<RealtimeServerMessage> Announce(IReadOnlyList<RealtimeServerMessage> batch) =>
        batch.Skip(1).FirstOrDefault(m => m.Type == RealtimeServerMessageType.ResponseDone) is { } done
            ? batch.Prepend(new RealtimeServerMessage { Type = Type, RawRepresentation = done })
            : batch;

    /// <summary>The <c>ResponseDone</c> that this message announces; null for any other message.</summary>
    public static RealtimeServerMessage? In(RealtimeServerMessage message) =>
        message.Type == Type ? message.RawRepresentation as RealtimeServerMessage : null;
}

/// <summary>
/// Messages that a closed provider session has received and nobody has read: they may carry paid usage. The Gemini Live session reports them,
/// because the usage of an interrupted answer comes only with the end of that answer; in OpenAI the cost always comes first out of its frame, so nothing
/// is left once the conversation runs. The stream is not read again, because the session of another provider could replay the whole conversation or never end.
/// </summary>
internal static class UnreadMessages
{
    public const string Key = "ziarno.unread_messages";

    public static IReadOnlyList<RealtimeServerMessage> TakeFrom(IRealtimeClientSession closed) =>
        closed.GetService(typeof(Func<IReadOnlyList<RealtimeServerMessage>>), Key) is Func<IReadOnlyList<RealtimeServerMessage>> take ? take() : [];
}
