using System.Security.Cryptography;
using System.Text.Json;
using Ziarno.Audit;

namespace Ziarno.Providers;

internal static class LiteLlmEgressContext
{
    internal const string Header = "x-ziarno-egress-context";

    internal static void Sign(HttpRequestMessage request, LiteLlmDataClassPolicy.Deployment route, string classification,
        string protocol, int replacements, byte[] key)
    {
        if (AiAuditContext.Current is not { User: { } user, Scope: { } scope } origin)
            throw LiteLlmDataClassPolicy.Refused("The egress register has no tenant, user and case context.");
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("schema", 1);
            json.WriteString("operation", Guid.NewGuid());
            if (AiOperationScope.Current is { } operation) json.WriteString("applicationOperation", operation.Id);
            json.WriteNumber("issued", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            json.WriteString("tenant", origin.Tenant);
            json.WriteString("user", user);
            json.WriteString("scope", scope);
            json.WriteString("deployment", route.Pin.DeploymentId);
            json.WriteString("alias", route.Pin.Alias);
            json.WriteString("model", route.Pin.UpstreamModel);
            json.WriteString("revision", route.Pin.ModelRevision);
            json.WriteString("zone", route.Zone switch
            {
                LiteLlmDataZone.Local => "local",
                LiteLlmDataZone.EuropeanUnion => "eu",
                LiteLlmDataZone.Other => "other",
                _ => throw LiteLlmDataClassPolicy.Refused("Unrecognized egress register zone."),
            });
            json.WriteString("classification", classification);
            json.WriteString("protocol", protocol);
            json.WriteNumber("replacements", replacements);
            json.WriteEndObject();
        }
        var bytes = buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length));
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        mac.AppendData("ziarno-egress-context-v1\n"u8);
        mac.AppendData(bytes);
        var stamp = Convert.ToBase64String(bytes) + "." + Convert.ToHexStringLower(mac.GetHashAndReset());
        request.Headers.Remove(Header);
        if (!request.Headers.TryAddWithoutValidation(Header, stamp))
            throw LiteLlmDataClassPolicy.Refused("The proof of egress origin cannot be attached.");
    }
}
