using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace Ziarno;

/// <summary>
/// Ziarno's OpenTelemetry traces and metrics: chat, embeddings, tools, decision models and reranking
/// under one trace source (<see cref="SourceName"/>) and one meter (<see cref="MeterName"/>). In an application
/// (also in <c>.NET Aspire</c>) <c>tracing.AddSource(ZiarnoTelemetry.SourceName)</c> and
/// <c>metrics.AddMeter(ZiarnoTelemetry.MeterName)</c> are enough. OpenTelemetry GenAI conventions (<c>gen_ai.*</c>), without prompt
/// content, tool arguments, state or personal data (<c>Tenant</c>/<c>User</c>): only the operation, system,
/// model, tokens, duration and error kind (also in the status description of the Microsoft.Extensions.AI spans for chat, embeddings and tools:
/// never the exception message). The exception: the application itself turned on content with <c>EnableSensitiveData</c> of the
/// Microsoft.Extensions.AI client or with the variable <c>OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT</c>.
/// </summary>
public static class ZiarnoTelemetry
{
    /// <summary>Name of the trace source (<see cref="ActivitySource"/>) and the name used in <c>OpenTelemetryChatClient</c>.</summary>
    public const string SourceName = "Ziarno";

    /// <summary>Name of the OpenTelemetry meter (<see cref="System.Diagnostics.Metrics.Meter"/>).</summary>
    public const string MeterName = "Ziarno";

    /// <summary>Name of the token usage histogram according to the OpenTelemetry GenAI specification (<c>gen_ai.client.token.usage</c>).</summary>
    public const string TokenUsageMetricName = "gen_ai.client.token.usage";

    /// <summary>Name of the operation duration histogram according to the OpenTelemetry GenAI specification (<c>gen_ai.client.operation.duration</c>).</summary>
    public const string OperationDurationMetricName = "gen_ai.client.operation.duration";

    /// <summary>Trace source of Ziarno components (decision models, reranking, tools, speech, images, video, voice).</summary>
    public static ActivitySource Source { get; } = new(SourceName);

    /// <summary>Meter of the GenAI metrics (<see cref="TokenUsageMetricName"/> and <see cref="OperationDurationMetricName"/>).</summary>
    public static Meter Meter { get; } = new(MeterName);

    private static readonly Histogram<int> TokenUsage = Meter.CreateHistogram<int>(
        TokenUsageMetricName,
        unit: "{token}",
        description: "Measures number of input and output tokens used",
        tags: null,
        advice: new InstrumentAdvice<int>
        {
            HistogramBucketBoundaries = [1, 4, 16, 64, 256, 1024, 4096, 16384, 65536, 262144, 1048576, 4194304, 16777216, 67108864],
        });

    private static readonly Histogram<double> OperationDuration = Meter.CreateHistogram<double>(
        OperationDurationMetricName,
        unit: "s",
        description: "Measures the duration of a GenAI operation",
        tags: null,
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = [0.01, 0.02, 0.04, 0.08, 0.16, 0.32, 0.64, 1.28, 2.56, 5.12, 10.24, 20.48, 40.96, 81.92],
        });

    /// <summary>
    /// Maps a provider type or name to a normalized <c>gen_ai.system</c> / <c>gen_ai.provider.name</c> value of
    /// closed cardinality according to the OpenTelemetry GenAI conventions. Unknown values map to <c>other</c>
    /// (empty ones to <c>unknown</c>); raw input strings and secrets are never echoed.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static string GenAiSystemName(string? providerOrType)
    {
        if (string.IsNullOrWhiteSpace(providerOrType))
        {
            return "unknown";
        }

        var normalized = providerOrType.Trim().ToLowerInvariant();
        if (normalized is "azurespeech" or "azure-speech" or "azure_speech" or "azure.ai.speech"
            || normalized.StartsWith("azure-speech-", StringComparison.Ordinal)
            || normalized.StartsWith("azure_speech_", StringComparison.Ordinal))
        {
            return "azure.ai.speech";
        }

        if (normalized is "azure" or "azureopenai" or "azure-openai" or "azure_openai" or "azurefoundry" or "azure-foundry" or "azure.ai.openai"
            || normalized.StartsWith("azure-", StringComparison.Ordinal)
            || normalized.StartsWith("azure_", StringComparison.Ordinal))
        {
            return "azure.ai.openai";
        }

        if (normalized is "openai" or "openaicompatible" or "openai-compatible" or "openai_compatible"
            || normalized.StartsWith("openai-", StringComparison.Ordinal)
            || normalized.StartsWith("openai_", StringComparison.Ordinal))
        {
            return "openai";
        }

        if (normalized is "anthropic"
            || normalized.StartsWith("anthropic-", StringComparison.Ordinal)
            || normalized.StartsWith("anthropic_", StringComparison.Ordinal))
        {
            return "anthropic";
        }

        if (normalized is "vertex" or "vertexai" or "vertex-ai" or "vertex_ai" or "googlevertex" or "gcp.vertex_ai"
            || normalized.StartsWith("vertex-", StringComparison.Ordinal)
            || normalized.StartsWith("vertex_", StringComparison.Ordinal))
        {
            return "gcp.vertex_ai";
        }

        if (normalized is "gemini" or "geminiapi" or "gemini-api" or "gemini_api" or "google" or "googlegemini" or "gcp.gemini"
            || normalized.StartsWith("gemini-", StringComparison.Ordinal)
            || normalized.StartsWith("gemini_", StringComparison.Ordinal))
        {
            return "gcp.gemini";
        }

        if (normalized is "ollama"
            || normalized.StartsWith("ollama-", StringComparison.Ordinal)
            || normalized.StartsWith("ollama_", StringComparison.Ordinal))
        {
            return "ollama";
        }

        if (normalized is "openrouter"
            || normalized.StartsWith("openrouter-", StringComparison.Ordinal)
            || normalized.StartsWith("openrouter_", StringComparison.Ordinal))
        {
            return "openrouter";
        }

        return "other";
    }

    private static string GenAiSystemName(string? providerOrType, string normalizedOperation)
    {
        var system = GenAiSystemName(providerOrType);
        if (system == "azure.ai.openai" && normalizedOperation is "audio_speech" or "audio_transcription")
        {
            return "azure.ai.speech";
        }

        return system;
    }

    /// <summary>Normalizes a Ziarno operation name to a stable <c>gen_ai.operation.name</c> tag of bounded cardinality.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static string NormalizeOperationName(string? operation)
    {
        if (string.IsNullOrWhiteSpace(operation))
        {
            return "unknown";
        }

        return operation.Trim().ToLowerInvariant() switch
        {
            "chat" => "chat",
            "embeddings" => "embeddings",
            "text-to-speech" or "text_to_speech" or "audio_speech" => "audio_speech",
            "speech-to-text" or "speech_to_text" or "audio_transcription" => "audio_transcription",
            "image-generation" or "image_generation" => "image_generation",
            "image-edit" or "image_edit" => "image_edit",
            "video-generation" or "video_generation" => "video_generation",
            "realtime" => "realtime",
            "realtime-transcription" or "realtime_transcription" => "realtime_transcription",
            "moderation" => "moderation",
            "decision" => "decision",
            "rerank" => "rerank",
            "compaction" => "compaction",
            "batch" => "batch",
            "abandoned" => "abandoned",
            "count_tokens" or "count-tokens" => "count_tokens",
            "execute_tool" => "execute_tool",
            _ => "other",
        };
    }

    /// <summary>
    /// Trace of a call to a component outside the chat pipeline: the name "operation model", the client kind and the basic GenAI attributes
    /// (<c>gen_ai.operation.name</c>, <c>gen_ai.system</c>, <c>gen_ai.provider.name</c>, <c>gen_ai.request.model</c>).
    /// Null when nobody is listening (at no cost).
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static Activity? StartCall(string operation, string provider, string model)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        var activity = Source.StartActivity($"{operation} {model}", ActivityKind.Client);
        if (activity is null)
        {
            return null;
        }

        activity.SetTag("gen_ai.operation.name", operation);
        activity.SetTag("gen_ai.system", GenAiSystemName(provider, NormalizeOperationName(operation)));
        activity.SetTag("gen_ai.provider.name", provider);
        activity.SetTag("gen_ai.request.model", model);
        return activity;
    }

    /// <summary>
    /// Trace of a tool execution (<c>execute_tool &lt;name&gt;</c>, <c>gen_ai.operation.name = "execute_tool"</c>,
    /// <c>gen_ai.tool.name</c>, <c>ziarno.tool.writes</c>). It never records the tool's arguments or results;
    /// zero allocations when no listener is attached to the source <see cref="SourceName"/>.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static Activity? StartToolCall(string toolName, bool writes)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        var activity = Source.StartActivity($"execute_tool {toolName}", ActivityKind.Internal);
        if (activity is null)
        {
            return null;
        }

        activity.SetTag("gen_ai.operation.name", "execute_tool");
        activity.SetTag("gen_ai.tool.name", toolName);
        activity.SetTag("ziarno.tool.writes", writes);
        return activity;
    }

    /// <summary>Adds the standard GenAI usage and completion attributes (<c>gen_ai.usage.*</c>, <c>gen_ai.response.*</c>) to the trace.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static void RecordUsage(
        this Activity? activity,
        long inputTokens,
        long outputTokens,
        string? responseModel = null,
        string? finishReason = null)
    {
        if (activity is null)
        {
            return;
        }

        if (inputTokens >= 0)
        {
            activity.SetTag("gen_ai.usage.input_tokens", inputTokens);
        }

        if (outputTokens >= 0)
        {
            activity.SetTag("gen_ai.usage.output_tokens", outputTokens);
        }

        if (!string.IsNullOrWhiteSpace(responseModel))
        {
            activity.SetTag("gen_ai.response.model", responseModel);
        }

        if (!string.IsNullOrWhiteSpace(finishReason))
        {
            activity.SetTag("gen_ai.response.finish_reasons", new[] { finishReason });
        }
    }

    /// <summary>
    /// Records the standard OpenTelemetry GenAI metrics (<see cref="OperationDurationMetricName"/> and
    /// <see cref="TokenUsageMetricName"/>) from a usage record. Zero allocations when no listener is attached
    /// to the meter <see cref="MeterName"/>; the tags never contain <c>Tenant</c>, <c>User</c> or error texts.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static void RecordUsageMetrics(LlmUsageRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var durationEnabled = OperationDuration.Enabled;
        var tokenEnabled = TokenUsage.Enabled;
        if (!durationEnabled && !tokenEnabled)
        {
            return;
        }

        var operation = NormalizeOperationName(record.Operation);
        var system = GenAiSystemName(record.Provider, operation);
        var requestModel = SanitizeModelTag(record.Model) ?? "unknown";
        var responseModel = SanitizeModelTag(record.ProviderModelId);
        var errorType = !record.Success
            ? (record.Error?.ToString() ?? (string.Equals(operation, "abandoned", StringComparison.Ordinal) ? "Canceled" : "Unknown"))
            : null;

        if (durationEnabled && !(operation == "batch" && record.Duration <= TimeSpan.Zero))
        {
            var seconds = record.Duration.TotalSeconds;
            if (double.IsFinite(seconds))
            {
                var tags = BuildBaseTags(operation, system, requestModel, responseModel, errorType);
                OperationDuration.Record(Math.Max(0.0, seconds), tags);
            }
        }

        if (tokenEnabled)
        {
            if (record.InputTokens > 0)
            {
                var inputTags = BuildBaseTags(operation, system, requestModel, responseModel, errorType);
                inputTags.Add("gen_ai.token.type", "input");
                TokenUsage.Record((int)Math.Min(record.InputTokens, int.MaxValue), inputTags);
            }

            if (record.OutputTokens > 0)
            {
                var outputTags = BuildBaseTags(operation, system, requestModel, responseModel, errorType);
                outputTags.Add("gen_ai.token.type", "output");
                TokenUsage.Record((int)Math.Min(record.OutputTokens, int.MaxValue), outputTags);
            }
        }
    }

    private static TagList BuildBaseTags(
        string operation,
        string system,
        string requestModel,
        string? responseModel,
        string? errorType)
    {
        var tags = new TagList
        {
            { "gen_ai.operation.name", operation },
            { "gen_ai.system", system },
            { "gen_ai.provider.name", system },
            { "gen_ai.request.model", requestModel },
        };

        if (responseModel is not null)
        {
            tags.Add("gen_ai.response.model", responseModel);
        }

        if (errorType is not null)
        {
            tags.Add("error.type", errorType);
        }

        return tags;
    }

    private static string? SanitizeModelTag(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        var trimmed = model.Trim();
        var max = Math.Min(trimmed.Length, 128);
        Span<char> buffer = stackalloc char[max];
        var len = 0;
        for (var i = 0; i < max; i++)
        {
            var ch = trimmed[i];
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' or '/' or ':' or '@')
            {
                buffer[len++] = ch;
            }
        }

        return len > 0 ? new string(buffer[..len]) : null;
    }

    /// <summary>Call error: the kind in <c>error.type</c> and the trace status.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static void RecordError(this Activity? activity, LlmException error)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag("error.type", error.Kind.ToString());
        activity.SetStatus(ActivityStatusCode.Error, error.Kind.ToString());
    }
}

/// <summary>
/// Logger for the MEAI <c>OpenTelemetryChatClient</c>: cancellation on the caller's side (the loser of a hedging race, an aborted
/// request, a caller that gave up) is not a failure, so an entry with <see cref="OperationCanceledException"/> is demoted from Warning/Error
/// to Debug. Provider errors, timeouts included, reach this layer as <see cref="LlmException"/> and keep their level. Without this,
/// the losing branch of hedging logs "gen_ai.client.operation.exception" with <see cref="TaskCanceledException"/> at warning level
/// although the user sees no error.
/// </summary>
internal sealed class CancellationDemotingLogger(ILogger inner) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var level = logLevel >= LogLevel.Warning && exception is OperationCanceledException ? LogLevel.Debug : logLevel;
        if (inner.IsEnabled(level))
        {
            inner.Log(level, eventId, state, exception, formatter);
        }
    }
}

/// <summary>
/// Logger for the Microsoft.Extensions.AI (MEAI) clients that write traces: MEAI 11 puts the exception message (from an application tool or
/// a provider response; it may contain personal data) in the status description of the span and logs the error right after that, before the
/// span ends. This is the only place between setting the description and the export, so the description is changed to the error kind here;
/// the span and its attributes stay. The logged exception becomes a <see cref="LoggedException"/>.
/// </summary>
internal sealed class SpanErrorLogger(ILogger inner) : ILogger
{
    /// <summary>Whether the application deliberately turned on content in traces (<c>EnableSensitiveData</c>); the description then stays complete.</summary>
    public Func<bool>? KeepMessage { get; set; }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

    /// <summary>With a failed span, true also for a level that is off in the application; otherwise MEAI would not call <see cref="Log"/>.</summary>
    public bool IsEnabled(LogLevel logLevel) =>
        inner.IsEnabled(logLevel) || (logLevel != LogLevel.Trace && Activity.Current is { Status: ActivityStatusCode.Error });

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        HideMessage(eventId, exception);
        if (inner.IsEnabled(logLevel))
        {
            // The same for the log entry; a cancellation keeps its type for CancellationDemotingLogger.
            inner.Log(logLevel, eventId, state,
                exception is null or OperationCanceledException || KeepMessage?.Invoke() == true ? exception : LoggedException.From(exception), formatter);
        }
    }

    private void HideMessage(EventId eventId, Exception? error)
    {
        // MEAI writes the full type name of the same exception to error.type; it identifies the MEAI span (as opposed to an application span).
        // It logs a tool cancellation without an exception; arguments are in a tool span only when content is turned on.
        if (Activity.Current is not { Status: ActivityStatusCode.Error } activity
            || activity.GetTagItem("error.type") is not string type
            || (error is null ? eventId.Name != "LogInvocationCanceled" : type != error.GetType().FullName)
            || activity.GetTagItem("gen_ai.tool.call.arguments") is not null
            || KeepMessage?.Invoke() == true)
        {
            return;
        }

        activity.SetStatus(ActivityStatusCode.Error, error switch
        {
            LlmException llm => llm.Kind.ToString(),
            not null => error.GetType().Name,
            _ => type[(type.LastIndexOf('.') + 1)..],
        });
    }
}

/// <summary>Factory of <see cref="SpanErrorLogger"/> for the MEAI tool loops (chat and voice), which take a factory, not a logger.</summary>
internal sealed class SpanErrorLoggerFactory(ILoggerFactory inner) : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName) => new SpanErrorLogger(inner.CreateLogger(categoryName));

    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    /// <summary>The factory belongs to the application.</summary>
    public void Dispose()
    {
    }
}
