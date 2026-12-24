using Ziarno.Audit;
using Ziarno.Budgets;

namespace Ziarno.Tests;

public sealed class AiApplicationAccessAuditTests
{
    [Fact]
    public void Refusal_keeps_the_identity_and_correlation_of_the_checked_operation()
    {
        using var tenant = LlmBudget.For(new BudgetSubject("firma", "osoba") { Scope = "sprawa" });
        using var operation = AiOperationScope.Begin("analiza", "operacja-1");
        var origin = new AiAuditContext("firma", "osoba", "sprawa")
        {
            Role = "kupiec",
            SourceAddress = "127.0.0.1",
        };

        var audit = AiAuditEvent.AccessDenied(origin, "analiza", "ai_role");

        Assert.Equal("application.access.denied", audit.Type);
        Assert.Equal("denied", audit.Document.GetProperty("outcome").GetString());
        Assert.Equal("operacja-1", audit.Document.GetProperty("correlation").GetString());
        Assert.Equal("osoba", audit.Document.GetProperty("user").GetString());
        Assert.Equal("kupiec", audit.Document.GetProperty("role").GetString());
        Assert.Equal("ai_role", audit.Document.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("inna-firma")]
    [InlineData("nieustalona")]
    public void Refusal_without_identity_does_not_take_over_a_person_or_a_correlation(string tenantId)
    {
        using var tenant = LlmBudget.For(new BudgetSubject("inna-firma", "inna-osoba"));
        using var operation = AiOperationScope.Begin("odczyt", "inna-operacja");
        var audit = AiAuditEvent.AccessDenied(new(tenantId), "logowanie", "auth_denied");

        Assert.False(audit.Document.TryGetProperty("user", out _));
        Assert.False(audit.Document.TryGetProperty("role", out _));
        Assert.Equal(audit.Id.ToString("N"), audit.Document.GetProperty("correlation").GetString());
        Assert.Throws<ArgumentException>(() => AiAuditEvent.AccessDenied(new("nieustalona"), "logowanie", "komunikat z treścią"));
    }
}
