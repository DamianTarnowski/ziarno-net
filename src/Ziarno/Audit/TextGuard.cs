using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Ziarno.Budgets;

namespace Ziarno.Audit;

/// <summary>
/// Checks the full text before calling the provider or before releasing the response to the recipient.
/// The application supplies the domain rules. The function has no access to transport or tools.
/// </summary>
[Experimental(ZiarnoDiagnostics.Evidence)]
public sealed class TextGuard
{
    /// <summary>A technical code without content. Only an explicit Block=false allows the text to be released with a warning.</summary>
    [Experimental(ZiarnoDiagnostics.Evidence)]
    public sealed class Finding(string code, bool block = true)
    {
        public string Code { get; } = code;
        public bool Block { get; } = block;
    }

    /// <summary>When the text is blocked, its hash is the only trace of the content. The text appears neither in the result nor in ToString.</summary>
    [Experimental(ZiarnoDiagnostics.Evidence)]
    public sealed class Result
    {
        private readonly bool _output;
        private readonly bool _prefix;
        private readonly string? _hash;

        internal Result(string? inspected, Finding? match, bool output, ReadOnlySpan<char> prefix = default)
        {
            Text = match is { Block: true } ? null : inspected;
            Match = match;
            _output = output;
            _prefix = inspected is null;
            if (match is not null)
                _hash = Digest(_prefix ? prefix : inspected.AsSpan());
        }

        private static string Digest(ReadOnlySpan<char> value)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var encoder = Encoding.UTF8.GetEncoder();
            Span<byte> scratch = stackalloc byte[4096];
            try
            {
                bool complete;
                do
                {
                    encoder.Convert(value, scratch, true, out var read, out var written, out complete);
                    hash.AppendData(scratch[..written]);
                    value = value[read..];
                } while (!complete);
                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            finally { CryptographicOperations.ZeroMemory(scratch); }
        }

        public string? Text { get; }
        public Finding? Match { get; }
        [MemberNotNullWhen(false, nameof(Text))]
        [MemberNotNullWhen(true, nameof(Match))]
        public bool Blocked => Text is null;

        /// <summary>Creates an event only after a detection. Pass an identifier of the application function without user data.</summary>
        public AiAuditEvent? ToAuditEvent(AiAuditContext origin, string function)
        {
            ArgumentNullException.ThrowIfNull(origin);
            if (!ValidCode(function)) throw new ArgumentException("Provide a technical function name.", nameof(function));
            if (!AiAuditContext.IsLabel(origin.Tenant) || !AiAuditContext.IsLabel(origin.User))
                throw new ArgumentException("The filter requires a tenant and a user.", nameof(origin));
            var prior = AiAuditContext.Current;
            using var binding = origin.Use();
            if (Match is null) return null;
            var context = AiAuditContext.Current!;
            var identity = (context.Tenant, context.User, context.Scope);
            var correlation = AiOperationScope.CurrentPayer is { } opened && LlmBudget.Subject is { } payer
                && (opened.Tenant, opened.User, opened.Scope) == identity
                && (payer.Tenant, payer.User, payer.Scope) == identity
                && (prior is null || (prior.Tenant, prior.User, prior.Scope) == identity)
                ? AiOperationScope.Current?.Id : null;
            return AiAuditEmitter.CreateEvent("guardrail.triggered", DateTimeOffset.UtcNow,
                new(context.Tenant, context.User, context.Scope, correlation, null, context.ObjectId, context),
                json =>
                {
                    json.WriteConstant("outcome", Blocked ? "denied" : "flagged");
                    json.WriteString("operation", function);
                    json.WriteString("filter", "text_policy");
                    json.WriteString("rule", Match.Code);
                    json.WriteString("phase", _output ? "post_call" : "pre_call");
                    json.WriteString("action", Blocked ? "block" : "flag");
                    json.WriteString(_prefix ? "prefix_hash" : "content_hash", "sha256:" + _hash);
                });
        }
    }

    private readonly Func<string, Finding?> _inspect;
    private readonly int _limit;

    /// <param name="inspect">Returns a rule match or null. An error during the check blocks the text.</param>
    /// <param name="maxChars">Limit in UTF-16 characters. When it is exceeded, the event contains only the hash of the prefix up to the limit.</param>
    public TextGuard(Func<string, Finding?> inspect, int maxChars = 1_000_000)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChars, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxChars, 4_000_000);
        _inspect = inspect;
        _limit = maxChars;
    }

    public Result CheckInput(string text) => Check(text, false);
    public Result CheckOutput(string text) => Check(text, true);

    /// <summary>
    /// Reads to the end before releasing the first character. If the source is interrupted or the call is canceled, no prefix is
    /// made available. When the limit is exceeded, it stops the enumeration and blocks the result.
    /// </summary>
    public async Task<Result> BufferOutputAsync(IAsyncEnumerable<string> parts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parts);
        cancellationToken.ThrowIfCancellationRequested();
        var buffer = new StringBuilder(Math.Min(4096, _limit));
        var empty = 0;
        await foreach (var part in parts.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (part is null || (part.Length == 0 && ++empty > 1024))
                return RefusePrefix(buffer.ToString(), true, "invalid_fragment");
            if (part.Length > _limit - buffer.Length)
            {
                buffer.Append(part.AsSpan(0, _limit - buffer.Length));
                return RefusePrefix(buffer.ToString(), true, "text_limit");
            }
            buffer.Append(part);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var result = CheckOutput(buffer.ToString());
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private Result Check(string text, bool output)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > _limit) return RefusePrefix(text.AsSpan(0, _limit), output, "text_limit");
        for (var index = 0; index < text.Length; index++)
        {
            if (!char.IsSurrogate(text[index])) continue;
            if (!char.IsSurrogatePair(text, index)) return RefusePrefix(text.AsSpan(0, index), output, "invalid_text");
            index++;
        }
        Finding? finding;
        try { finding = _inspect(text); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            finding = new("filter_unavailable");
        }
        if (finding is not null && !ValidCode(finding.Code)) finding = new("invalid_rule");
        return new(text, finding, output);
    }

    private static Result RefusePrefix(ReadOnlySpan<char> prefix, bool output, string code) =>
        new(null, new(code), output, !prefix.IsEmpty && char.IsHighSurrogate(prefix[^1]) ? prefix[..^1] : prefix);

    private static bool ValidCode(string? code) =>
        code is { Length: > 0 and <= 64 } && char.IsAsciiLetterLower(code[0])
        && code.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is ':' or '.' or '-' or '_');
}
