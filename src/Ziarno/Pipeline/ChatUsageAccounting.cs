using System.Buffers;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Ziarno.Pipeline;

/// <summary>Settlement of a successful chat call; it never fills in the nullable usage returned to the application.</summary>
internal static class ChatUsageAccounting
{
    // Private metadata of the MODEL. The public Cost/Currency is set only by the total of the whole call.
    internal const string MetadataKey = "ziarno.internal.chat_accounting";

    internal static bool Applies(ModelRoute model) => string.Equals(model.ProviderType, "OpenAI", StringComparison.OrdinalIgnoreCase)
        || string.Equals(model.ProviderType, "AzureOpenAI", StringComparison.OrdinalIgnoreCase)
        || string.Equals(model.ProviderType, "Anthropic", StringComparison.OrdinalIgnoreCase)
        || string.Equals(model.ProviderType, "Vertex", StringComparison.OrdinalIgnoreCase)
        || string.Equals(model.ProviderType, "GeminiApi", StringComparison.OrdinalIgnoreCase)
        || string.Equals(model.ProviderType, "OpenAICompatible", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A finished answer whose price needs a token counter that the provider did not report, so the price list alone would give zero for it. False
    /// without a price, and for usage without tokens that is priced by another unit or by the provider itself.
    /// </summary>
    internal static bool LacksCounters(ModelPricing? pricing, UsageDetails? usage) => pricing is not null
        && (usage?.InputTokenCount is >= 0, usage?.OutputTokenCount is >= 0) switch
        {
            (true, true) => false,
            (false, false) => pricing.Calculate(usage) == 0m,
            _ => true,
        };

    internal static ChatAccounting Resolve(ModelRoute model, UsageDetails? raw, long estimatedInput, long reservedOutput,
        bool useConfiguredPricing = false)
    {
        var cached = NonNegative(raw?.CachedInputTokenCount) ?? 0;
        cached = Math.Max(cached, Additional(raw, "ziarno.internal.chat_known_cached_input_tokens"));
        var written = NonNegative(ModelPricing.CacheWriteTokens(raw)) ?? 0;
        written = Math.Max(written, Additional(raw, "ziarno.internal.chat_known_cache_write_tokens"));
        var written1h = NonNegative(ModelPricing.CacheWrite1hTokens(raw)) ?? 0;
        written1h = Math.Max(written1h, Additional(raw, "ziarno.internal.chat_known_cache_write_1h_tokens"));
        written = Math.Max(written, written1h);
        var reasoning = NonNegative(raw?.ReasoningTokenCount) ?? 0;
        var inputMinimum = Sum(cached, written, out var inputOverflow);
        var modalInput = Sum(NonNegative(raw?.InputAudioTokenCount) ?? 0, NonNegative(raw?.InputTextTokenCount) ?? 0, out var modalInputOverflow);
        modalInput = Sum(modalInput, Additional(raw, ZiarnoKeys.ImageInputTokens), out var imageInputOverflow);
        inputMinimum = Math.Max(inputMinimum, modalInput);
        inputMinimum = Math.Max(inputMinimum, Additional(raw, "ziarno.internal.chat_known_input_tokens"));
        inputOverflow |= modalInputOverflow || imageInputOverflow;
        var outputMinimum = Sum(NonNegative(raw?.OutputAudioTokenCount) ?? 0, NonNegative(raw?.OutputTextTokenCount) ?? 0, out var outputOverflow);
        outputMinimum = Sum(outputMinimum, Additional(raw, ZiarnoKeys.ImageOutputTokens), out var imageOutputOverflow);
        outputMinimum = Math.Max(outputMinimum, reasoning);
        outputMinimum = Math.Max(outputMinimum, Additional(raw, "ziarno.internal.chat_known_output_tokens"));
        outputOverflow |= imageOutputOverflow;
        var minimum = Sum(inputMinimum, outputMinimum, out var minimumOverflow);
        var input = NonNegative(raw?.InputTokenCount);
        var output = NonNegative(raw?.OutputTokenCount);
        var total = NonNegative(raw?.TotalTokenCount);
        if (input is { } reportedInput && reportedInput < inputMinimum || inputOverflow) input = null;
        if (output is { } reportedOutput && reportedOutput < outputMinimum || outputOverflow) output = null;
        var inputConfirmed = input is not null;
        UsageTokenSource source;
        if (input is not null && output is not null)
        {
            source = UsageTokenSource.Provider;
        }
        else if (input is { } knownInput)
        {
            if (!outputOverflow && total is { } totalForOutput && totalForOutput >= knownInput && totalForOutput - knownInput >= outputMinimum)
            {
                output = totalForOutput - knownInput;
                source = UsageTokenSource.Provider;
            }
            else
            {
                output = Math.Max(Math.Max(0, reservedOutput), outputMinimum);
                source = UsageTokenSource.Mixed;
            }
        }
        else if (output is { } knownOutput)
        {
            if (!inputOverflow && total is { } totalForInput && totalForInput >= knownOutput && totalForInput - knownOutput >= inputMinimum)
            {
                input = totalForInput - knownOutput;
                inputConfirmed = true;
                source = UsageTokenSource.Provider;
            }
            else
            {
                input = Math.Max(Math.Max(0, estimatedInput), inputMinimum);
                source = UsageTokenSource.Mixed;
            }
        }
        else if (!inputOverflow && !outputOverflow && !minimumOverflow && total is { } totalForSplit && totalForSplit >= minimum)
        {
            // The total is known, the proportion is not. Do not reserve 2048 output tokens for a whole Total=122.
            input = Math.Clamp(estimatedInput, inputMinimum, totalForSplit - outputMinimum);
            output = totalForSplit - input.Value;
            source = totalForSplit == 0 ? UsageTokenSource.Provider : UsageTokenSource.Estimate;
        }
        else
        {
            input = Math.Max(Math.Max(0, estimatedInput), inputMinimum);
            output = Math.Max(Math.Max(0, reservedOutput), outputMinimum);
            source = UsageTokenSource.Estimate;
        }

        // Metadata that cannot be represented must not overflow the bill. The raw result stays unchanged.
        cached = Math.Min(cached, input!.Value);
        written = Math.Min(written, input.Value - cached);
        written1h = Math.Min(written1h, written);
        var billingUsage = Copy(raw);
        // The gateway cost is settled by the observer after it is matched with a specific HTTP attempt.
        if (useConfiguredPricing) billingUsage.AdditionalCounts?.Remove(ZiarnoKeys.ProviderCostNanos);
        billingUsage.InputTokenCount = input;
        billingUsage.CachedInputTokenCount = cached;
        billingUsage.OutputTokenCount = output;
        billingUsage.ReasoningTokenCount = reasoning;
        if (written > 0 || billingUsage.AdditionalCounts?.ContainsKey(ZiarnoKeys.CacheWriteTokens) == true)
            (billingUsage.AdditionalCounts ??= [])[ZiarnoKeys.CacheWriteTokens] = written;
        if (written1h > 0 || billingUsage.AdditionalCounts?.ContainsKey(ZiarnoKeys.CacheWrite1hTokens) == true)
            (billingUsage.AdditionalCounts ??= [])[ZiarnoKeys.CacheWrite1hTokens] = written1h;
        return new(model.ModelAlias, model.Provider, input.Value, cached, written, output!.Value, reasoning,
            source, model.Pricing?.Calculate(billingUsage), model.Pricing?.Currency, inputConfirmed, billingUsage);
    }

    /// <summary>
    /// The input and output of an interrupted answer that the reported total tells: exactly when the provider names one of them, otherwise the
    /// estimated input is taken out of the total. No counter falls below what is known about it, also when it was reported after the total.
    /// </summary>
    internal static void SplitTotal(UsageDetails usage, long estimatedInput)
    {
        if (usage.TotalTokenCount is not > 0)
        {
            return;
        }

        var total = usage.TotalTokenCount.Value;
        var knownOutput = Math.Max(usage.ReasoningTokenCount ?? 0, Additional(usage, "ziarno.internal.chat_known_output_tokens"));
        if (usage.InputTokenCount is not > 0)
        {
            usage.InputTokenCount = Math.Max(
                Additional(usage, "ziarno.internal.chat_known_input_tokens"),
                usage.OutputTokenCount is { } output
                    ? Math.Max(0, total - Math.Max(0, output))
                    : Math.Clamp(estimatedInput, 0, Math.Max(0, total - knownOutput)));
        }

        usage.OutputTokenCount ??= Math.Max(knownOutput, total - usage.InputTokenCount!.Value);
    }

    internal static void Stamp(AdditionalPropertiesDictionary properties, ChatAccounting value)
    {
        // Utf8JsonWriter and JsonElement: no reflection-based serialization of an unknown object, also under Native AOT.
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            var usage = value.ToUsage();
            writer.WriteStartObject();
            writer.WriteString("model", value.Model);
            writer.WriteString("provider", value.Provider);
            writer.WriteNumber("input", value.Input);
            writer.WriteNumber("cached", value.Cached);
            writer.WriteNumber("written", value.Written);
            writer.WriteNumber("output", value.Output);
            writer.WriteNumber("reasoning", value.Reasoning);
            writer.WriteNumber("source", (int)value.Source);
            if (value.Cost is { } cost) writer.WriteNumber("cost", cost); else writer.WriteNull("cost");
            writer.WriteString("currency", value.Currency);
            Optional(writer, "total", usage.TotalTokenCount);
            Optional(writer, "input_audio", usage.InputAudioTokenCount);
            Optional(writer, "output_audio", usage.OutputAudioTokenCount);
            Optional(writer, "input_text", usage.InputTextTokenCount);
            Optional(writer, "output_text", usage.OutputTextTokenCount);
            if (usage.AdditionalCounts is { } counts)
            {
                writer.WriteStartObject("additional");
                foreach (var (key, count) in counts) writer.WriteNumber(key, count);
                writer.WriteEndObject();
            }
            else writer.WriteNull("additional");
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        properties[MetadataKey] = document.RootElement.Clone();
    }

    internal static bool TryRead(AdditionalPropertiesDictionary? properties, string model, string provider, out ChatAccounting value)
    {
        value = default;
        if (properties?.TryGetValue(MetadataKey, out var metadata) != true || metadata is not JsonElement { ValueKind: JsonValueKind.Object } json
            || !json.TryGetProperty("model", out var alias) || alias.ValueKind != JsonValueKind.String || alias.GetString() != model
            || !json.TryGetProperty("provider", out var origin) || origin.ValueKind != JsonValueKind.String || origin.GetString() != provider
            || !Count(json, "input", out var input) || !Count(json, "cached", out var cached) || !Count(json, "written", out var written)
            || !Count(json, "output", out var output) || !Count(json, "reasoning", out var reasoning)
            || cached > input || written > input - cached || reasoning > output
            || !json.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.Number || !source.TryGetInt32(out var sourceNumber)
            || sourceNumber is < (int)UsageTokenSource.Provider or > (int)UsageTokenSource.Mixed
            || !json.TryGetProperty("cost", out var amount) || !json.TryGetProperty("currency", out var currency)
            || currency.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) return false;
        decimal? cost = null;
        if (amount.ValueKind != JsonValueKind.Null)
        {
            if (amount.ValueKind != JsonValueKind.Number || !amount.TryGetDecimal(out var knownCost) || knownCost < 0) return false;
            cost = knownCost;
        }
        if (!Optional(json, "total", out var total) || !Optional(json, "input_audio", out var inputAudio)
            || !Optional(json, "output_audio", out var outputAudio) || !Optional(json, "input_text", out var inputText)
            || !Optional(json, "output_text", out var outputText) || !json.TryGetProperty("additional", out var additional)) return false;
        var billingUsage = new UsageDetails
        {
            InputTokenCount = input, CachedInputTokenCount = cached, OutputTokenCount = output, ReasoningTokenCount = reasoning,
            TotalTokenCount = total, InputAudioTokenCount = inputAudio, OutputAudioTokenCount = outputAudio,
            InputTextTokenCount = inputText, OutputTextTokenCount = outputText,
        };
        if (additional.ValueKind != JsonValueKind.Null)
        {
            if (additional.ValueKind != JsonValueKind.Object) return false;
            billingUsage.AdditionalCounts = [];
            foreach (var property in additional.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt64(out var count)) return false;
                billingUsage.AdditionalCounts[property.Name] = count;
            }

            if (billingUsage.AdditionalCounts.TryGetValue(ZiarnoKeys.CacheWrite1hTokens, out var write1h)
                && (write1h < 0 || write1h > written)) return false;
        }
        value = new(model, provider, input, cached, written, output, reasoning, (UsageTokenSource)sourceNumber,
            cost, currency.GetString(), false, billingUsage);
        return true;
    }

    internal static UsageDetails Copy(UsageDetails? value)
    {
        var copy = new UsageDetails();
        if (value is null) return copy;
        copy.Add(value);
        if (value.AdditionalCounts is { } counts)
        {
            copy.AdditionalCounts = new AdditionalPropertiesDictionary<long>();
            foreach (var (key, count) in counts) copy.AdditionalCounts[key] = count;
        }
        return copy;
    }

    internal static UsageDetails UsingTariff(UsageDetails value, bool gateway)
    {
        if (!gateway || value.AdditionalCounts?.ContainsKey(ZiarnoKeys.ProviderCostNanos) != true) return value;
        var copy = Copy(value);
        copy.AdditionalCounts?.Remove(ZiarnoKeys.ProviderCostNanos);
        return copy;
    }

    private static void Optional(Utf8JsonWriter writer, string name, long? count)
    {
        if (count is { } value) writer.WriteNumber(name, value); else writer.WriteNull(name);
    }

    private static bool Optional(JsonElement json, string name, out long? count)
    {
        count = null;
        if (!json.TryGetProperty(name, out var field)) return false;
        if (field.ValueKind == JsonValueKind.Null) return true;
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out var value)) return false;
        count = value;
        return true;
    }

    private static bool Count(JsonElement json, string name, out long value)
    {
        value = 0;
        return json.TryGetProperty(name, out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt64(out value) && value >= 0;
    }

    private static long? NonNegative(long? value) => value is >= 0 ? value : null;

    private static long Additional(UsageDetails? usage, string key) =>
        usage?.AdditionalCounts?.TryGetValue(key, out var value) == true ? Math.Max(0, value) : 0;

    private static long Sum(long left, long right, out bool overflow)
    {
        overflow = right > long.MaxValue - left;
        return overflow ? long.MaxValue : left + right;
    }
}

internal readonly record struct ChatAccounting(string Model, string Provider, long Input, long Cached, long Written, long Output,
    long Reasoning, UsageTokenSource Source, decimal? Cost, string? Currency, bool InputConfirmed)
{
    private readonly UsageDetails? _usage;

    internal ChatAccounting(string model, string provider, long input, long cached, long written, long output, long reasoning,
        UsageTokenSource source, decimal? cost, string? currency, bool inputConfirmed, UsageDetails usage)
        : this(model, provider, input, cached, written, output, reasoning, source, cost, currency, inputConfirmed) => _usage = usage;

    internal long CacheWrite1h => Math.Max(0, ModelPricing.CacheWrite1hTokens(_usage));

    internal UsageDetails ToUsage() => ChatUsageAccounting.Copy(_usage);
}
