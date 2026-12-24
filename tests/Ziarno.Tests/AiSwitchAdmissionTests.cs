using Ziarno.Activities;
using Ziarno.Audit;

#pragma warning disable ZIARNO008, ZIARNO026 // The switch and the audit journal are experimental.

namespace Ziarno.Tests;

public sealed class AiSwitchAdmissionTests
{
    private static AiSwitchScope Target(string? role) => new("firma", "zakupy", "analiza", Role: role, Team: "grupa", Category: "plik");

    [Theory]
    [InlineData("kupiec")]
    [InlineData(null)]
    public async Task Selection_before_the_queue_state_changes_also_sees_an_additional_role(string? role)
    {
        var gate = new Observer();
        var source = new[] { "kupiec", "admin", "kupiec" };
        using var payer = new ZiarnoContext("firma", "user") { Scope = "sprawa" }.Use();
        using var actor = new AiAuditContext("firma", "user", "sprawa") { Role = role, Roles = source, Team = "grupa" }.Use();
        using var operation = AiOperationScope.Begin("analiza");
        var target = Target(role);
        using var active = target.Use();
        source[1] = "zmieniono";
        await using var permit = await AiSwitchScope.TryEnterCurrentAsync(gate, TestContext.Current.CancellationToken);
        Assert.Same(gate, permit);
        Assert.Null(target.Roles);
        var saved = Assert.Single(gate.Seen);
        Assert.Equal(role, saved.Role);
        Assert.Equal(["admin", "kupiec"], saved.Roles);
    }

    [Fact]
    public async Task A_change_of_person_or_operation_or_a_list_of_other_roles_does_not_grant_admission()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new Observer();
        Assert.Null(await AiSwitchScope.TryEnterCurrentAsync(gate, ct));
        using var payer = new ZiarnoContext("firma", "user").Use();
        var context = new AiAuditContext("firma", "user") { Role = "kupiec", Roles = ["kupiec", "admin"], Team = "grupa" };
        using var actor = context.Use();
        using var operation = AiOperationScope.Begin("analiza");
        using (Target("kupiec").Use())
        {
            using (new ZiarnoContext("firma", "kto-inny").Use())
                Assert.Null(await AiSwitchScope.TryEnterCurrentAsync(gate, ct));
            using ((context with { Roles = ["kupiec"] }).Use())
                Assert.Null(await AiSwitchScope.TryEnterCurrentAsync(gate, ct));
            using (AiOperationScope.Begin("analiza"))
                Assert.Null(await AiSwitchScope.TryEnterCurrentAsync(gate, ct));
        }
        Assert.Null(await AiSwitchScope.TryEnterCurrentAsync(gate, ct));
        Assert.Empty(gate.Seen);
    }

    [Fact]
    public async Task After_the_scope_closes_a_child_task_does_not_get_admission()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new Observer();
        using var payer = new ZiarnoContext("firma", "user").Use();
        using var actor = new AiAuditContext("firma", "user") { Role = "kupiec", Team = "grupa" }.Use();
        using var operation = AiOperationScope.Begin("analiza");
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<IAsyncDisposable?> child;
        using (Target("kupiec").Use())
        {
            child = Task.Run(async () =>
            {
                await resume.Task.WaitAsync(ct);
                return await AiSwitchScope.TryEnterCurrentAsync(gate, ct);
            }, ct);
        }
        resume.SetResult();
        Assert.Null(await child.WaitAsync(ct));
        Assert.Empty(gate.Seen);
    }

    private sealed class Observer : IAiSwitchGate, IAsyncDisposable
    {
        public List<AiSwitchScope> Seen { get; } = [];

        public ValueTask<IAsyncDisposable?> TryEnterAsync(AiSwitchScope target, CancellationToken cancellationToken = default)
        {
            Seen.Add(target);
            return ValueTask.FromResult<IAsyncDisposable?>(this);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
