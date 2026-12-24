using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.Batch;

/// <summary>Single evaluation of batch metrics. Without the request history, input or output estimates must not be added.</summary>
internal static class BatchUsageAccounting
{
    private const string InvalidMetricsKey = "ziarno.internal.batch_invalid_metrics";
    private const string MetricPrefix = "ziarno.internal.batch_metric_";

    internal static BatchItemAccounting Prepare(ProviderBatchResult result, ModelRoute model, bool ambiguousIdentity = false)
    {
        var chargeability = !ambiguousIdentity && (result.Chargeability is BatchChargeability.NotChargeable or BatchChargeability.PotentiallyBillable)
            ? result.Chargeability : BatchChargeability.Unknown;
        var outcome = result.Response is null && result.Outcome == BatchItemOutcome.Succeeded ? BatchItemOutcome.Failed : result.Outcome;
        var succeeded = outcome == BatchItemOutcome.Succeeded && result.Response is not null;
        // A rejected response (for example a call cut off by the limit) was still generated and charged for.
        var billed = !succeeded && !ambiguousIdentity && chargeability == BatchChargeability.PotentiallyBillable && result.Error is { } error
            ? BilledUsage.Take(error) : null;
        var accounting = chargeability == BatchChargeability.NotChargeable
            ? new BatchAccounting(new UsageDetails(), UsageTokenSource.Unknown, succeeded ? 0m : null, model.Pricing?.Currency)
            : succeeded && !ambiguousIdentity
                ? Resolve(model.Pricing, BillingUsage(result.Response!), result.Response!.AdditionalProperties?.TryGetValue(InvalidMetricsKey, out var marker) == true && marker is true)
                : billed is not null ? Resolve(model.Pricing, billed) : Unknown(model.Pricing, result.Response?.Usage);
        var item = new BatchItemResult(result.CustomId, outcome, result.Response, result.Error)
        {
            Chargeability = chargeability,
            Cost = accounting.Cost,
        };
        if (result.Response is { } response)
        {
            var properties = response.AdditionalProperties ??= [];
            properties[ZiarnoKeys.Model] = model.ModelAlias;
            properties[ZiarnoKeys.Provider] = model.Provider;
            properties.Remove(ZiarnoKeys.Cost);
            properties.Remove(ZiarnoKeys.Currency);
            if (accounting.Cost is { } cost)
            {
                properties[ZiarnoKeys.Cost] = cost;
                if (accounting.Currency is { } currency) properties[ZiarnoKeys.Currency] = currency;
            }
        }
        return new(item, accounting);
    }

    internal static BatchAccounting Resolve(ModelPricing? pricing, UsageDetails? raw, bool invalid = false)
    {
        if (raw is null || invalid || !ValidCounts(raw)) return Unknown(pricing, raw);
        var input = raw.InputTokenCount;
        var output = raw.OutputTokenCount;
        var total = raw.TotalTokenCount;
        var cached = raw.CachedInputTokenCount ?? 0;
        var written = ModelPricing.CacheWriteTokens(raw);
        var reasoning = raw.ReasoningTokenCount ?? 0;
        if (!Sum(cached, written, out var inputMinimum)
            || !Sum(raw.InputAudioTokenCount ?? 0, raw.InputTextTokenCount ?? 0, out var modalInput)
            || !Sum(modalInput, Count(raw, ZiarnoKeys.ImageInputTokens), out modalInput)
            || !Sum(raw.OutputAudioTokenCount ?? 0, raw.OutputTextTokenCount ?? 0, out var modalOutput)
            || !Sum(modalOutput, Count(raw, ZiarnoKeys.ImageOutputTokens), out modalOutput)) return Unknown(pricing, raw);
        inputMinimum = Math.Max(Math.Max(inputMinimum, modalInput), Count(raw, "ziarno.internal.chat_known_input_tokens"));
        var outputMinimum = Math.Max(Math.Max(reasoning, modalOutput), Count(raw, "ziarno.internal.chat_known_output_tokens"));
        // A lower bound is not a complete cache breakdown. It must be neither lost nor reported as a full price.
        if (cached < Count(raw, "ziarno.internal.chat_known_cached_input_tokens")
            || written < Count(raw, "ziarno.internal.chat_known_cache_write_tokens")
            || ModelPricing.CacheWrite1hTokens(raw) < Count(raw, "ziarno.internal.chat_known_cache_write_1h_tokens")) return Unknown(pricing, raw);
        if (input is { } knownInput && knownInput < inputMinimum || output is { } knownOutput && knownOutput < outputMinimum)
            return Unknown(pricing, raw);

        if (input is null && output is { } suppliedOutput && total is { } totalForInput && totalForInput >= suppliedOutput)
            input = totalForInput - suppliedOutput;
        else if (output is null && input is { } suppliedInput && total is { } totalForOutput && totalForOutput >= suppliedInput)
            output = totalForOutput - suppliedInput;
        else if (input is null && output is null && total == 0 && inputMinimum == 0 && outputMinimum == 0)
            input = output = 0;

        if (input is null || output is null || input < inputMinimum || output < outputMinimum
            || !Sum(input.Value, output.Value, out var sum) || total is { } suppliedTotal && suppliedTotal != sum
            || !ValidCachedModalities(raw, input.Value, cached, written)
            || pricing?.HasModalityPrices == true && raw.InputTextTokenCount is not null && modalInput != input)
            return Unknown(pricing, raw);

        var billing = ChatUsageAccounting.Copy(raw);
        billing.InputTokenCount = input;
        billing.OutputTokenCount = output;
        return new(billing, UsageTokenSource.Provider, pricing?.CalculateBatch(billing), pricing?.Currency);
    }

    /// <summary>The parser may turn a number of the wrong type into null. Only an error marker is kept, never the response content.</summary>
    internal static void MarkInvalidMetrics(ChatResponse response, JsonElement body, bool anthropic)
    {
        if (!body.TryGetProperty("usage", out var raw)) return;
        if (!ValidRawMetrics(raw, anthropic))
        {
            (response.AdditionalProperties ??= [])[InvalidMetricsKey] = true;
            return;
        }
        if (raw.ValueKind != JsonValueKind.Object) return;
        // Counters only. The global parser and the public MEAI raw data stay unchanged; the pricing sees a more complete private breakdown.
        var input = Object(raw, "input_tokens_details");
        var output = Object(raw, "output_tokens_details");
        var cached = input.ValueKind == JsonValueKind.Object ? Object(input, "cached_tokens_details") : default;
        void Store(string name, long? value)
        {
            if (value is { } count) (response.AdditionalProperties ??= [])[MetricPrefix + name] = count;
        }
        Store("input_audio", Most(Read(input, "audio_tokens"), Read(raw, "input_audio_tokens")));
        Store("input_text", Most(Read(input, "text_tokens"), Read(raw, "input_text_tokens")));
        Store("input_image", Most(Read(input, "image_tokens"), Read(raw, "input_image_tokens")));
        Store("output_audio", Most(Read(output, "audio_tokens"), Read(raw, "output_audio_tokens")));
        Store("output_text", Most(Read(output, "text_tokens"), Read(raw, "output_text_tokens")));
        Store("output_image", Most(Read(output, "image_tokens"), Read(raw, "output_image_tokens")));
        Store("cached_audio", Most(Read(input, "cached_audio_tokens"), Read(cached, "audio_tokens")));
        Store("cached_image", Most(Read(input, "cached_image_tokens"), Read(cached, "image_tokens")));
        Store("reasoning", Most(Read(raw, "reasoning_tokens"), Most(Read(output, "reasoning_tokens"), Read(output, "thinking_tokens"))));
    }

    private static UsageDetails? BillingUsage(ChatResponse response)
    {
        if (response.Usage is null) return null;
        var copy = ChatUsageAccounting.Copy(response.Usage);
        long? Metric(string name) => response.AdditionalProperties?.TryGetValue(MetricPrefix + name, out var value) == true && value is long count ? count : null;
        copy.InputAudioTokenCount = Metric("input_audio") ?? copy.InputAudioTokenCount;
        copy.InputTextTokenCount = Metric("input_text") ?? copy.InputTextTokenCount;
        copy.OutputAudioTokenCount = Metric("output_audio") ?? copy.OutputAudioTokenCount;
        copy.OutputTextTokenCount = Metric("output_text") ?? copy.OutputTextTokenCount;
        copy.ReasoningTokenCount = Metric("reasoning") ?? copy.ReasoningTokenCount;
        void Additional(string name, string key)
        {
            if (Metric(name) is { } count) (copy.AdditionalCounts ??= [])[key] = count;
        }
        Additional("input_image", ZiarnoKeys.ImageInputTokens);
        Additional("output_image", ZiarnoKeys.ImageOutputTokens);
        Additional("cached_audio", ZiarnoKeys.CachedAudioInputTokens);
        Additional("cached_image", ZiarnoKeys.CachedImageInputTokens);
        return copy;
    }

    private static BatchAccounting Unknown(ModelPricing? pricing, UsageDetails? raw) =>
        new(ChatUsageAccounting.Copy(raw), UsageTokenSource.Unknown, null, pricing?.Currency);

    private static bool ValidCounts(UsageDetails usage)
    {
        long?[] counts = [usage.InputTokenCount, usage.OutputTokenCount, usage.TotalTokenCount, usage.CachedInputTokenCount,
            usage.ReasoningTokenCount, usage.InputAudioTokenCount, usage.InputTextTokenCount, usage.OutputAudioTokenCount, usage.OutputTextTokenCount];
        if (counts.Any(value => value is < 0)) return false;
        string[] keys = [ZiarnoKeys.CacheWriteTokens, ZiarnoKeys.CacheWrite1hTokens, ZiarnoKeys.CachedAudioInputTokens, ZiarnoKeys.CachedImageInputTokens,
            ZiarnoKeys.ImageInputTokens, ZiarnoKeys.ImageOutputTokens, ZiarnoKeys.AudioDurationMs, ZiarnoKeys.Characters, ZiarnoKeys.Images,
            "ziarno.internal.chat_known_input_tokens", "ziarno.internal.chat_known_output_tokens",
            "ziarno.internal.chat_known_cached_input_tokens", "ziarno.internal.chat_known_cache_write_tokens",
            "ziarno.internal.chat_known_cache_write_1h_tokens"];
        if (usage.AdditionalCounts is { } additional)
        {
            foreach (var key in keys)
                if (additional.TryGetValue(key, out var count) && count < 0) return false;
            if (ModelPricing.CacheWrite1hTokens(usage) > ModelPricing.CacheWriteTokens(usage)) return false;
        }
        return true;
    }

    private static bool ValidCachedModalities(UsageDetails usage, long input, long cached, long written)
    {
        var audio = Count(usage, ZiarnoKeys.CachedAudioInputTokens);
        var image = Count(usage, ZiarnoKeys.CachedImageInputTokens);
        if (audio > (usage.InputAudioTokenCount ?? 0) || image > Count(usage, ZiarnoKeys.ImageInputTokens)
            || !Sum(audio, image, out var total) || total > cached) return false;
        var text = usage.InputTextTokenCount ?? input - (usage.InputAudioTokenCount ?? 0) - Count(usage, ZiarnoKeys.ImageInputTokens);
        return Sum(cached - total, written, out var cachedAndWrittenText) && cachedAndWrittenText <= text;
    }

    private static bool ValidRawMetrics(JsonElement raw, bool anthropic)
    {
        if (raw.ValueKind == JsonValueKind.Null) return true;
        if (raw.ValueKind != JsonValueKind.Object) return false;
        string[] direct = ["input_tokens", "output_tokens", "total_tokens", "cache_read_input_tokens", "cache_creation_input_tokens",
            "input_audio_tokens", "input_text_tokens", "input_image_tokens", "output_audio_tokens", "output_text_tokens", "output_image_tokens", "reasoning_tokens"];
        if (!ValidFields(raw, direct)
            || !ValidDetails(raw, "input_tokens_details", ["cached_tokens", "cache_write_tokens", "audio_tokens", "image_tokens", "text_tokens", "cached_audio_tokens", "cached_image_tokens"])
            || !ValidDetails(raw, "output_tokens_details", ["reasoning_tokens", "thinking_tokens", "audio_tokens", "image_tokens", "text_tokens"])
            || !ValidDetails(raw, "cache_creation", ["ephemeral_5m_input_tokens", "ephemeral_1h_input_tokens"])) return false;
        var inputDetails = Object(raw, "input_tokens_details");
        var outputDetails = Object(raw, "output_tokens_details");
        if (inputDetails.ValueKind == JsonValueKind.Object && !ValidDetails(inputDetails, "cached_tokens_details", ["audio_tokens", "image_tokens", "text_tokens"])) return false;
        var input = Read(raw, "input_tokens");
        var output = Read(raw, "output_tokens");
        var cached = anthropic ? Read(raw, "cache_read_input_tokens") ?? 0 : Read(inputDetails, "cached_tokens") ?? 0;
        var written = anthropic ? Read(raw, "cache_creation_input_tokens") ?? 0 : Read(inputDetails, "cache_write_tokens") ?? 0;
        var creation = Object(raw, "cache_creation");
        if (!Sum(Read(creation, "ephemeral_5m_input_tokens") ?? 0, Read(creation, "ephemeral_1h_input_tokens") ?? 0, out var created)
            || anthropic && created > written) return false;
        if (!Sum(cached, written, out var cacheTotal)) return false;
        if (anthropic && input is { } fresh)
        {
            if (!Sum(fresh, cacheTotal, out var normalized)) return false;
            input = normalized;
        }
        if (!Sum(Math.Max(Read(inputDetails, "audio_tokens") ?? 0, Read(raw, "input_audio_tokens") ?? 0),
                Math.Max(Read(inputDetails, "image_tokens") ?? 0, Read(raw, "input_image_tokens") ?? 0), out var inputModal)
            || !Sum(inputModal, Math.Max(Read(inputDetails, "text_tokens") ?? 0, Read(raw, "input_text_tokens") ?? 0), out inputModal)
            || !Sum(Math.Max(Read(outputDetails, "audio_tokens") ?? 0, Read(raw, "output_audio_tokens") ?? 0),
                Math.Max(Read(outputDetails, "image_tokens") ?? 0, Read(raw, "output_image_tokens") ?? 0), out var outputModal)
            || !Sum(outputModal, Math.Max(Read(outputDetails, "text_tokens") ?? 0, Read(raw, "output_text_tokens") ?? 0), out outputModal)) return false;
        var reasoning = Math.Max(Read(raw, "reasoning_tokens") ?? 0,
            Math.Max(Read(outputDetails, "reasoning_tokens") ?? 0, Read(outputDetails, "thinking_tokens") ?? 0));
        var minimumInput = Math.Max(cacheTotal, inputModal);
        var minimumOutput = Math.Max(reasoning, outputModal);
        var total = Read(raw, "total_tokens");
        if (input is { } i && i < minimumInput || output is { } o && o < minimumOutput) return false;
        if (input is { } fullInput && output is { } fullOutput)
            return Sum(fullInput, fullOutput, out var sum) && (total is null || total == sum);
        if (input is { } suppliedInput && total is { } totalForOutput)
            return totalForOutput >= suppliedInput && totalForOutput - suppliedInput >= minimumOutput;
        if (output is { } suppliedOutput && total is { } totalForInput)
            return totalForInput >= suppliedOutput && totalForInput - suppliedOutput >= minimumInput;
        return total != 0 || minimumInput == 0 && minimumOutput == 0;
    }

    private static bool ValidFields(JsonElement value, IReadOnlyList<string> names) => names.All(name =>
        !value.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null
        || field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var number) && number >= 0);

    private static bool ValidDetails(JsonElement value, string name, IReadOnlyList<string> names) =>
        !value.TryGetProperty(name, out var details) || details.ValueKind == JsonValueKind.Null
        || details.ValueKind == JsonValueKind.Object && ValidFields(details, names);

    private static JsonElement Object(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Object ? field : default;

    private static long? Read(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var number) ? number : null;

    private static long Count(UsageDetails usage, string key) => usage.AdditionalCounts?.GetValueOrDefault(key) ?? 0;
    private static long? Most(long? left, long? right) => left is not null || right is not null ? Math.Max(left ?? 0, right ?? 0) : null;
    private static bool Sum(long left, long right, out long value)
    {
        if (right > long.MaxValue - left) { value = 0; return false; }
        value = left + right;
        return true;
    }
}

internal readonly record struct BatchAccounting(UsageDetails Usage, UsageTokenSource TokenSource, decimal? Cost, string? Currency);
internal sealed record BatchItemAccounting(BatchItemResult Item, BatchAccounting Billing)
{
    internal bool HasUnknownCost => Item.Chargeability != BatchChargeability.NotChargeable && Item.Cost is null;
}
