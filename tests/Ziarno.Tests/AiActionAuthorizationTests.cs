using Ziarno.Audit;
using Ziarno.Tools;
using Ziarno.Tools.Execution;

namespace Ziarno.Tests;

/// <summary>Every consent that can be issued can be read back, also with long names of approvers outside ASCII.</summary>
public sealed class AiActionAuthorizationTests
{
    private sealed class Sink : IAiAuditSink
    {
        public List<AiAuditEvent> Events { get; } = [];

        public Action? OnRecord { get; set; }

        public ValueTask RecordAsync(AiAuditEvent auditEvent, CancellationToken cancellationToken)
        {
            OnRecord?.Invoke();
            Events.Add(auditEvent);
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(1, 5, 2)]
    [InlineData(3, 180, 2)]
    [InlineData(8, 200, 100)]   // the longest consent the issuer accepts
    public async Task A_consent_with_long_approver_names_authorizes_the_action(int approvers, int nameLength, int versionLength)
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new AiActionAuthorization(new byte[32]);
        var action = new AiActionEnvelope("t1", "s1", "a1", "1", "send", "author", "x@example.invalid", "body"u8);
        var policy = new AiActionPolicy(new string('ż', versionLength), ToolWriteMode.Suggest, TwoApprovers: approvers > 1);
        var names = "ĄĆĘŁŃÓŚŹ"[..approvers].Select(letter => new string(letter, nameLength)).ToArray();
        var actor = new AiAuditContext("t1", names[0], "s1");

        var token = await gate.IssueAsync(action, policy, names, DateTimeOffset.UtcNow.AddHours(1), actor, new Sink(), ct);
        await gate.AuthorizeQueueAsync(action, token, actor, new Sink(), _ => ValueTask.FromResult(policy), (_, _) => ValueTask.FromResult(true), ct);
    }

    /// <summary>One server issues the consent, another one with a slightly slower clock checks it.</summary>
    [Theory]
    [InlineData(30, true)]
    [InlineData(90, false)]
    public async Task A_small_difference_between_server_clocks_does_not_refuse_a_consent(int seconds, bool accepted)
    {
        var ct = TestContext.Current.CancellationToken;
        var (gate, action, policy, actor, token) = await ApprovedAsync(ct);
        var other = new AiActionAuthorization(new byte[32], new Clock(DateTimeOffset.UtcNow.AddSeconds(-seconds)));

        var check = other.AuthorizeQueueAsync(action, token, actor, new Sink(), _ => ValueTask.FromResult(policy), (_, _) => ValueTask.FromResult(true), ct);

        if (accepted) await check;
        else await Assert.ThrowsAsync<UnauthorizedAccessException>(() => check);
    }

    /// <summary>The recipient refused access to a file; nobody refused the approval, so the audit must not say so.</summary>
    [Fact]
    public async Task Access_denied_to_the_effect_is_not_recorded_as_a_refused_approval()
    {
        var ct = TestContext.Current.CancellationToken;
        var (gate, action, policy, actor, token) = await ApprovedAsync(ct);
        var (sink, journal) = (new Sink(), new InMemoryToolExecutionJournal());

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => gate.ExecuteAsync(action, token, journal, actor, sink,
            _ => ValueTask.FromResult(policy), (_, _) => ValueTask.FromResult(true), (_, _) => throw new UnauthorizedAccessException("the file is read-only"), cancellationToken: ct));

        Assert.Equal(["application.action.authorized"], sink.Events.Select(e => e.Type));
        Assert.Equal(ToolExecutionState.Uncertain, (await journal.GetAsync("t1", action.ExecutionId, ct))?.State);
    }

    private static async Task<(AiActionAuthorization Gate, AiActionEnvelope Action, AiActionPolicy Policy, AiAuditContext Actor, string Token)> ApprovedAsync(CancellationToken ct)
    {
        var gate = new AiActionAuthorization(new byte[32]);
        var action = new AiActionEnvelope("t1", "s1", "a1", "1", "send", "author", "x@example.invalid", "body"u8);
        var policy = new AiActionPolicy("p1", ToolWriteMode.Suggest);
        var actor = new AiAuditContext("t1", "u1", "s1");
        return (gate, action, policy, actor, await gate.IssueAsync(action, policy, ["u1"], DateTimeOffset.UtcNow.AddHours(1), actor, new Sink(), ct));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task An_oversized_token_is_refused()
    {
        var action = new AiActionEnvelope("t1", "s1", "a1", "1", "send", "author", "x@example.invalid", "body"u8);
        var policy = new AiActionPolicy("p1", ToolWriteMode.Suggest);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new AiActionAuthorization(new byte[32]).AuthorizeQueueAsync(
            action, new string('A', 20_000), new AiAuditContext("t1", "u1", "s1"), new Sink(), _ => ValueTask.FromResult(policy),
            (_, _) => ValueTask.FromResult(true), TestContext.Current.CancellationToken));
    }

    /// <summary>The audit or the policy failed right before the action itself: nothing has started, so the same consent allows it again.</summary>
    [Theory]
    [InlineData("audit")]
    [InlineData("policy")]
    [InlineData("cancelled")]
    public async Task Approved_action_that_did_not_start_runs_on_the_next_attempt(string broken)
    {
        var ct = TestContext.Current.CancellationToken;
        var (gate, action, policy, actor, token) = await ApprovedAsync(ct);
        var (journal, effects, policyReads) = (new InMemoryToolExecutionJournal(), 0, 0);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sink = new Sink
        {
            OnRecord = broken switch
            {
                "audit" => () => throw new IOException("The audit database is restarting."),
                "cancelled" => stop.Cancel,
                _ => null,
            },
        };
        Task<ToolStoredResult> Run(CancellationToken token2) => gate.ExecuteAsync(action, token, journal, actor, sink,
            _ => ++policyReads == 2 && broken == "policy" ? throw new TimeoutException("The policy database is restarting.") : ValueTask.FromResult(policy),
            (_, _) => ValueTask.FromResult(true),
            (_, _) => { effects++; return Task.FromResult(ToolStoredResult.FromValue("sent")); }, cancellationToken: token2);

        await Assert.ThrowsAnyAsync<Exception>(() => Run(stop.Token));
        Assert.Equal(0, effects);
        sink.OnRecord = null;
        await Run(ct);
        await Run(ct);   // the third attempt gets the saved result

        Assert.Equal(1, effects);
        Assert.Equal(ToolExecutionState.Succeeded, (await journal.GetAsync("t1", action.ExecutionId, ct))?.State);
    }
}
