using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Extraction;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>The extracted type in the error propagation tests; its shape does not matter, because the model never gets to answer.</summary>
public sealed record ExtractedDocument(string? Numer, decimal? Kwota);

[JsonSerializable(typeof(ExtractedDocument))]
internal sealed partial class ExtractedDocumentJson : JsonSerializerContext;

/// <summary>
/// <see cref="StructuredExtraction.ExtractAsync{T}"/> passes the same errors to the caller as <c>GenerateAsync</c>: an exceeded budget,
/// missing authentication or permissions, and cancellation, without a second opinion. Other errors (5xx, a rejected request) stay
/// a failed attempt in the result. The model is a local <see cref="FaultyProvider"/> with an HTTP error code, the budget is a real
/// <see cref="InMemoryLlmBudget"/> with a limit of zero.
/// </summary>
public sealed class ExtractionPropagationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ExtractionOptions Options = new() { Tasks = ["odczyt", "druga-opinia"] };

    private static ChatMessage[] Document => [new(ChatRole.User, "Faktura FV/1/2026, do zapłaty 123,00 zł.")];

    private static IReadOnlyList<ExtractionIssue> Validate(ExtractedDocument value) => [];

    private static ServiceProvider Host(FaultyProvider first, FaultyProvider second, ILlmBudget? budget = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["pierwszy"] = new() { Type = "OpenAI", Endpoint = first.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Providers["drugi"] = new() { Type = "OpenAI", Endpoint = second.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            var pricing = new ModelPricing { InputPerMillion = 1m, OutputPerMillion = 4m, Currency = "USD" };
            o.Models["sol"] = new() { Provider = "pierwszy", Model = "gpt-6.1-sol", Reasoning = "low", MaxOutputTokens = 256, Pricing = pricing };
            o.Models["luna"] = new() { Provider = "drugi", Model = "gpt-6-luna", Reasoning = "low", MaxOutputTokens = 256, Pricing = pricing };
            o.Tasks["odczyt"] = new() { Model = "sol" };
            o.Tasks["druga-opinia"] = new() { Model = "luna" };
        }).AddOpenAI();
        if (budget is not null)
        {
            services.AddSingleton(budget);
        }

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Missing_authentication_goes_to_the_caller_without_a_second_opinion()
    {
        await using var first = new FaultyProvider(FaultyReply.Unauthorized());
        await using var second = new FaultyProvider(FaultyReply.ServerError());
        await using var host = Host(first, second);

        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>()
            .ExtractAsync<ExtractedDocument>(Document, Validate, ExtractedDocumentJson.Default.Options, Options, Ct));

        Assert.Equal(LlmErrorKind.Unauthorized, error.Kind);
        Assert.Equal(401, error.StatusCode);
        Assert.Single(first.Requests);
        Assert.Empty(second.Requests);
    }

    [Fact]
    public async Task Zero_budget_goes_to_the_caller_without_calling_the_model()
    {
        await using var first = new FaultyProvider(FaultyReply.ServerError());
        await using var second = new FaultyProvider(FaultyReply.ServerError());
        await using var host = Host(first, second, new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0m)));
        using var payer = LlmBudget.For(new("firma-bez-budzetu"));

        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>()
            .ExtractAsync<ExtractedDocument>(Document, Validate, ExtractedDocumentJson.Default.Options, Options, Ct));

        Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
        Assert.Empty(first.Requests);
        Assert.Empty(second.Requests);
    }

    [Fact]
    public async Task Other_errors_stay_a_failed_attempt_and_start_a_second_opinion()
    {
        await using var first = new FaultyProvider(FaultyReply.ServerError(503));
        await using var second = new FaultyProvider(FaultyReply.BadRequest());
        await using var host = Host(first, second);

        var result = await host.GetRequiredService<IZiarno>()
            .ExtractAsync<ExtractedDocument>(Document, Validate, ExtractedDocumentJson.Default.Options, Options, Ct);

        Assert.True(result.HasErrors);
        Assert.Null(result.Value);
        Assert.Collection(result.Attempts,
            a => Assert.Matches("^(ServerError|Unavailable): ", a.Error),
            a => Assert.StartsWith(nameof(LlmErrorKind.InvalidRequest), a.Error, StringComparison.Ordinal));
        Assert.Single(first.Requests);
        Assert.Single(second.Requests);
    }

    [Fact]
    public async Task Cancellation_stops_the_extraction_without_a_second_opinion()
    {
        await using var first = new FaultyProvider(FaultyReply.Silent());
        await using var second = new FaultyProvider(FaultyReply.ServerError());
        await using var host = Host(first, second);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.GetRequiredService<IZiarno>()
            .ExtractAsync<ExtractedDocument>(Document, Validate, ExtractedDocumentJson.Default.Options, Options, cancel.Token));

        Assert.Empty(second.Requests);
    }
}
