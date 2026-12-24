using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Ziarno.Pipeline;

/// <summary>
/// Sets the model and the route's default parameters (deployment, reasoning with its lower bound, token limit, task instructions) and marks
/// the response with the model alias and provider name, which cost tracking and failover rely on.
/// </summary>
internal sealed class ModelDefaultsChatClient(IChatClient innerClient, ModelRoute route) : DelegatingChatClient(innerClient)
{
    /// <summary>Up to how many characters of instructions a single-use prompt is sent without a cache write: below about 1024 tokens there is nothing to read anyway.</summary>
    private const int MaxSingleUseInstructions = 3000;

    public ModelRoute Route => route;

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ChatResponse response;
        try
        {
            response = await base.GetResponseAsync(messages, Apply(options, route), cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException ex)
        {
            Fill(ex);
            throw;
        }

        Stamp(response.AdditionalProperties ??= []);
        return response;
    }

    /// <summary>Alias, provider and model of the route in an error, also for errors from this model's layers (budget, round timeout, missing credentials).</summary>
    private void Fill(LlmException error) => error.FillModel(route.ModelAlias, route.Provider, route.ModelId);

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var first = true;
        await using var updates = base.GetStreamingResponseAsync(messages, Apply(options, route), cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            ChatResponseUpdate update;
            try
            {
                if (!await updates.MoveNextAsync().ConfigureAwait(false))
                {
                    break;
                }

                update = updates.Current;
            }
            catch (LlmException ex)
            {
                Fill(ex);
                throw;
            }

            if (first || update.FinishReason is not null || update.Contents.Any(c => c is UsageContent))
            {
                Stamp(update.AdditionalProperties ??= []);
                first = false;
            }

            yield return update;
        }
    }

    internal static ChatOptions Apply(ChatOptions? options, ModelRoute route)
    {
        var result = options?.Clone() ?? new ChatOptions();
        result.ModelId = route.ModelId;

        ReasoningEffort? callerParsedEffort = null;
        if (result.Reasoning?.Effort is null
            && result.AdditionalProperties is not null
            && result.AdditionalProperties.TryGetValue(ZiarnoKeys.Effort, out var callerEffortValue)
            && ZiarnoKeys.AsText(callerEffortValue) is { } callerRawEffortText
            && ReasoningLevels.TryParse(callerRawEffortText, out var parsedRawEffort))
        {
            callerParsedEffort = parsedRawEffort;
        }

        var effort = result.Reasoning?.Effort ?? callerParsedEffort ?? route.Reasoning;
        if (effort is { } requested && route.MinReasoning is { } minimum && requested < minimum)
        {
            effort = minimum;
        }

        if (effort is not null)
        {
            result.Reasoning ??= new ReasoningOptions();
            result.Reasoning.Effort = effort;
        }

        // Raw level from the options or the route: the model's MinReasoning lower bound always applies.
        var callerSetEffort = options?.Reasoning?.Effort is not null
            || HasNonBlankValue(options?.AdditionalProperties, ZiarnoKeys.Effort);
        if (route.MinEffort is { } minEffort)
        {
            (result.AdditionalProperties ??= [])[ZiarnoKeys.Effort] = minEffort;
        }
        else if (!callerSetEffort && route.Effort is { } rawEffort)
        {
            (result.AdditionalProperties ??= [])[ZiarnoKeys.Effort] = rawEffort;
        }
        else if (route.MinReasoning is { } minReasoning
            && result.AdditionalProperties is not null
            && result.AdditionalProperties.TryGetValue(ZiarnoKeys.Effort, out var callerRaw)
            && ZiarnoKeys.AsText(callerRaw) is { } callerEffortText
            && ReasoningLevels.TryParse(callerEffortText, out var parsedCallerEffort)
            && parsedCallerEffort is { } callerEffort
            && callerEffort < minReasoning)
        {
            result.AdditionalProperties.Remove(ZiarnoKeys.Effort);
            result.Reasoning ??= new ReasoningOptions();
            result.Reasoning.Effort = minReasoning;
        }

        // Verbosity, reasoning context and speed mode: the value from code (ChatOptions) takes precedence.
        if (route.Verbosity is { } verbosity && !HasNonBlankValue(result.AdditionalProperties, ZiarnoKeys.Verbosity))
        {
            (result.AdditionalProperties ??= [])[ZiarnoKeys.Verbosity] = verbosity;
        }

        if (route.ReasoningContext is { } context && !HasNonBlankValue(result.AdditionalProperties, ZiarnoKeys.ReasoningContext))
        {
            (result.AdditionalProperties ??= [])[ZiarnoKeys.ReasoningContext] = context;
        }

        if (route.Speed is { } speed && !HasNonBlankValue(result.AdditionalProperties, ZiarnoKeys.Speed))
        {
            (result.AdditionalProperties ??= [])[ZiarnoKeys.Speed] = speed;
        }

        // Strict mode of the task's tools: the value from code takes precedence; without a task setting the options stay unchanged.
        if (route.StrictTools is { } strictTools && !HasNonBlankValue(result.AdditionalProperties, ZiarnoKeys.StrictTools))
        {
            (result.AdditionalProperties ??= [])[ZiarnoKeys.StrictTools] = strictTools;
        }

        // Prompt cache lifetime and the rolling cache point of the task's conversation history: the value from code takes precedence.
        if (route.PromptCacheTtl is { Length: > 0 } cacheTtl && !HasNonBlankValue(result.AdditionalProperties, ZiarnoKeys.PromptCacheTtl))
        {
            (result.AdditionalProperties ??= [])[ZiarnoKeys.PromptCacheTtl] = cacheTtl;
        }

        if (route.CacheConversationPrefix is { } cacheConversationPrefix && !HasNonBlankValue(result.AdditionalProperties, ZiarnoKeys.CacheConversationPrefix))
        {
            (result.AdditionalProperties ??= [])[ZiarnoKeys.CacheConversationPrefix] = cacheConversationPrefix;
        }

        result.MaxOutputTokens ??= route.MaxOutputTokens;
        result.Temperature ??= route.Temperature;
        if (route.Instructions is { Length: > 0 } taskInstructions)
        {
            result.Instructions = result.Instructions is { Length: > 0 } own
                ? taskInstructions + Environment.NewLine + Environment.NewLine + own
                : taskInstructions;
        }

        // After merging the instructions: long instructions (providers write the cache from 1024 tokens) are still worth reading from the cache.
        if (result.AdditionalProperties?.GetValueOrDefault(ZiarnoKeys.SingleUsePrompt) is true
            && !HasNonBlankValue(result.AdditionalProperties, ZiarnoKeys.PromptCacheTtl)
            && result.Tools is not { Count: > 0 } && (result.Instructions?.Length ?? 0) <= MaxSingleUseInstructions)
        {
            result.AdditionalProperties[ZiarnoKeys.PromptCacheTtl] = "off";
        }

        return result;
    }

    private static bool HasNonBlankValue(AdditionalPropertiesDictionary? properties, string key) =>
        properties is not null
        && properties.TryGetValue(key, out var value)
        && !string.IsNullOrWhiteSpace(value?.ToString());

    private void Stamp(AdditionalPropertiesDictionary properties)
    {
        properties[ZiarnoKeys.Model] = route.ModelAlias;
        properties[ZiarnoKeys.Provider] = route.Provider;
    }
}
