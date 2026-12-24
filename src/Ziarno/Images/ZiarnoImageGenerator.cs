using System.Diagnostics;
using System.Drawing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Budgets;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.Images;

/// <summary>
/// Generator of an image task: task settings merged with code, model order based on health (models without credentials are skipped,
/// models with an open circuit breaker go last), skipping of models that cannot satisfy the request (editing, mask, transparent
/// background, format), failover of the whole request to the next model (images of one call always come from one model), retries as in
/// chat (after a timeout with a fallback available, the next model is tried immediately), the task timeout, the budget (reservation of
/// an estimate, settlement from the record), a usage record with the cost and an OpenTelemetry trace. When more images are requested
/// than the provider returns at once, several requests are sent in sequence.
/// </summary>
internal sealed partial class ZiarnoImageGenerator(
    ImageTaskRoute route,
    Func<ImageModelRoute, IImageGenerator> providerGenerator,
    Func<ImageModelRoute, ImageCapabilities> capabilities,
    ModelHealth health,
    UsageReporter reporter,
    RetryOptions retry,
    ILlmBudget? budget,
    BudgetSubject? defaultPayer,
    bool requirePayer,
    bool telemetry,
    TimeProvider time,
    ILogger logger) : IImageGenerator
{
    private readonly ImageGeneratorMetadata _metadata = new("ziarno", null, route.Primary.ModelId);

    public async Task<ImageGenerationResponse> GenerateAsync(
        ImageGenerationRequest request, ImageGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var spec = Spec.From(route, request, options);
        var order = Order();
        var eligible = order.Where(c => Fits(c, spec, out _)).ToList();
        if (eligible.Count == 0)
        {
            Fits(order[0], spec, out var reason);
            // A model that would fit but has no credentials; without this the message would only mention what the fallback model lacks.
            var unconfigured = route.Candidates.Where(c => !order.Contains(c) && Fits(c, spec, out _)).Select(c => c.ModelAlias).ToList();
            throw new NotSupportedException($"Ziarno: image task '{route.Task}': no model can satisfy the request: {reason}" +
                (unconfigured.Count == 0 ? "." : $" (would fit: {string.Join(", ", unconfigured)}, but credentials are missing)."));
        }

        var operation = spec.Edit ? "image-edit" : "image-generation";
        LlmException? last = null;
        for (var i = 0; i < eligible.Count; i++)
        {
            var model = eligible[i];
            var started = time.GetTimestamp();
            using var activity = telemetry ? ZiarnoTelemetry.StartCall(operation.Replace('-', '_'), model.Provider, model.ModelId) : null;
            BudgetReservation? reservation = null;
            UsageDetails? paid = null;
            decimal settled = 0;
            var recorded = false;
            try
            {
                // Inside the try: exceeding the budget on an expensive model fails over to a cheaper fallback (as in chat and speech).
                reservation = await ReserveAsync(model, spec, cancellationToken).ConfigureAwait(false);
                var caps = capabilities(model);
                var generator = providerGenerator(model);
                var contents = new List<AIContent>();
                string? revised = null;
                while (contents.Count < spec.Count)
                {
                    var batch = Math.Min(spec.Count - contents.Count, Math.Max(caps.MaxImagesPerRequest, 1));
                    var providerOptions = spec.Options(model, caps, batch);
                    var providerRequest = new ImageGenerationRequest(spec.Prompt, spec.Edit ? spec.Originals : null);
                    // After the first paid request, a timeout is retried on the same model (as if there were no fallback):
                    // failover would generate all images again and the ones already paid for would be lost as abandoned.
                    var response = await WithRetriesAsync(
                        c => generator.GenerateAsync(providerRequest, providerOptions, c), paid is null && i < eligible.Count - 1, cancellationToken,
                        billed => paid = Add(paid, billed, images: 0)).ConfigureAwait(false);
                    var images = response.Contents.OfType<DataContent>().Where(d => d.Data.Length > 0).ToList();
                    if (response.Usage is not null || images.Count > 0)
                    {
                        paid = Add(paid, response.Usage ?? new UsageDetails(), images.Count);   // also without an image: the provider billed the attempt
                    }

                    if (images.Count == 0)
                    {
                        throw new LlmException(LlmErrorKind.ServerError, $"{model.Provider} ({model.ModelId}): response without an image.", model.Provider, model.ModelId);
                    }

                    revised ??= response.Contents.OfType<TextContent>().FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Text))?.Text;
                    contents.AddRange(images.Take(spec.Count - contents.Count));
                }

                health.Success(model.ModelAlias);
                var record = reporter.Image(route.Task, model, operation, paid, time.GetElapsedTime(started));
                activity.RecordUsage(record.InputTokens, record.OutputTokens, record.ProviderModelId);
                await reporter.ReportAsync(record, CancellationToken.None).ConfigureAwait(false);
                settled = record.Cost ?? 0;
                recorded = true;
                var dimensions = new List<System.Drawing.Size>(contents.Count);
                foreach (var content in contents)
                {
                    content.AdditionalProperties ??= [];
                    content.AdditionalProperties[ZiarnoKeys.Model] = model.ModelAlias;
                    content.AdditionalProperties[ZiarnoKeys.Provider] = model.Provider;

                    // Actual pixels from the header: Gemini Image picks the size itself, so the application should not assume the requested one.
                    var size = content is DataContent data && ImageSizes.TryReadDimensions(data.Data.Span, out var read) ? read : System.Drawing.Size.Empty;
                    if (!size.IsEmpty)
                    {
                        content.AdditionalProperties[ZiarnoKeys.ImageWidth] = size.Width;
                        content.AdditionalProperties[ZiarnoKeys.ImageHeight] = size.Height;
                    }

                    dimensions.Add(size);
                }

                if (spec.ImageSize is { } requested && dimensions.Any(d => !d.IsEmpty && d != requested))
                {
                    LogSizeMismatch(logger, route.Task, model.ModelAlias, $"{requested.Width}x{requested.Height}",
                        string.Join(", ", dimensions.Where(d => !d.IsEmpty).Select(d => $"{d.Width}x{d.Height}").Distinct()));
                }

                return new ImageGenerationResponse(contents)
                {
                    Usage = paid,
                    RawRepresentation = new ZiarnoImageResult(model.ModelAlias, model.Provider, model.ModelId, record.Cost, record.Currency, spec.Edit, revised)
                    {
                        Dimensions = dimensions,
                        RequestedSize = spec.ImageSize,
                    },
                };
            }
            catch (LlmException ex)
            {
                var failover = CanFailover(ex);
                settled = await FailureAsync(model, operation, ex, paid, time.GetElapsedTime(started), activity, failover).ConfigureAwait(false);
                if (!failover)
                {
                    throw;
                }

                last = ex;
            }
            catch (Exception ex) when (paid is not null && !recorded)
            {
                // Cancelled or failed after some of the images: the ones already generated have been paid for.
                settled = await FailureAsync(
                    model,
                    operation,
                    new LlmException(LlmErrorKind.Unknown, ex is OperationCanceledException ? "canceled" : ex.Message, model.Provider, model.ModelId, innerException: ex),
                    paid,
                    time.GetElapsedTime(started),
                    activity,
                    failover: false).ConfigureAwait(false);
                throw;
            }
            finally
            {
                if (reservation is not null && budget is not null)
                {
                    await BudgetGuard.SettleAsync(budget, reservation, settled, logger).ConfigureAwait(false);
                }
            }
        }

        throw last!;
    }

    /// <summary>Image description used to check a provider that has no free check (one low-quality image).</summary>
    internal static string CheckPrompt => (ZiarnoTexts.Polish
        ? "Prosta ikona: zielony liść na białym tle."
        : "A simple icon: a green leaf on a white background.");

    /// <summary>
    /// Checks the task for <c>ai.CheckAsync()</c>: models in the order they are tried (those without credentials are skipped, as in a
    /// request), each with the provider's free check (<see cref="IImageModelProbe"/>: OpenAI and Azure use <c>n: 0</c>, Gemini uses
    /// <c>countTokens</c>). The first working model answers (if it is a fallback, the task works but the primary model does not, as in the
    /// chat check). A provider without such a check generates one low-quality image on that single model through the pipeline (record, cost,
    /// budget and, as with any real call, model health). A free check does not change model health (the circuit breaker). If all models
    /// failed, the last error is returned.
    /// </summary>
    internal async Task<(string? AnsweredBy, decimal? Cost, string? Problem)> CheckAsync(CancellationToken cancellationToken)
    {
        LlmException? last = null;
        foreach (var model in Order())
        {
            try
            {
                if (providerGenerator(model).GetService(typeof(IImageModelProbe)) is not IImageModelProbe probe)
                {
                    // Only this model: the full route would return to models already checked and, with another model that has no free check,
                    // generate the image a second time.
                    var single = new ZiarnoImageGenerator(route with { Candidates = [model] }, providerGenerator, capabilities, health, reporter, retry,
                        budget, defaultPayer, requirePayer, telemetry, time, logger);
                    var response = await single.GenerateAsync(
                        new ImageGenerationRequest(CheckPrompt), new ZiarnoImageGenerationOptions { Count = 1, Quality = "low" }, cancellationToken)
                        .ConfigureAwait(false);
                    return (response.GetModelAlias(), response.GetCost(), null);
                }

                await probe.ProbeAsync(model.ModelId, cancellationToken).ConfigureAwait(false);
                return (model.ModelAlias, 0m, null);
            }
            catch (LlmException ex) when (ex is not { Kind: LlmErrorKind.BudgetExceeded, ProviderCode: LlmException.TransportAttemptLimitCode })
            {
                LogCheckFailed(logger, route.Task, model.ModelAlias, ex.Kind, ex.Message);
                last = ex;
            }
        }

        throw last ?? (Exception)new InvalidOperationException($"Ziarno: image task '{route.Task}' has no models.");
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? null
        : serviceType == typeof(ImageGeneratorMetadata) ? _metadata
        : serviceType == typeof(ImageTaskRoute) ? route
        : serviceType.IsInstanceOfType(this) ? this
        : null;

    public void Dispose()
    {
    }

    /// <summary>Models in the order they are tried: without unconfigured ones, with open circuit breakers last (as in speech).</summary>
    private List<ImageModelRoute> Order() => health.Order(route.Candidates, static c => c.ModelAlias);

    /// <summary>Whether the model can handle the request (editing, number of source images, mask, background, format).</summary>
    private bool Fits(ImageModelRoute model, Spec spec, out string reason)
    {
        var caps = capabilities(model);
        reason = spec.Edit && !caps.Edit ? $"model '{model.ModelAlias}' does not edit images"
            : spec.Edit && spec.Originals.Count > caps.MaxInputImages ? $"model '{model.ModelAlias}' accepts at most {caps.MaxInputImages} source images"
            : spec.Mask is not null && !caps.Mask ? $"model '{model.ModelAlias}' does not accept a mask"
            : spec.Transparent && !caps.TransparentBackground ? $"model '{model.ModelAlias}' does not support a transparent background"
            : spec.Format is { } format && !caps.Formats.Contains(format, StringComparer.OrdinalIgnoreCase) ? $"model '{model.ModelAlias}' does not produce the '{format}' format"
            : "";
        return reason.Length == 0;
    }

    /// <summary>Errors after which the next model is worth trying (as in chat, except the content filter and the hard limit of transport attempts).</summary>
    private static bool CanFailover(LlmException error) =>
        !(error.Kind == LlmErrorKind.BudgetExceeded && string.Equals(error.ProviderCode, LlmException.TransportAttemptLimitCode, StringComparison.Ordinal))
        && error.Kind is LlmErrorKind.RateLimited or LlmErrorKind.QuotaExhausted
            or LlmErrorKind.Unavailable or LlmErrorKind.ServerError or LlmErrorKind.Timeout or LlmErrorKind.Unauthorized or LlmErrorKind.BudgetExceeded;

    private async Task<T> WithRetriesAsync<T>(
        Func<CancellationToken, Task<T>> call, bool hasAlternative, CancellationToken cancellationToken, Action<UsageDetails> billed)
    {
        var timeouts = 0;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The provider may have billed an attempt that failed or was cancelled: the usage of every attempt goes to the record, also of a retried one.
                if (BilledUsage.Take(ex) is { } usage)
                {
                    billed(usage);
                }

                if (ex is not LlmException error || !ShouldRetry(error, attempt, ref timeouts, hasAlternative, out var delay))
                {
                    throw;
                }

                LogRetry(logger, error.Provider, error.ProviderModel ?? error.ModelAlias, error.Kind, attempt + 1, (long)delay.TotalMilliseconds);
                await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private bool ShouldRetry(LlmException error, int attempt, ref int timeouts, bool hasAlternative, out TimeSpan delay)
    {
        var before = timeouts;
        if (error.Kind == LlmErrorKind.Timeout)
        {
            timeouts++;
        }

        return RetryPolicy.ShouldRetry(error, attempt, retry, hasAlternative ? FailoverAlternatives.Yes : null, before, out delay);
    }

    private async ValueTask<BudgetReservation?> ReserveAsync(ImageModelRoute model, Spec spec, CancellationToken cancellationToken)
    {
        if (budget is null)
        {
            return null;
        }

        var payer = LlmBudget.Subject ?? defaultPayer;
        var what = $"Images {route.Task}";
        BudgetGuard.RequirePayer(payer, requirePayer, what);
        if (payer is null || model.Pricing is null)
        {
            return null;
        }

        return await BudgetGuard.ReserveAsync(
            budget, payer, requirePayer, what, route.Task, model.ModelAlias, model.Pricing.Calculate(spec.Estimate(Tokens.TokenEstimator.ForProviderType(model.ProviderType), capabilities(model))), model.Pricing.Currency, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<decimal> FailureAsync(
        ImageModelRoute model, string operation, LlmException error, UsageDetails? paid, TimeSpan duration, Activity? activity, bool failover)
    {
        error.FillModel(model.ModelAlias, model.Provider, model.ModelId);   // model fields in the error, also for budget errors
        if (failover)
        {
            health.Failure(model.ModelAlias, error);
            LogFailover(logger, route.Task, model.ModelAlias, error.Kind, Ziarno.Pipeline.FallbackChatClient.FailoverReason(error));
        }

        activity.RecordError(error);
        var record = paid is not null
            ? reporter.Image(route.Task, model, "abandoned", paid, duration, error.Kind)
            : reporter.Image(route.Task, model, operation, null, duration, error.Kind);
        await reporter.ReportAsync(record, CancellationToken.None).ConfigureAwait(false);
        return record.Cost ?? 0;
    }

    /// <summary>Total usage of the requests of one call; the number of images is the number received, not what the provider reports.</summary>
    private static UsageDetails Add(UsageDetails? total, UsageDetails next, int images)
    {
        var before = total?.AdditionalCounts?.TryGetValue(ZiarnoKeys.Images, out var n) == true ? n : 0;
        if (total is null)
        {
            total = next;
        }
        else
        {
            total.Add(next);
        }

        total.AdditionalCounts ??= [];
        total.AdditionalCounts[ZiarnoKeys.Images] = before + images;
        return total;
    }

    /// <summary>The request after merging code with the task.</summary>
    internal sealed record Spec(
        string Prompt,
        IReadOnlyList<AIContent> Originals,
        DataContent? Mask,
        int Count,
        string? Format,
        Size? ImageSize,
        string? AspectRatio,
        string? Quality,
        string? Resolution,
        string? Background,
        int? Compression,
        string? Moderation,
        string? InputFidelity,
        ImageGenerationOptions? Code)
    {
        public bool Edit => Originals.Count > 0;

        public bool Transparent => string.Equals(Background, "transparent", StringComparison.OrdinalIgnoreCase);

        public static Spec From(ImageTaskRoute route, ImageGenerationRequest request, ImageGenerationOptions? options)
        {
            var settings = route.Settings;
            var z = options as ZiarnoImageGenerationOptions;
            if (string.IsNullOrWhiteSpace(request.Prompt))
            {
                throw new ArgumentException("Ziarno: the image description (Prompt) is missing.", nameof(request));
            }

            var originals = new List<AIContent>();
            foreach (var original in request.OriginalImages ?? [])
            {
                originals.Add(original is DataContent { Data.Length: > 0 } data
                    ? data
                    : throw new ArgumentException(
                        "Ziarno: an image to edit must be a DataContent with bytes (Ziarno does not download URLs, so data does not leave the configured providers).",
                        nameof(request)));
            }

            if (z?.Mask is { } mask && (mask.Data.Length == 0 || originals.Count == 0))
            {
                throw new ArgumentException("Ziarno: the mask has no data or there is no image to edit.", nameof(options));
            }

            var count = options?.Count ?? settings.Count ?? 1;
            if (count is < 1 or > ImageCatalog.MaxCount)
            {
                throw new ArgumentException($"Ziarno: image count {count} is out of range; allowed 1–{ImageCatalog.MaxCount}.", nameof(options));
            }

            var format = ImageSizes.NormalizeFormat(options?.MediaType) ?? ImageSizes.NormalizeFormat(settings.OutputFormat);
            if (format is not null && !ImageCatalog.Formats.Contains(format))
            {
                throw new ArgumentException($"Ziarno: unknown image format '{options?.MediaType}' (png, jpeg, webp).", nameof(options));
            }

            // The size from code wins; then the aspect ratio from code over the task size; then the task size; finally the task aspect ratio.
            Size? size = options?.ImageSize is { Width: > 0, Height: > 0 } given ? given : null;
            var aspect = z?.AspectRatio;
            if (aspect is not null && !ImageSizes.TryParseAspectRatio(aspect, out _))
            {
                throw new ArgumentException($"Ziarno: aspect ratio '{aspect}': expected 'width:height', e.g. 3:2.", nameof(options));
            }

            if (size is not null)
            {
                aspect = null;   // the size from code wins, so the provider does not receive two conflicting hints
            }
            else if (aspect is null)
            {
                size = ImageSizes.TryParseSize(settings.Size, out var configured) ? configured : null;
                aspect = size is null ? settings.AspectRatio : null;
            }

            // Values from code are validated like configuration at startup: a typo is an exception, not a 400 from the provider after a paid attempt.
            Allowed(z?.Quality, ImageCatalog.Qualities, "Quality");
            Allowed(z?.Resolution, ImageCatalog.Resolutions, "Resolution");
            Allowed(z?.Background, ImageCatalog.Backgrounds, "Background");
            Allowed(z?.Moderation, ImageCatalog.ModerationLevels, "Moderation");
            Allowed(z?.InputFidelity, ImageCatalog.Fidelities, "InputFidelity");
            if (z?.Compression is < 0 or > 100)
            {
                throw new ArgumentException($"Ziarno: Compression {z.Compression} is out of range; allowed 0–100.", nameof(options));
            }

            var background = z?.Background ?? settings.Background;
            if (string.Equals(background, "transparent", StringComparison.OrdinalIgnoreCase) && format == "jpeg")
            {
                throw new ArgumentException("Ziarno: a transparent background requires the png or webp format.", nameof(options));
            }

            var instructions = string.Join("\n\n", new[] { settings.Instructions, z?.Instructions }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()));
            return new Spec(
                instructions.Length == 0 ? request.Prompt.Trim() : $"{instructions}\n\n{request.Prompt.Trim()}",
                originals,
                z?.Mask,
                count,
                format,
                size,
                aspect,
                Lower(z?.Quality ?? settings.Quality),
                (z?.Resolution ?? settings.Resolution)?.Trim(),
                Lower(background),
                z?.Compression ?? settings.Compression,
                Lower(z?.Moderation ?? settings.Moderation),
                Lower(z?.InputFidelity ?? settings.InputFidelity),
                options);
        }

        private static void Allowed(string? value, string[] allowed, string field)
        {
            if (!string.IsNullOrWhiteSpace(value) && !allowed.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Ziarno: {field} '{value}' is not allowed; use one of: {string.Join(", ", allowed)}.", "options");
            }
        }

        private static string? Lower(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

        /// <summary>Options for the provider: the model, the number of images in this request and the settings the provider understands.</summary>
        public ZiarnoImageGenerationOptions Options(ImageModelRoute model, ImageCapabilities caps, int count) => new()
        {
            ModelId = model.ModelId,
            Count = count,
            MediaType = Format is null ? null : ImageSizes.MediaTypeFor(Format),
            ImageSize = ImageSize,
            AspectRatio = AspectRatio,
            ResponseFormat = ImageGenerationResponseFormat.Data,
            Quality = caps.Quality ? Quality : null,
            Resolution = caps.Resolution ? Resolution : null,
            Background = Background,
            Compression = Format is "jpeg" or "webp" ? Compression : null,
            Moderation = Moderation,
            InputFidelity = Edit ? InputFidelity : null,
            Mask = Mask,
            AdditionalProperties = Code?.AdditionalProperties?.Clone(),
            RawRepresentationFactory = Code?.RawRepresentationFactory,
        };

        /// <summary>
        /// Budget estimate (an upper bound, settled after the response): output image tokens by quality and size (OpenAI: low 272–408, medium
        /// 1056–1584, high 4160–6240; gpt-image-2.6-flare low measured at 824; Gemini 1K 1120, 2K 1680, 4K 2520), source images at about
        /// 1500 tokens each, and the description counted with the token counter of the provider's model family.
        /// </summary>
        public UsageDetails Estimate(Tokens.TokenEstimator tokens, ImageCapabilities caps)
        {
            var wide = ImageSize is { } s ? s.Width != s.Height : AspectRatio is { } a && ImageSizes.TryParseAspectRatio(a, out var r) && Math.Abs(r - 1) > 0.1;
            // Only what the provider really receives counts (Options): the resolution only with caps.Resolution, and without caps.Quality it
            // takes precedence over the quality, so the task's "low" does not underestimate a 4K image at Gemini.
            long? byResolution = caps.Resolution && Resolution is not null
                ? Resolution.ToUpperInvariant() switch { "512" => 750, "1K" => 1_120, "2K" => 1_680, _ => 2_520 }
                : null;
            long perImage = !caps.Quality && byResolution is { } forResolution ? forResolution : Quality switch
            {
                "low" => 1_120,
                "medium" => 1_600,
                null when byResolution is { } tokensPerImage => tokensPerImage,
                _ => 6_300,
            };
            if (wide)
            {
                perImage = perImage * 3 / 2;
            }

            var imageIn = Originals.Count * 1_500L;
            var textIn = tokens.EstimateText(Prompt);
            return new UsageDetails
            {
                InputTokenCount = textIn + imageIn,
                InputTextTokenCount = textIn,
                OutputTokenCount = perImage * Count,
                AdditionalCounts = new()
                {
                    [ZiarnoKeys.ImageInputTokens] = imageIn,
                    [ZiarnoKeys.ImageOutputTokens] = perImage * Count,
                    [ZiarnoKeys.Images] = Count,
                },
            };
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Task}: model {Model} returned an image of {Actual} instead of the requested {Requested} (the provider picks the size itself)")]
    private static partial void LogSizeMismatch(ILogger logger, string task, string model, string requested, string actual);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider}/{Model} returned {Kind}; retry {Attempt} in {DelayMs} ms")]
    private static partial void LogRetry(ILogger logger, string? provider, string? model, LlmErrorKind kind, int attempt, long delayMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Task}: model {Model} failed ({Kind}: {Reason}); trying the next one")]
    private static partial void LogFailover(ILogger logger, string task, string model, LlmErrorKind kind, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Image task check {Task}: model {Model} does not work ({Kind}: {Reason})")]
    private static partial void LogCheckFailed(ILogger logger, string task, string model, LlmErrorKind kind, string reason);
}
