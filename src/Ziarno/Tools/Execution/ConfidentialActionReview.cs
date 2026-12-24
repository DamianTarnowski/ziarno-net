using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Ziarno.Audit;

namespace Ziarno.Tools.Execution;

/// <summary>Content protection review bound to the exact version of the action, text, attachments and rules.</summary>
[Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed class ConfidentialActionReview
{
    private ConfidentialActionReview(string actionSha256, string version, IReadOnlyDictionary<string, IReadOnlyList<ConfidentialTextFinding>> findings)
    {
        ActionSha256 = actionSha256;
        Version = version;
        Findings = findings;
    }

    public string ActionSha256 { get; }

    /// <summary>
    /// Digest of the action, the source names and the review of each text. The source names depend on <see cref="ZiarnoTexts.Language"/>,
    /// so after a language change an earlier operator decision no longer matches and the content has to be released again.
    /// </summary>
    public string Version { get; }

    /// <summary>
    /// Findings by source: <c>content</c>, <c>recipient</c>, <c>attachment-name:{id}</c> and <c>attachment:{id}</c>. When the language is
    /// Polish, the sources keep their earlier names: <c>treść</c>, <c>adresat</c>, <c>nazwa załącznika:{id}</c> and <c>załącznik:{id}</c>.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<ConfidentialTextFinding>> Findings { get; }

    /// <summary>Clean content, or a durable operator decision bound to this review version, allows the step to be executed.</summary>
    public bool CanRelease(string? releasedVersion) => Findings.Count == 0 || Version == releasedVersion;

    /// <summary>
    /// Checks the full, canonical UTF-8 content to be sent, the recipient and the attachment names. The application passes
    /// the completeness status and the visible text obtained from the same bytes of each attachment.
    /// Rule identifiers and positions can be saved without storing the detected values.
    /// </summary>
    public static ConfidentialActionReview Check(AiActionEnvelope action, ReadOnlySpan<byte> body,
        IReadOnlyDictionary<string, (ReadOnlyMemory<byte> Bytes, string? VisibleText, bool ExtractionComplete)> attachments,
        IReadOnlyDictionary<string, string> names, IReadOnlyDictionary<string, string> taxIds, IReadOnlyDictionary<string, decimal> amounts)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(attachments);
        if (attachments.Count != action.Attachments.Count || BodyHash(body) != action.ContentSha256)
            throw new ArgumentException("The content and attachments must match the exact version of the action.");

        var reviews = new List<string> { action.Sha256 };
        var findings = new Dictionary<string, IReadOnlyList<ConfidentialTextFinding>>(StringComparer.Ordinal);
        CheckText(AuditJsonWriter.Constant("content"), ExecutionValues.Utf8.GetString(body));
        CheckText(AuditJsonWriter.Constant("recipient"), action.Recipient);
        foreach (var attachment in action.Attachments)
        {
            if (!attachments.TryGetValue(attachment.Id, out var input) || BodyHash(input.Bytes.Span) != attachment.Sha256)
                throw new ArgumentException("The attachment does not match the checked bytes of the action.", nameof(attachments));
            CheckText(AuditJsonWriter.Constant("attachment-name:") + attachment.Id, attachment.Id);
            var source = AuditJsonWriter.Constant("attachment:") + attachment.Id;
            if (input.ExtractionComplete && !string.IsNullOrWhiteSpace(input.VisibleText))
                CheckText(source, input.VisibleText);
            else
            {
                reviews.Add(source);
                reviews.Add(AuditJsonWriter.Constant("incomplete extraction"));
                findings.Add(source, Array.AsReadOnly(new[]
                {
                    new ConfidentialTextFinding(AuditJsonWriter.Constant("attachment-extraction"), AuditJsonWriter.Constant("incomplete_extraction"), 0, 0),
                }));
            }
        }
        return new(action.Sha256, AiActionEnvelope.Digest("ziarno-confidential-action:1", reviews),
            new ReadOnlyDictionary<string, IReadOnlyList<ConfidentialTextFinding>>(findings));

        void CheckText(string source, string text)
        {
            var review = ConfidentialTextReview.Check(text, names, taxIds, amounts);
            reviews.Add(source);
            reviews.Add(review.Version);
            if (review.Findings.Count > 0) findings.Add(source, review.Findings);
        }
    }

    private static string BodyHash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
