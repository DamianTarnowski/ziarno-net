using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Audit;
using Ziarno.Budgets;

namespace Ziarno.Tests;

public sealed class AiAuditScopeTests
{
    [Fact]
    public async Task Closed_audit_context_does_not_come_back_in_a_background_task()
    {
        var ct = TestContext.Current.CancellationToken;
        using var outer = new AiAuditContext("qa-firma", "qa-osoba", "qa-sprawa-1").Use();
        using var inner = new AiAuditContext("qa-firma", "qa-osoba", "qa-sprawa-2").Use();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var child = Task.Run(async () =>
        {
            Assert.Equal("qa-sprawa-2", AiAuditContext.Current?.Scope);
            ready.SetResult();
            await resume.Task.WaitAsync(ct);
            return AiAuditContext.Current;
        }, ct);
        await ready.Task.WaitAsync(ct);
        outer.Dispose();
        Assert.Equal("qa-sprawa-2", AiAuditContext.Current?.Scope);
        inner.Dispose();
        outer.Dispose();
        Assert.Null(AiAuditContext.Current);
        resume.SetResult();
        Assert.Null(await child.WaitAsync(ct));
    }

    [Theory]
    [InlineData("wrazliwe", "wrazliwe", "wrazliwe")]
    [InlineData("jawne", "wrazliwe", null)]
    [InlineData(null, "wrazliwe", null)]
    [InlineData(null, null, "jawne")]
    [InlineData(" ", null, "jawne")]
    [InlineData(" wrazliwe ", null, null)]
    [InlineData("wrazliwe", null, null)]
    public async Task Audit_class_matches_the_transport_class(string? first, string? second, string? expected)
    {
        var subject = new BudgetSubject("qa-firma", "qa-osoba") { Scope = "qa-sprawa" };
        using var origin = new AiAuditContext(subject.Tenant, subject.User, subject.Scope) { DataClass = "jawne" }.Use();
        var sink = new AuditSink();
        var emitter = new AiAuditEmitter([sink], NullLogger<AiAuditEmitter>.Instance);
        var record = new LlmUsageRecord
        {
            Tenant = subject.Tenant, User = subject.User, Task = "odczyt", Provider = "bramka", Model = "model",
            Timestamp = DateTimeOffset.UtcNow, DataClass = "jawne",
            LiteLlmCalls =
            [
                new() { ClientAttemptId = "pierwsza", DataClass = first, StatusCode = 503 },
                new() { ClientAttemptId = "druga", DataClass = second, StatusCode = 200 },
            ],
        };

        await emitter.ModelAsync(record, subject);

        var document = Assert.Single(sink.Events).Document;
        var model = document.GetProperty("model");
        Assert.Equal(expected, ReadClass(model));
        Assert.Equal(new[] { ValidClass(first), ValidClass(second) },
            document.GetProperty("attempts").EnumerateArray().Select(ReadClass).ToArray());

        static string? ReadClass(JsonElement fields)
        {
            if (!fields.TryGetProperty("data_class", out var dataClass)) return null;
            Assert.Equal(JsonValueKind.String, dataClass.ValueKind);
            return dataClass.GetString();
        }

        static string? ValidClass(string? value) => value is "jawne" or "wrazliwe" ? value : null;
    }

    [Fact]
    public async Task Budget_warning_keeps_the_class_of_the_actual_send()
    {
        var context = new AiAuditContext("qa-firma", "qa-osoba", "qa-sprawa") { DataClass = "jawne" };
        var sink = new AuditSink();
        var emitter = new AiAuditEmitter([sink], NullLogger<AiAuditEmitter>.Instance);

        await emitter.BudgetKeyWarningAsync(context, "model", "wrazliwe", 8m, 10m);

        var audit = Assert.Single(sink.Events);
        Assert.Equal("budget.warning", audit.Type);
        Assert.Equal("wrazliwe", audit.Document.GetProperty("model").GetProperty("data_class").GetString());
    }

    private sealed class AuditSink : IAiAuditSink
    {
        public List<AiAuditEvent> Events { get; } = [];

        public ValueTask RecordAsync(AiAuditEvent auditEvent, CancellationToken cancellationToken)
        {
            Events.Add(auditEvent);
            return ValueTask.CompletedTask;
        }
    }
}
