using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Audit;
using Ziarno.Budgets;
using Ziarno.Pipeline;

namespace Ziarno.Tests;

public sealed class UsageAttributionTests
{
    [Fact]
    public async Task Record_keeps_the_role_and_team_from_the_time_of_the_call()
    {
        using var ledger = UsageScope.Begin();
        using var payer = LlmBudget.For(new BudgetSubject("firma", "osoba") { Scope = "sprawa" });
        var reporter = new SinkUsageReporter([], NullLogger.Instance, telemetryEnabled: false);

        using (new AiAuditContext("firma", "osoba", "sprawa") { Role = "analityk", Team = "zakupy", DataClass = "jawne" }.Use())
            await reporter.ReportAsync(Record("wrazliwe"), TestContext.Current.CancellationToken);

        using (new AiAuditContext("firma", "osoba", "sprawa") { Role = "kierownik", Team = "finanse" }.Use())
            await reporter.ReportAsync(Record("jawne"), TestContext.Current.CancellationToken);

        Assert.Collection(ledger.Records,
            first => Assert.Equal(("analityk", "zakupy", "wrazliwe"), (first.Role, first.Team, first.DataClass)),
            second => Assert.Equal(("kierownik", "finanse", "jawne"), (second.Role, second.Team, second.DataClass)));
    }

    [Theory]
    [InlineData("inna", "osoba", "sprawa")]
    [InlineData("firma", "inna", "sprawa")]
    [InlineData("firma", "osoba", "inna")]
    public async Task Different_actor_or_scope_does_not_inherit_the_role_and_team(string tenant, string user, string scope)
    {
        using var ledger = UsageScope.Begin();
        using var actor = new AiAuditContext("firma", "osoba", "sprawa") { Role = "analityk", Team = "zakupy" }.Use();
        using var payer = LlmBudget.For(new BudgetSubject(tenant, user) { Scope = scope });
        var reporter = new SinkUsageReporter([], NullLogger.Instance, telemetryEnabled: false);

        await reporter.ReportAsync(Record("wrazliwe"), TestContext.Current.CancellationToken);

        var actual = Assert.Single(ledger.Records);
        Assert.Equal((tenant, user), (actual.Tenant, actual.User));
        Assert.Null(actual.Role);
        Assert.Null(actual.Team);
        Assert.Equal("wrazliwe", actual.DataClass);
    }

    [Fact]
    public void Different_classes_stay_with_the_attempts_without_a_single_record_class()
    {
        using var ledger = UsageScope.Begin();
        UsageScope.Record(Record("jawne", "wrazliwe"));
        var actual = Assert.Single(ledger.Records);
        Assert.Null(actual.DataClass);
        Assert.Equal(new[] { "jawne", "wrazliwe" }, actual.LiteLlmCalls!.Select(call => call.DataClass));
    }

    [Fact]
    public void Class_and_outcome_are_assigned_to_the_right_attempt_when_responses_arrive_out_of_order()
    {
        using var counter = ModelTransportObservation.Start(supported: true);
        using var flow = counter.Enter();
        var deployment = new LiteLlmModelPin
        {
            Alias = "local-app", DeploymentId = "lokalny-1", UpstreamModel = "model",
            ModelRevision = "r2", ConfigurationRevision = "qa-r3", GatewayVersion = "1.112.2",
        };
        var first = ModelTransportObservation.StartLiteLlmCall(verifiedDeployment: deployment, dataClass: "wrazliwe")!;
        var second = ModelTransportObservation.StartLiteLlmCall(verifiedDeployment: deployment, dataClass: "jawne")!;

        using var accepted = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        accepted.Headers.TryAddWithoutValidation("x-litellm-call-id", "druga");
        second.Accept(accepted);
        first.MarkOutcomeUnknown();

        var properties = new AdditionalPropertiesDictionary();
        counter.Transfer(properties);
        Assert.Collection(ModelTransportObservation.ReadLiteLlm(properties)!,
            item =>
            {
                Assert.Equal(("wrazliwe", "r2", "qa-r3"), (item.DataClass, item.PinnedModelRevision, item.PinnedConfigurationRevision));
                Assert.True(item.OutcomeUnknown);
                Assert.Null(item.CallId);
            },
            item =>
            {
                Assert.Equal(("jawne", "druga"), (item.DataClass, item.CallId));
                Assert.False(item.OutcomeUnknown);
            });
    }

    [Fact]
    public async Task Finished_record_does_not_get_labels_from_the_current_operation()
    {
        using var ledger = UsageScope.Begin();
        using var payer = LlmBudget.For(new BudgetSubject("firma", "osoba") { Scope = "inna-sprawa" });
        using var actor = new AiAuditContext("firma", "osoba", "inna-sprawa") { Role = "kierownik", Team = "projekt" }.Use();
        var reporter = new SinkUsageReporter([], NullLogger.Instance, telemetryEnabled: false);
        var ct = TestContext.Current.CancellationToken;

        await reporter.ReportAsync(Record("jawne") with { Tenant = "firma", User = "osoba" }, ct);
        await reporter.ReportAsync(Record("jawne") with { User = "pierwotny-aktor" }, ct);
        await reporter.ReportAsync(Record("jawne") with { Role = "dawna-rola" }, ct);

        Assert.Collection(ledger.Records,
            item => Assert.Equal(("osoba", (string?)null, (string?)null), (item.User, item.Role, item.Team)),
            item => Assert.Equal(("pierwotny-aktor", (string?)null, (string?)null), (item.User, item.Role, item.Team)),
            item => Assert.Equal(("osoba", "dawna-rola", (string?)null), (item.User, item.Role, item.Team)));
    }

    private static LlmUsageRecord Record(params string[] dataClasses) => new()
    {
        Task = "odczyt",
        Model = "lokalny",
        Provider = "bramka",
        LiteLlmCalls = dataClasses.Select(value => new LiteLlmCall
        {
            ClientAttemptId = Guid.NewGuid().ToString("N"),
            DataClass = value,
        }).ToArray(),
    };
}
