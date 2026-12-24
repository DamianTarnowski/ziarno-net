using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>Application correlation without a model: flow isolation, queue, audit and JSON generated at compile time.</summary>
public sealed class AiOperationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Nesting_new_operations_and_an_explicit_resume_have_distinct_semantics()
    {
        Assert.Null(AiOperationScope.Current);
        using (AiOperationScope.Begin("sprawa", "case-1", "v2"))
        {
            var parent = AiOperationScope.Current!;
            var child = AiOperationScope.Begin("odczyt");
            Assert.NotEqual(parent.Id, AiOperationScope.Current!.Id);
            Assert.Equal(parent.Id, AiOperationScope.Current.ParentId);
            Assert.Null(AiOperationScope.Current.Version);
            child.Dispose();
            Assert.Same(parent, AiOperationScope.Current);

            var saved = new AiOperationContext("saved", "praca-w-tle") { ParentId = "inny-rodzic", Version = "v1" };
            using (AiOperationScope.Begin(saved))
            {
                child.Dispose(); // a second Dispose does not overwrite a later scope
                Assert.Same(saved, AiOperationScope.Current);
            }

            Assert.Same(parent, AiOperationScope.Current);
        }

        Assert.Null(AiOperationScope.Current);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("id\n2")]
    [InlineData("id\0x")]
    public void Identifiers_and_names_cannot_be_empty_or_contain_control_characters(string value)
    {
        Assert.Throws<ArgumentException>(() => new AiOperationContext(value, "nazwa"));
        Assert.Throws<ArgumentException>(() => new AiOperationContext("id", value));
        Assert.Throws<ArgumentException>(() => new AiOperationContext("id", "nazwa") { ParentId = value });
        Assert.Throws<ArgumentException>(() => new AiOperationContext("id", "nazwa") { Version = value });
    }

    [Fact]
    public void Limits_and_the_self_parent_rule_also_apply_to_with()
    {
        var context = new AiOperationContext(new string('i', 128), new string('n', 200)) { Version = new string('v', 100) };
        Assert.Throws<ArgumentException>(() => new AiOperationContext(new string('i', 129), "nazwa"));
        Assert.Throws<ArgumentException>(() => new AiOperationContext("id", new string('n', 201)));
        Assert.Throws<ArgumentException>(() => context with { ParentId = context.Id });
        Assert.Throws<ArgumentException>(() => context with { ParentId = new string('p', 129) });
        Assert.Throws<ArgumentException>(() => context with { Version = new string('v', 101) });
        Assert.Throws<ArgumentException>(() => context with { Version = "v\t2" });
        using var scope = AiOperationScope.Begin("rodzic", "same");
        Assert.Throws<ArgumentException>(() => AiOperationScope.Begin("dziecko", "same"));
    }

    [Fact]
    public async Task Concurrent_operations_do_not_mix_usage_and_an_explicit_record_context_wins()
    {
        var collector = new UsageCollector();
        var services = new ServiceCollection();
        services.AddZiarno(_ => { });
        services.AddSingleton<ILlmUsageSink>(collector);
        using var provider = services.BuildServiceProvider();
        var reporter = provider.GetRequiredService<ILlmUsageReporter>();
        var explicitOperation = new AiOperationContext("explicit", "wczesniejsza-operacja");
        using (AiOperationScope.Begin("rodzic", "parent"))
        {
            await Task.WhenAll(Enumerable.Range(0, 16).Select(async i =>
            {
                var id = "job-" + i;
                using var operation = AiOperationScope.Begin("zadanie", id);
                using var payer = LlmBudget.For(new BudgetSubject("firma-" + i));
                await Task.Yield();
                await reporter.ReportAsync(new LlmUsageRecord { Task = id, Model = "test", Provider = "test" }, Ct);
                Assert.Equal(id, AiOperationScope.Current!.Id);
            }));
            Assert.Equal("parent", AiOperationScope.Current!.Id);
            await reporter.ReportAsync(new LlmUsageRecord { Task = "jawna", Model = "test", Provider = "test", AiOperation = explicitOperation }, Ct);
        }

        Assert.Null(AiOperationScope.Current);
        Assert.Equal(17, collector.Records.Count);
        Assert.All(collector.Records.Where(r => r.Task != "jawna"), r =>
        {
            Assert.Equal(r.Task, r.AiOperation!.Id);
            Assert.Equal("parent", r.AiOperation.ParentId);
            Assert.Equal("firma-" + r.Task[4..], r.Tenant);
        });
        Assert.Same(explicitOperation, collector.Records.Single(r => r.Task == "jawna").AiOperation);
    }

    [Fact]
    public void Empty_context_removes_the_previous_payer_and_operation_and_dispose_does_not_overwrite_the_next_one()
    {
        using var payer = LlmBudget.For(new BudgetSubject("firma-a"));
        using var operation = AiOperationScope.Begin("pierwsza", "one");
        var empty = new ZiarnoContext(null).Use();
        Assert.Null(LlmBudget.Subject);
        Assert.Null(AiOperationScope.Current);
        Assert.Null(ZiarnoContext.Capture());
        empty.Dispose();
        Assert.Equal("firma-a", LlmBudget.Subject!.Tenant);
        Assert.Equal("one", AiOperationScope.Current!.Id);
        using var other = new ZiarnoContext("firma-b") { AiOperation = new("two", "druga") }.Use();
        empty.Dispose();
        Assert.Equal("firma-b", LlmBudget.Subject!.Tenant);
        Assert.Equal("two", AiOperationScope.Current!.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tool_audit_has_the_operation_from_the_start_also_after_nesting_and_cancellation(bool cancel)
    {
        var audit = new ToolAuditCollector();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var function = AIFunctionFactory.Create(new Func<CancellationToken, Task<string>>(async ct =>
        {
            using var child = AiOperationScope.Begin("wewnetrzna", "nested");
            await Task.Yield();
            if (cancel)
            {
                await cancellation.CancelAsync();
                ct.ThrowIfCancellationRequested();
            }

            return "wykonano";
        }), "zapisz");
        var tool = (AIFunction)new Toolbox().Write(function, trusted: true).For(new ToolContext("firma-a"), audit).Single();
        AiOperationContext expected;
        using (AiOperationScope.Begin("zewnetrzna", "outer"))
        {
            expected = AiOperationScope.Current!;
            if (cancel)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await tool.InvokeAsync(new AIFunctionArguments(), cancellation.Token));
            }
            else
            {
                await tool.InvokeAsync(new AIFunctionArguments(), cancellation.Token);
            }
        }

        var record = Assert.Single(audit.Records);
        Assert.Same(expected, record.AiOperation);
        Assert.Equal(!cancel, record.Success);
        Assert.False(audit.CancellationRequested);
    }

    private sealed class UsageCollector : ILlmUsageSink
    {
        public ConcurrentQueue<LlmUsageRecord> Records { get; } = new();

        public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
        {
            Records.Enqueue(record);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ToolAuditCollector : IToolAuditSink
    {
        public List<ToolAuditRecord> Records { get; } = [];
        public bool CancellationRequested { get; private set; }

        public ValueTask RecordAsync(ToolAuditRecord record, CancellationToken cancellationToken)
        {
            CancellationRequested = cancellationToken.IsCancellationRequested;
            Records.Add(record);
            return ValueTask.CompletedTask;
        }
    }
}

[JsonSerializable(typeof(ZiarnoContext))]
[JsonSerializable(typeof(AiOperationContext))]
internal sealed partial class AiOperationJson : JsonSerializerContext;
