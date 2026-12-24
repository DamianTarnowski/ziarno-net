using System.Buffers;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Audit;
using Ziarno.Providers;

namespace Ziarno.Tools;

/// <summary>Fingerprint of the declarations and schemas, and the tool list with pinned registry addresses.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed record ToolCatalogManifest(string Sha256, IReadOnlyList<string> ToolNames,
    IReadOnlyDictionary<string, Uri> ExternalDestinations);

public sealed partial class Toolbox
{
    private readonly Lock _catalogLock = new();
    private ExternalToolPolicy? _sealedPolicy;

    private sealed record ExternalToolPolicy(IReadOnlyList<(AIFunction Function, bool Writes, bool Trusted)> Tools,
        IReadOnlyDictionary<string, Uri> Destinations, Func<ToolContext, string, Uri, CancellationToken, ValueTask<bool>>? Authorize);

    /// <summary>
    /// Seals the catalog registered at startup and returns its fingerprint. The application binds an external tool
    /// to a registry client and a fixed address. Before running it, the Toolbox requires an audit and a current authorization.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public ToolCatalogManifest SealCatalog(IReadOnlyDictionary<string, Uri>? externalDestinations = null,
        Func<ToolContext, string, Uri, CancellationToken, ValueTask<bool>>? authorizeExternal = null,
        string? expectedSha256 = null)
    {
        lock (_catalogLock)
        {
            if (_sealedPolicy is not null)
                throw new InvalidOperationException("The tool catalog is already sealed.");

            if (_tools.Any(tool => tool.Function.AdditionalProperties.ContainsKey("ziarno.mcp.origin")))
                throw new InvalidOperationException("The sealed catalog profile does not allow MCP tools.");

            var tools = _tools.Select(tool => (Function: (AIFunction)new CatalogFunction(tool.Function), tool.Writes, tool.Trusted)).ToArray();
            var routes = new Dictionary<string, Uri>(StringComparer.Ordinal);
            if (externalDestinations is not null)
            {
                foreach (var (name, destination) in externalDestinations)
                {
                    if (authorizeExternal is null || !tools.Any(tool => tool.Function.Name == name && !tool.Trusted && !tool.Writes)
                        || destination is not { IsAbsoluteUri: true } || destination.UserInfo.Length != 0
                        || destination.Fragment.Length != 0 || destination.Query.Length != 0
                        || (destination.Scheme != "https" && !(destination.Scheme == "http" && destination.IsLoopback)))
                        throw new ArgumentException("An external route requires a registered untrusted tool, an authorization callback and a fixed registry address.",
                            nameof(externalDestinations));

                    routes.Add(name, destination);
                }
            }

            var sorted = tools.OrderBy(tool => tool.Function.Name, StringComparer.Ordinal).ToArray();
            var names = sorted.Select(tool => tool.Function.Name).ToArray();
            var destinations = new ReadOnlyDictionary<string, Uri>(routes);
            var sha = ManifestHash(sorted, routes);
            if (expectedSha256 is not null && !string.Equals(expectedSha256, sha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The tool declarations do not match the released catalog.");

            Volatile.Write(ref _sealedPolicy, new(Array.AsReadOnly(tools), destinations, authorizeExternal));
            return new(sha, Array.AsReadOnly(names), destinations);
        }
    }

    private void Register(AIFunction function, bool writes, bool trusted)
    {
        lock (_catalogLock)
        {
            if (_sealedPolicy is not null)
                throw new InvalidOperationException("New tools require another release of the catalog.");
            ThrowIfDuplicate(function);
            _tools.Add((function, writes, trusted));
        }
    }

    /// <summary>The catalog is sealed against further registrations, including those from MCP servers.</summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public bool IsCatalogSealed => Volatile.Read(ref _sealedPolicy) is not null;

    private bool IsExternal(string name) =>
        Volatile.Read(ref _sealedPolicy)?.Destinations.ContainsKey(name) == true;

    private async ValueTask<bool> CanInvokeExternalAsync(string name, ToolContext context, CancellationToken ct)
    {
        var policy = Volatile.Read(ref _sealedPolicy);
        if (policy?.Authorize is not { } authorize || !policy.Destinations.TryGetValue(name, out var destination)
            || ZiarnoContext.Capture() is not { Scope.Length: > 0 } active
            || context.User is null || (active.Tenant, active.User) != (context.Tenant, context.User)
            || AiAuditContext.For(context.Tenant, context.User, active.Scope) is not { Role.Length: > 0 })
            return false;

        try
        {
            return await authorize(context, name, destination, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static string ManifestHash((AIFunction Function, bool Writes, bool Trusted)[] tools,
        IReadOnlyDictionary<string, Uri> routes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            foreach (var tool in tools)
            {
                json.WriteStartObject();
                json.WriteString("name", tool.Function.Name);
                json.WriteString("description", tool.Function.Description);
                json.WriteBoolean("writes", tool.Writes);
                json.WriteBoolean("trusted", tool.Trusted);
                json.WriteBoolean("priority", tool.Function.AdditionalProperties.TryGetValue(ZiarnoKeys.StrictToolPriority, out var priority)
                    && priority is true);
                json.WriteString("externalDestination", routes.GetValueOrDefault(tool.Function.Name)?.AbsoluteUri);
                json.WritePropertyName("arguments");
                LiteLlmCatalogEntry.Canonical(json, tool.Function.JsonSchema);
                if (tool.Function.ReturnJsonSchema is { } result)
                {
                    json.WritePropertyName("result");
                    LiteLlmCatalogEntry.Canonical(json, result);
                }
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    private sealed class CatalogFunction(AIFunction inner) : DelegatingAIFunction(inner)
    {
        /// <summary>The function the application registered.</summary>
        public AIFunction Registered => InnerFunction;

        private readonly string _name = inner.Name;
        private readonly string _description = inner.Description;
        private readonly JsonElement _schema = inner.JsonSchema.Clone();
        private readonly JsonElement? _returns = inner.ReturnJsonSchema?.Clone();
        private readonly IReadOnlyDictionary<string, object?> _additionalProperties =
            new ReadOnlyDictionary<string, object?>(new Dictionary<string, object?>(inner.AdditionalProperties, StringComparer.Ordinal));

        public override IReadOnlyDictionary<string, object?> AdditionalProperties => _additionalProperties;
        public override string Name => _name;
        public override string Description => _description;
        public override JsonElement JsonSchema => _schema;
        public override JsonElement? ReturnJsonSchema => _returns;
    }
}
