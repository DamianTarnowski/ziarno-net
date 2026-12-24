using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;

namespace Ziarno.Tests;

/// <summary>
/// Verification of the context of a background job: the payload is compared with the trusted job record, the application rule runs after
/// the comparison, a refusal is a result with a code, an exception from the rule propagates, and the context is not set.
/// Also covers writing and reading <see cref="ZiarnoContext"/> with plain System.Text.Json in the shape of a job queue payload.
/// </summary>
public sealed class ZiarnoContextVerifierTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ZiarnoContext Captured = new("le:firma-a", "jan", "jev") { AiOperation = new AiOperationContext("op-1", "wiedza.indeksowanie") };

    [Fact]
    public async Task Without_a_rule_a_matching_context_passes_unchanged_and_sets_nothing()
    {
        var check = await new ZiarnoContextVerifier().VerifyAsync(Captured, "le:firma-a", "jan", Ct);

        Assert.True(check.IsVerified);
        Assert.Same(Captured, check.Context);
        Assert.Null(check.Refusal);
        Assert.Null(LlmBudget.Subject);   // verification does not enter the context; the caller does that with Use()
    }

    [Fact]
    public async Task Missing_context_payer_mismatch_and_user_mismatch_are_refusals_with_a_code()
    {
        var verifier = new ZiarnoContextVerifier();

        var missing = await verifier.VerifyAsync(null, "le:firma-a", "jan", Ct);
        var tenant = await verifier.VerifyAsync(Captured, "le:firma-b", "jan", Ct);
        var user = await verifier.VerifyAsync(Captured, "le:firma-a", "anna", Ct);

        Assert.Equal(ZiarnoContextRefusalCode.Missing, missing.Refusal!.Code);
        Assert.Equal(ZiarnoContextRefusalCode.TenantMismatch, tenant.Refusal!.Code);
        Assert.Equal(ZiarnoContextRefusalCode.UserMismatch, user.Refusal!.Code);
        Assert.All(new[] { missing, tenant, user }, r =>
        {
            Assert.False(r.IsVerified);
            Assert.Null(r.Context);
            Assert.False(string.IsNullOrWhiteSpace(r.Refusal!.Reason));
        });
    }

    [Theory]
    [InlineData("LE:firma-a", "jan")]        // letter case: the comparison is exact
    [InlineData(" le:firma-a", "jan")]       // no trimming
    [InlineData("le:firma-a", "Jan")]
    [InlineData("le:firma-a", null)]         // job without a user, payload with a user
    [InlineData("le:firma-a", "")]           // an empty string is not null
    public async Task Exact_comparison_null_equals_only_null(string tenant, string? user)
    {
        var check = await new ZiarnoContextVerifier().VerifyAsync(Captured, tenant, user, Ct);

        Assert.False(check.IsVerified);
    }

    [Fact]
    public async Task Job_without_a_user_passes_when_the_payload_has_none_either_and_the_payer_is_required()
    {
        var verifier = new ZiarnoContextVerifier();

        Assert.True((await verifier.VerifyAsync(new ZiarnoContext("le:firma-a"), "le:firma-a", null, Ct)).IsVerified);
        // An empty payer in the job record is a program error, not a refusal; otherwise a payload without a payer would pass as null == null.
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await verifier.VerifyAsync(new ZiarnoContext(null), null!, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await verifier.VerifyAsync(new ZiarnoContext(""), "", null, Ct));
        Assert.Equal(
            ZiarnoContextRefusalCode.TenantMismatch,
            (await verifier.VerifyAsync(new ZiarnoContext(null, "jan"), "le:firma-a", "jan", Ct)).Refusal!.Code);   // payload without a payer
        Assert.Equal(
            ZiarnoContextRefusalCode.UserMismatch,
            (await verifier.VerifyAsync(new ZiarnoContext("le:firma-a"), "le:firma-a", "jan", Ct)).Refusal!.Code);   // job with a user, payload without one
    }

    [Fact]
    public async Task Rule_runs_only_after_the_comparison_and_may_set_the_decision_model_from_settings()
    {
        var calls = 0;
        var verifier = new ZiarnoContextVerifier((context, _) =>
        {
            calls++;
            return ValueTask.FromResult(ZiarnoContextVerification.Verified(context with { DecisionModel = "decision1" }));
        });

        var forged = await verifier.VerifyAsync(Captured, "le:firma-b", "jan", Ct);
        Assert.Equal(0, calls);   // a forged payload does not reach the rule (no queries to the application database)
        Assert.Equal(ZiarnoContextRefusalCode.TenantMismatch, forged.Refusal!.Code);

        var check = await verifier.VerifyAsync(Captured, "le:firma-a", "jan", Ct);
        Assert.Equal(1, calls);
        Assert.Equal("decision1", check.Context!.DecisionModel);   // not "jev" from the payload
        Assert.Equal(Captured.AiOperation, check.Context.AiOperation);
    }

    [Fact]
    public async Task Refusal_by_the_rule_carries_the_application_reason()
    {
        var verifier = new ZiarnoContextVerifier((_, _) => ValueTask.FromResult(ZiarnoContextVerification.Denied("The person no longer belongs to the company.")));

        var check = await verifier.VerifyAsync(Captured, "le:firma-a", "jan", Ct);

        Assert.False(check.IsVerified);
        Assert.Equal(new ZiarnoContextRefusal(ZiarnoContextRefusalCode.Denied, "The person no longer belongs to the company."), check.Refusal);
    }

    [Fact]
    public async Task Exception_and_cancellation_of_the_rule_propagate_to_the_caller_and_are_not_a_refusal()
    {
        var failing = new ZiarnoContextVerifier((_, _) => throw new TimeoutException("the application database does not respond"));
        await Assert.ThrowsAsync<TimeoutException>(async () => await failing.VerifyAsync(Captured, "le:firma-a", "jan", Ct));

        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        var cancellable = new ZiarnoContextVerifier(async (context, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return ZiarnoContextVerification.Verified(context);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancellable.VerifyAsync(Captured, "le:firma-a", "jan", cancel.Token));
    }

    [Fact]
    public async Task Rule_must_not_change_the_payer_or_the_user()
    {
        var verifier = new ZiarnoContextVerifier((context, _) => ValueTask.FromResult(ZiarnoContextVerification.Verified(context with { Tenant = "le:firma-b" })));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await verifier.VerifyAsync(Captured, "le:firma-a", "jan", Ct));

        var nullResult = new ZiarnoContextVerifier((_, _) => ValueTask.FromResult<ZiarnoContextVerification>(null!));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await nullResult.VerifyAsync(Captured, "le:firma-a", "jan", Ct));
    }

    [Fact]
    public async Task Rule_from_DI_gets_the_services_of_the_job_scope()
    {
        var services = new ServiceCollection();
        services.AddScoped<Membership>();
        services.AddZiarno(o => { }).AddContextVerifier(async (sp, context, ct) =>
            await sp.GetRequiredService<Membership>().IsMemberAsync(context.Tenant!, context.User!, ct)
                ? ZiarnoContextVerification.Verified(context)
                : ZiarnoContextVerification.Denied("detached from the company"));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await using var scope = provider.CreateAsyncScope();
        var verifier = scope.ServiceProvider.GetRequiredService<ZiarnoContextVerifier>();
        scope.ServiceProvider.GetRequiredService<Membership>().Members.Add(("le:firma-a", "jan"));

        Assert.True((await verifier.VerifyAsync(Captured, "le:firma-a", "jan", Ct)).IsVerified);
        Assert.Equal("detached from the company", (await verifier.VerifyAsync(Captured with { User = "anna" }, "le:firma-a", "anna", Ct)).Refusal!.Reason);
    }

    [Fact]
    public async Task Verified_context_is_entered_with_a_synchronous_Use()
    {
        var check = await new ZiarnoContextVerifier().VerifyAsync(Captured, "le:firma-a", "jan", Ct);

        using (check.Context!.Use())
        {
            Assert.Equal(new BudgetSubject("le:firma-a", "jan"), LlmBudget.Subject);
            Assert.Equal("op-1", AiOperationScope.Current!.Id);
        }

        Assert.Null(LlmBudget.Subject);
    }

    // --- Writing and reading the context in a queue payload (plain System.Text.Json, no custom converters) ---

    /// <summary>A payload in the shape used by an application's job queue (<c>JsonSerializerOptions.Web</c>, with an AI operation).</summary>
    private const string OrderPayloadJson =
        """{"tenant":"le:0193a1b2-0000-7000-8000-000000000001","user":"0193a1b2-0000-7000-8000-0000000000aa","decisionModel":"decision1","aiOperation":{"id":"0193a1b2-0000-7000-8000-0000000000ff","name":"wiedza.indeksowanie","parentId":null,"version":null}}""";

    [Fact]
    public void Previously_stored_payload_is_readable_and_round_trips()
    {
        var restored = JsonSerializer.Deserialize<ZiarnoContext>(OrderPayloadJson, JsonSerializerOptions.Web)!;

        Assert.Equal("le:0193a1b2-0000-7000-8000-000000000001", restored.Tenant);
        Assert.Equal("0193a1b2-0000-7000-8000-0000000000aa", restored.User);
        Assert.Equal("decision1", restored.DecisionModel);
        Assert.Equal(new AiOperationContext("0193a1b2-0000-7000-8000-0000000000ff", "wiedza.indeksowanie"), restored.AiOperation);

        // A new write has the same shape (no fields are added to the record) and reads back to the same record.
        var json = JsonSerializer.Serialize(restored, JsonSerializerOptions.Web);
        Assert.Equal(OrderPayloadJson, json);
        Assert.Equal(restored, JsonSerializer.Deserialize<ZiarnoContext>(json, JsonSerializerOptions.Web));

        // The default options (PascalCase) and a payload with only the payer also work without converters.
        var pascal = JsonSerializer.Serialize(Captured);
        Assert.Equal(Captured, JsonSerializer.Deserialize<ZiarnoContext>(pascal));
        var minimal = JsonSerializer.Deserialize<ZiarnoContext>("""{"tenant":"le:firma-a"}""", JsonSerializerOptions.Web)!;
        Assert.Equal(new ZiarnoContext("le:firma-a"), minimal);
    }

    private sealed class Membership
    {
        public HashSet<(string Tenant, string User)> Members { get; } = [];

        public async ValueTask<bool> IsMemberAsync(string tenant, string user, CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            return Members.Contains((tenant, user));
        }
    }
}
