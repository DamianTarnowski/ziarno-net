using Ziarno.Activities;
using Ziarno.Audit;

namespace Ziarno.Tests;

/// <summary>The audit event for a permit of the AI switch released by an administrator, in both audit schemas.</summary>
public sealed class AiSwitchPermitAuditTests
{
    private static readonly AiSwitchScope Target = new("tenant-1", "offers", "analysis", Role: "buyer", Team: "purchasing", Category: "analysis");

    [Theory]
    [InlineData(2, "type", "outcome", "released", "permit_id", "admitted_at", "permit_roles", "rule_scope", "function", "user", "role")]
    [InlineData(1, "typ", "wynik", "zwolniono", "id_dopuszczenia", "czas_dopuszczenia", "role_dopuszczenia", "zakres_reguly", "funkcja", "uzytkownik", "rola")]
    public void Permit_release_event_identifies_the_permit_the_scope_and_the_administrator(
        int schema, string type, string outcome, string released, string permit, string admittedAt, string permitRoles, string scope, string function,
        string user, string role)
    {
        using var version = AiAuditSchema.Use(schema);
        var id = Guid.CreateVersion7();
        var author = new AiAuditContext("operator", "admin", "control") { Role = "administrator" };

        var root = AiAuditEvent.SwitchPermitReleased(author, id, Target, new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.FromHours(1))).Document;

        Assert.Equal("ai.switch.permit.released", root.GetProperty(type).GetString());
        Assert.Equal(released, root.GetProperty(outcome).GetString());
        Assert.Equal(id, root.GetProperty(permit).GetGuid());
        Assert.Equal(new DateTime(2026, 12, 23, 9, 0, 0, DateTimeKind.Utc), root.GetProperty(admittedAt).GetDateTimeOffset().UtcDateTime);
        Assert.Equal("analysis", root.GetProperty(scope).GetProperty(function).GetString());
        Assert.Equal("admin", root.GetProperty(user).GetString());
        Assert.Equal("administrator", root.GetProperty(role).GetString());
        Assert.False(root.TryGetProperty(permitRoles, out _));

        var withRoles = AiAuditEvent.SwitchPermitReleased(author, id, Target, DateTimeOffset.UtcNow, ["buyer", "controller"]).Document;
        Assert.Equal(["buyer", "controller"], withRoles.GetProperty(permitRoles).EnumerateArray().Select(static item => item.GetString()!));
        Assert.Throws<ArgumentException>(() => AiAuditEvent.SwitchPermitReleased(author with { Role = null }, id, Target, DateTimeOffset.UtcNow));
    }
}
