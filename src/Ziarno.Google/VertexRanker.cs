using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ziarno.Budgets;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Reranker on the Vertex AI Ranking API (Discovery Engine, <c>rankingConfigs:rank</c>) — a ranking model, tens of milliseconds,
/// about 1 USD per 1000 queries. Polish works (measured in November 2026: relevant passage 0.884 against 0.012 and 0.006). Requires
/// <c>discoveryengine.googleapis.com</c> to be enabled in the project. Up to 1024 tokens per passage, up to 1000 passages per query.
/// With <c>budget</c> a query counts toward the payer's limit like chat; with many RAG questions reranking can be a tenant's largest
/// cost. In an application with DI the simplest way is <see cref="Create(IServiceProvider, string?, string?, string?)"/>.
/// <para>
/// Status and check work as for models: <see cref="Statuses"/> (group "rerank" in the health check when the ranker is also registered
/// as <see cref="IModelStatusSource"/>) and <see cref="CheckAsync"/>. Without an ADC file and with
/// <see cref="ZiarnoOptions.FailOnMissingCredentials"/> = false, a ranker from DI is created in the <see cref="ModelState.NotConfigured"/> state:
/// every call fails immediately with <see cref="LlmException"/> (<see cref="LlmErrorKind.Unauthorized"/>, without a connection), so the
/// caller can keep the original order of the results, like a chat model without credentials.
/// </para>
/// </summary>
public sealed class VertexRanker(
    IHttpClientFactory httpClientFactory,
    GoogleAccessTokens tokens,
    string credentialsPath,
    string projectId,
    string model = "semantic-ranker-default-005",
    decimal costPerQueryUsd = 0.001m,
    ILlmUsageReporter? usage = null,
    ILlmBudget? budget = null,
    BudgetOptions? budgetOptions = null,
    ILogger? logger = null) : IReranker, IModelStatusSource
{
    // Status for dashboards and the health check, without a circuit breaker (breaker: false): a reranker has no fallback model, and on
    // an error the caller can keep the original order anyway.
    private readonly ModelHealth _health = new(new FailoverOptions(), TimeProvider.System);
    private string? _missingCredentials;

    /// <summary>Group in the health check (<see cref="ZiarnoHealthCheck"/>): "rerank:semantic-ranker-default-005".</summary>
    public string StatusGroup => "rerank";

    /// <summary>
    /// Status of the ranking model: healthy / failing (consecutive errors, last error and last success) / without credentials
    /// (<see cref="ModelState.NotConfigured"/>), like <see cref="IZiarno.ModelStatuses"/> for chat models.
    /// </summary>
    public IReadOnlyList<ModelStatus> Statuses() => _health.Snapshot([model]);

    /// <summary>
    /// Live check: one ranking query with two short passages (the cheapest possible, because the Ranking API has no
    /// free probe; about 0.001 USD, payer <see cref="ZiarnoChecks.Payer"/>). Without credentials it returns a result describing
    /// what is missing, without a call. The check fails when the relevant passage does not come first.
    /// </summary>
    public async Task<ModelCheck> CheckAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (_missingCredentials is { } missing)
        {
            return new ModelCheck("rerank", model, false, null, TimeSpan.Zero, null, missing);
        }

        return await ZiarnoChecks.RunAsync("rerank", model, timeout ?? TimeSpan.FromSeconds(30), async ct =>
        {
            var ranked = await RerankAsync(
                (ZiarnoTexts.Language == ZiarnoLanguage.Polish
                    ? "Na ile dni wystawiono termin płatności faktury?"
                    : "What is the payment term of the invoice in days?"),
                [(ZiarnoTexts.Language == ZiarnoLanguage.Polish
                    ? "Przepis na sernik: twaróg, jajka, cukier."
                    : "Cheesecake recipe: curd cheese, eggs, sugar."), (ZiarnoTexts.Language == ZiarnoLanguage.Polish
                    ? "Faktura VAT FV/11/2026 za usługi graficzne, termin płatności 14 dni."
                    : "VAT invoice FV/11/2026 for graphic design services, payment term 14 days.")],
                2, ct).ConfigureAwait(false);
            return ("vertex-ranking/" + model, costPerQueryUsd,
                ranked.Count > 0 && ranked[0].Index == 1 ? null : "the relevant passage did not come first");
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Missing credentials at creation: NotConfigured state and an error from every call, without a connection.</summary>
    private VertexRanker MarkNotConfigured(string problem)
    {
        _missingCredentials = problem;
        _health.MarkNotConfigured(model, new LlmException(LlmErrorKind.Unauthorized, problem, "vertex-ranking", model));
        return this;
    }

    public async Task<IReadOnlyList<RerankResult>> RerankAsync(
        string query, IReadOnlyList<string> passages, int top, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(passages);
        if (passages.Count == 0 || top <= 0)
        {
            return [];
        }

        if (_missingCredentials is { } missing)
        {
            // Before the budget and the connection, like a chat model without credentials: costs nothing and sends nothing.
            throw new LlmException(LlmErrorKind.Unauthorized, $"vertex-ranking/{model}: {missing}", "vertex-ranking", model);
        }

        // Reranking trace, without the query and the passages.
        using var activity = ZiarnoTelemetry.StartCall("rerank", "vertex-ranking", model);
        activity?.SetTag("ziarno.rerank.passages", passages.Count);
        BudgetReservation? reservation;
        try
        {
            reservation = budget is null ? null
                : await BudgetGuard.ReserveAsync(budget, LlmBudget.Subject ?? budgetOptions?.DefaultSubject, budgetOptions?.RequireSubject ?? false,
                    $"Reranking {model}", "rerank", model, costPerQueryUsd, "USD", cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException ex)
        {
            ex.FillModel(null, "vertex-ranking", model);   // reranker model in the budget error
            throw;
        }
        var ranked = false;
        try
        {
            var results = await RankAsync(query, passages, top, cancellationToken).ConfigureAwait(false);
            ranked = true;
            _health.Success(model);
            return results;
        }
        catch (LlmException ex)
        {
            activity.RecordError(ex);
            _health.Failure(model, ex, breaker: false);
            throw;
        }
        finally
        {
            if (reservation is not null)
            {
                // Settled for the same amount that reached the usage records: a record only after a processed response, zero for a rejected one.
                await BudgetGuard.SettleAsync(budget!, reservation, ranked ? costPerQueryUsd : 0, logger).ConfigureAwait(false);
            }
        }
    }

    private async Task<IReadOnlyList<RerankResult>> RankAsync(
        string query, IReadOnlyList<string> passages, int top, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var records = new JsonArray();
        for (var i = 0; i < passages.Count; i++)
        {
            records.AddNode(new JsonObject { ["id"] = i.ToString(CultureInfo.InvariantCulture), ["content"] = passages[i] });
        }

        var body = new JsonObject
        {
            ["model"] = model,
            ["query"] = query,
            ["records"] = records,
            ["topN"] = Math.Min(top, passages.Count),
            ["ignoreRecordDetailsInResponse"] = true,
        };

        var uri = new Uri($"https://discoveryengine.googleapis.com/v1/projects/{Uri.EscapeDataString(projectId)}/locations/global/rankingConfigs/default_ranking_config:rank");
        var token = await tokens.GetTokenAsync(credentialsPath, cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Goog-User-Project", projectId);

        var http = httpClientFactory.CreateClient("ziarno-vertex-ranking");
        using var response = await ProviderHttp.SendAsync(http, request, TimeSpan.FromSeconds(30), "vertex-ranking", model, cancellationToken)
            .ConfigureAwait(false);
        var payload = await ProviderHttp.ReadStringAsync(response, TimeSpan.FromSeconds(30), "vertex-ranking", model, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw GoogleErrors.FromHttp((int)response.StatusCode, response.Headers, payload, "vertex-ranking", model);
        }

        // A corrupted or empty response → LlmException ServerError instead of silently emptying the RAG results.
        var results = ProviderHttp.ParseJson(payload, "vertex-ranking", model, root =>
        {
            if (!root.TryGetProperty("records", out var ranked) || ranked.ValueKind != JsonValueKind.Array)
            {
                throw new LlmException(LlmErrorKind.ServerError, "The Vertex Ranking response does not contain a records array.", "vertex-ranking", model);
            }

            var parsed = new List<RerankResult>();
            var seen = new HashSet<int>();
            var limit = Math.Min(top, passages.Count);
            foreach (var record in ranked.EnumerateArray())
            {
                if (record.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!int.TryParse(GeminiParser.Str(record, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    || index < 0 || index >= passages.Count || !seen.Add(index))
                {
                    continue;
                }

                var scoreValue = 0d;
                if (record.TryGetProperty("score", out var score))
                {
                    if (score.ValueKind != JsonValueKind.Number || !score.TryGetDouble(out scoreValue) || !double.IsFinite(scoreValue))
                    {
                        throw new LlmException(LlmErrorKind.ServerError, "The Vertex Ranking response contains an invalid score.", "vertex-ranking", model);
                    }
                }

                parsed.Add(new RerankResult(index, scoreValue));
                if (parsed.Count >= limit)
                {
                    break;
                }
            }

            if (parsed.Count == 0)
            {
                throw new LlmException(LlmErrorKind.ServerError, "The Vertex Ranking response contained no valid records.", "vertex-ranking", model);
            }

            return parsed;
        });

        var usageRecord = new LlmUsageRecord
        {
            Task = "rerank",
            Model = model,
            Provider = "vertex-ranking",
            Operation = "rerank",
            TokenSource = UsageTokenSource.UnitBilled,
            Cost = costPerQueryUsd,
            Currency = "USD",
            Duration = Stopwatch.GetElapsedTime(started),
            Timestamp = DateTimeOffset.UtcNow,
        };

        // With ILlmUsageReporter, also to the application's usage store (sinks from DI), with the tenant from the ambient context.
        if (usage is not null)
        {
            await usage.ReportAsync(usageRecord, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            UsageScope.Record(usageRecord);
        }

        return results;
    }

    /// <summary>
    /// Ranker for an application with DI: the HTTP factory, usage reporting (<see cref="ILlmUsageReporter"/>), the budget and its settings
    /// (<see cref="ILlmBudget"/>, <see cref="BudgetOptions"/>) and the logger come from the container.
    /// </summary>
    /// <remarks>
    /// Without an ADC file and with <see cref="ZiarnoOptions.FailOnMissingCredentials"/> = false (<c>Ziarno:FailOnMissingCredentials</c>)
    /// the ranker is created without credentials instead of throwing: a warning in the log, <see cref="ModelState.NotConfigured"/>
    /// in <see cref="Statuses"/>, and every call fails immediately with <see cref="LlmException"/> (<see cref="LlmErrorKind.Unauthorized"/>). With
    /// true (the default) missing credentials are an error. A configuration error (an ADC file without <c>quota_project_id</c> and no
    /// <paramref name="projectId"/>) always throws.
    /// </remarks>
    public static VertexRanker Create(IServiceProvider services, string? credentialsPath = null, string? projectId = null, string? model = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("Ziarno.Rerank");
        var httpClientFactory = services.GetRequiredService<IHttpClientFactory>();
        var path = CredentialsPath(credentialsPath);
        if (services.GetService<IOptions<ZiarnoOptions>>()?.Value.FailOnMissingCredentials == false && !File.Exists(path))
        {
            var problem = $"Google credentials file not found ({path}) — set the ADC path or GOOGLE_APPLICATION_CREDENTIALS.";
            logger?.LogWarning("Vertex reranker without credentials: {Problem}", problem);
            return new VertexRanker(httpClientFactory, new GoogleAccessTokens(httpClientFactory), path, projectId ?? "", model ?? DefaultModel,
                usage: services.GetService<ILlmUsageReporter>(), budget: services.GetService<ILlmBudget>(), budgetOptions: services.GetService<BudgetOptions>(),
                logger: logger).MarkNotConfigured(problem);
        }

        return Create(
            httpClientFactory, credentialsPath, projectId, model, services.GetService<ILlmUsageReporter>(),
            services.GetService<ILlmBudget>(), services.GetService<BudgetOptions>(), logger);
    }

    private const string DefaultModel = "semantic-ranker-default-005";

    private static string CredentialsPath(string? credentialsPath) =>
        credentialsPath is { Length: > 0 } ? Environment.ExpandEnvironmentVariables(credentialsPath) : GoogleAccessTokens.DefaultCredentialsPath();

    /// <summary>Ranker using an ADC file and the project from it (or the given one).</summary>
    public static VertexRanker Create(
        IHttpClientFactory httpClientFactory, string? credentialsPath = null, string? projectId = null, string? model = null, ILlmUsageReporter? usage = null,
        ILlmBudget? budget = null, BudgetOptions? budgetOptions = null, ILogger? logger = null)
    {
        var path = CredentialsPath(credentialsPath);
        var project = projectId ?? GoogleAccessTokens.QuotaProject(path)
            ?? throw new InvalidOperationException("VertexRanker: projectId is missing and the ADC file has no quota_project_id.");
        return new VertexRanker(httpClientFactory, new GoogleAccessTokens(httpClientFactory), path, project, model ?? DefaultModel, usage: usage, budget: budget,
            budgetOptions: budgetOptions, logger: logger);
    }
}
