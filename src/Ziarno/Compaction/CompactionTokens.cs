using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Compaction;

/// <summary>
/// Deterministic token estimate for conversation compaction, without the provider's tokenizer: the same text always gives the same result
/// in every instance and with every provider, so the cut points do not depend on the model that happens to answer (failover, hedging). It
/// counts the visible content: text, reasoning in text, tool calls (name + JSON arguments), tool results, the text of text files; an image or another file
/// counts as the constant <see cref="MediaTokens"/>. It skips provider state in <c>AdditionalProperties</c> (encrypted reasoning, signatures), because
/// its length in characters says nothing about tokens. Claude's hidden reasoning is counted from the counter stored with the message
/// (<see cref="ZiarnoKeys.ReasoningTokens"/>), because these models keep it in the context of all later turns, and so are the results of its
/// web search (<see cref="ZiarnoKeys.ServerToolResultTokens"/>). This is the only estimate
/// used in compaction (cut plan and description).
/// <para>Text is counted with a fixed GPT profile of the token counter (tokens per English and Polish letter, Polish character, digit,
/// punctuation, space; measured on o200k_base), not with a tokenizer or calibration, so the result does not depend on the model, on a
/// registered tokenizer or on usage. Measured error against gpt-6-luna: 4.3% on Polish tutoring messages (10.7% with "characters / 2.4")
/// and 5% on English ones (102%). Changing the profile moves the cuts of existing conversations once (one summary and one cache miss per
/// conversation).</para>
/// </summary>
public static class CompactionTokens
{
    /// <summary>
    /// Average number of characters per token in a Polish tutoring conversation with mathematics (measured on gpt-6-luna input tokens: 2.41),
    /// for rough conversions of thresholds. <see cref="Estimate(string?)"/> does not divide by this value; it uses the GPT profile by kind of
    /// character (English text has about 4.7 characters per token, a Polish chat about 2).
    /// </summary>
    public const double CharsPerToken = 2.4;

    /// <summary>Overhead of one message (role, separators in the provider's conversation template).</summary>
    public const int MessageOverheadTokens = 4;

    /// <summary>An image, file or other binary content: a constant estimate (a medium-resolution image takes several hundred tokens at OpenAI and Gemini).</summary>
    public const int MediaTokens = 800;

    // A fixed GPT profile without a tokenizer or calibration: deterministic and independent of the model that answers.
    private static readonly Tokens.TokenEstimator Text = new(Tokens.TokenProfile.OpenAI, tokenizer: null, calibrate: false);

    /// <summary>Token estimate of a text.</summary>
    public static long Estimate(string? text) => Text.EstimateText(text);

    /// <summary>Token estimate of a single message.</summary>
    public static long Estimate(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        long tokens = 0;
        long media = 0;
        long reasoningText = 0;
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent text:
                    tokens += Estimate(text.Text);
                    break;
                case TextReasoningContent reasoning:
                    reasoningText += Estimate(reasoning.Text);
                    break;
                case FunctionCallContent call:
                    tokens += Estimate(call.Name) + Estimate(ZiarnoJson.SerializeArguments(call.Arguments));
                    break;
                case FunctionResultContent result:
                    // An image or file from a tool: do not count its base64 length.
                    switch (ZiarnoJson.RestoreToolResult(result.Result))
                    {
                        case AIContent part and not TextContent:
                            media += File(part);
                            break;
                        case IEnumerable<AIContent> parts:
                            foreach (var part in parts)
                            {
                                if (part is TextContent text)
                                {
                                    tokens += Estimate(text.Text);
                                }
                                else
                                {
                                    media += File(part);
                                }
                            }

                            break;
                        case var value:
                            tokens += Estimate(ZiarnoJson.ToolResultToString(value));
                            break;
                    }

                    break;
                case DataContent or UriContent or HostedFileContent:
                    media += File(content);
                    break;
            }
        }

        return MessageOverheadTokens + tokens + media + Math.Max(reasoningText, KeptReasoning(message)) + ServerToolResults(message);

        // The provider inserts the whole text of a text file, so it is not a constant.
        static long File(AIContent file) => file is DataContent data && ZiarnoJson.TextOf(data) is { } text ? Estimate(text) : MediaTokens;
    }

    /// <summary>
    /// Reasoning tokens that the provider keeps in the context of later turns, from the counter stored with the message
    /// (<see cref="ZiarnoKeys.ReasoningTokens"/>); 0 without a counter. Works also after the message was saved to JSON.
    /// </summary>
    internal static long KeptReasoning(ChatMessage message) => Counter(message, ZiarnoKeys.ReasoningTokens);

    /// <summary>Estimated tokens of the results of the provider's own tools (web search) that go back with the message (<see cref="ZiarnoKeys.ServerToolResultTokens"/>).</summary>
    internal static long ServerToolResults(ChatMessage message) => Counter(message, ZiarnoKeys.ServerToolResultTokens);

    private static long Counter(ChatMessage message, string key) =>
        message.AdditionalProperties?.TryGetValue(key, out var value) != true ? 0 : value switch
        {
            long count => Math.Max(0, count),
            int count => Math.Max(0, count),
            JsonElement { ValueKind: JsonValueKind.Number } json when json.TryGetInt64(out var count) => Math.Max(0, count),
            _ => 0,
        };

    /// <summary>Token estimate of a list of messages.</summary>
    public static long Estimate(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return messages.Sum(Estimate);
    }
}
