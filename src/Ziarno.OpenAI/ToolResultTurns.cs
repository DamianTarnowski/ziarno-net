using Microsoft.Extensions.AI;

namespace Ziarno.Providers;

/// <summary>
/// Applications also save a call, its result and the answer as one assistant message, or add the user's text to the message with the result.
/// The providers want the result right after its call and apart from other text, so such messages are split before the request is built.
/// </summary>
internal static class ToolResultTurns
{
    public static IEnumerable<ChatMessage> Separate(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.Tool || !message.Contents.Any(static c => c is FunctionResultContent))
            {
                yield return message;
                continue;
            }

            if (message.Role != ChatRole.Assistant)
            {
                yield return Results(message.Contents.OfType<FunctionResultContent>());
                if (message.Contents.Any(static c => c is not FunctionResultContent))
                {
                    yield return Part(message, message.Contents.Where(static c => c is not FunctionResultContent), first: true);
                }

                continue;
            }

            // Results of calls from earlier messages come first: nothing may stand between a call and its result.
            var earlier = new List<AIContent>();
            var parts = new List<(List<AIContent> Contents, List<AIContent> Results)>();
            foreach (var content in message.Contents)
            {
                if (content is FunctionResultContent result)
                {
                    var owner = parts.FindLastIndex(p => p.Contents.Any(c => c is FunctionCallContent call && call.CallId == result.CallId));
                    (owner < 0 ? earlier : parts[owner].Results).Add(result);
                    continue;
                }

                if (parts.Count == 0 || parts[^1].Results.Count > 0)
                {
                    parts.Add(([], []));
                }

                parts[^1].Contents.Add(content);
            }

            if (earlier.Count > 0)
            {
                yield return Results(earlier);
            }

            for (var i = 0; i < parts.Count; i++)
            {
                yield return Part(message, parts[i].Contents, first: i == 0);
                if (parts[i].Results.Count > 0)
                {
                    yield return Results(parts[i].Results);
                }
            }
        }
    }

    private static ChatMessage Results(IEnumerable<AIContent> results) => new(ChatRole.Tool, [.. results]);

    /// <summary>The recorded turn of the provider (<c>AdditionalProperties</c>) belongs to the first part; the provider compares it with the content anyway.</summary>
    private static ChatMessage Part(ChatMessage message, IEnumerable<AIContent> contents, bool first) => new(message.Role, [.. contents])
    {
        AuthorName = message.AuthorName,
        AdditionalProperties = first ? message.AdditionalProperties : null,
    };
}
