using System.Diagnostics.CodeAnalysis;
using Ziarno.Audit;
using Ziarno.Tools;

namespace Ziarno.Agents;

/// <summary>Operation on a durable run that requires a current check of the person's permission.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public enum AgentRunAccessKind { Start, Read, Approve, Model, Tool }

/// <summary>Identifiers taken from the application request at start, and from the persisted run in later operations.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunAuthorizationRequest(string RunId, string Tenant, string? User, string? Scope,
    string Task, ToolWriteMode WriteMode, AgentRunAccessKind Kind, string? Tool = null);

internal sealed record AgentRunAuthorizationCallback(
    Func<AgentRunAuthorizationRequest, CancellationToken, ValueTask<AiAuditContext?>> Verify);
