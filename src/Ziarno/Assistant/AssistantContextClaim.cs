using System.Text.Json;

namespace Ziarno.Assistant;

/// <summary>
/// Bounded description of a place in the application, given by the client. The screen, UI revision, resource identifiers and other data
/// are untrusted claims: the server determines access and reads its own data before it builds a snapshot.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed class AssistantContextClaim
{
    /// <summary>Maximum size of the input JSON object in UTF-8 bytes, including its whitespace.</summary>
    public const int MaxDataBytes = 8 * 1024;

    /// <param name="screen">Screen key of up to 200 characters, without control characters; it is not a permission or an address to execute.</param>
    /// <param name="clientRevision">UI revision of up to 128 characters, for example changed on navigation or on a step change; it is not the version of the server data.</param>
    /// <param name="data">JSON object, for example resource hints, a filter, offline state or unsaved fields. No secrets and no DOM dump.</param>
    public AssistantContextClaim(string screen, string clientRevision, JsonElement data)
    {
        Screen = AssistantValues.Text(screen, nameof(screen), 200);
        ClientRevision = AssistantValues.Text(clientRevision, nameof(clientRevision), 128);
        Data = AssistantValues.CopyData(data, nameof(data), MaxDataBytes);
    }

    public string Screen { get; }

    public string ClientRevision { get; }

    /// <summary>Independent copy of the client's object; it outlives the disposal of the client's JsonDocument.</summary>
    public JsonElement Data { get; }
}
