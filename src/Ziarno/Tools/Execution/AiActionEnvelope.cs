using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;

namespace Ziarno.Tools.Execution;

/// <summary>Hash of the exact bytes of an attachment used in an action.</summary>
[Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed record AiActionAttachment
{
    public AiActionAttachment(string id, string sha256)
    {
        Id = ExecutionValues.Metadata(id, nameof(id), 128);
        if (sha256 is not { Length: 64 } || !sha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("An attachment requires a SHA-256 hash.", nameof(sha256));
        Sha256 = sha256.ToLowerInvariant();
    }

    public string Id { get; }
    public string Sha256 { get; }

    public static AiActionAttachment FromBytes(string id, ReadOnlySpan<byte> bytes) =>
        new(id, Convert.ToHexStringLower(SHA256.HashData(bytes)));
}

/// <summary>Identity of an action version, established by the application before approval and again before execution.</summary>
[Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed class AiActionEnvelope
{
    public AiActionEnvelope(string tenant, string scope, string actionId, string version, string operation,
        string author, string recipient, ReadOnlySpan<byte> content, IReadOnlyList<AiActionAttachment>? attachments = null)
    {
        Tenant = ExecutionValues.Metadata(tenant, nameof(tenant), 200);
        Scope = ExecutionValues.Metadata(scope, nameof(scope), 200);
        ActionId = ExecutionValues.Metadata(actionId, nameof(actionId), 128);
        Version = ExecutionValues.Metadata(version, nameof(version), 100);
        Operation = ExecutionValues.Metadata(operation, nameof(operation), 64);
        Author = ExecutionValues.Metadata(author, nameof(author), 200);
        Recipient = ExecutionValues.Metadata(recipient, nameof(recipient), 256);
        if (attachments is { Count: > 128 })
            throw new ArgumentException("An action can contain at most 128 attachments.", nameof(attachments));
        var stable = attachments is null ? [] : attachments.ToArray();
        if (stable.Any(attachment => attachment is null) || stable.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != stable.Length)
            throw new ArgumentException("Each attachment must have its own identifier.", nameof(attachments));
        Attachments = Array.AsReadOnly(stable);
        ContentSha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        ExecutionId = "approved-" + Digest("ziarno-ai-action-id:1", [Tenant, Scope, ActionId, Version]);

        var fields = new List<string>
        {
            Tenant, Scope, ActionId, Version, Operation, Author, Recipient, ContentSha256,
            stable.Length.ToString(CultureInfo.InvariantCulture),
        };
        foreach (var attachment in stable)
        {
            fields.Add(attachment.Id);
            fields.Add(attachment.Sha256);
        }
        Sha256 = Digest("ziarno-ai-action:1", fields);
    }

    public string Tenant { get; }
    public string Scope { get; }
    public string ActionId { get; }
    public string Version { get; }
    public string Operation { get; }
    public string Author { get; }
    public string Recipient { get; }
    public IReadOnlyList<AiActionAttachment> Attachments { get; }
    public string ContentSha256 { get; }
    public string ExecutionId { get; }
    public string Sha256 { get; }

    internal static string Digest(string domain, IReadOnlyList<string> fields)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(ExecutionValues.Utf8.GetBytes(domain));
        Span<byte> length = stackalloc byte[4];
        foreach (var field in fields)
        {
            var bytes = ExecutionValues.Utf8.GetBytes(field);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}

/// <summary>Current policy of an action after checking the company, operation type, value and permissions.</summary>
[Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed record AiActionPolicy(string Version, ToolWriteMode Mode, bool TwoApprovers = false, bool ProhibitSelfApproval = true);
