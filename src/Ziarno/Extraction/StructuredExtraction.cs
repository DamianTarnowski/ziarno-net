using System.Numerics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using static Ziarno.Extraction.ExactAmounts;

namespace Ziarno.Extraction;

/// <summary>Severity of an extraction issue.</summary>
public enum IssueLevel
{
    /// <summary>Information for a person; does not lower the extraction score.</summary>
    Info,

    /// <summary>Needs checking (for example a date from 5 years ago); slightly lowers the score.</summary>
    Warning,

    /// <summary>The extraction is almost certainly wrong (NIP checksum, net + VAT ≠ gross, missing required field).</summary>
    Error,
}

/// <summary>A validation issue: the field (for example "seller.nip"), a message for a person, and the severity.</summary>
public sealed record ExtractionIssue(string Field, string Message, IssueLevel Level = IssueLevel.Error);

/// <summary>Why an extraction attempt gave no result, so code can decide without parsing the message.</summary>
public enum ExtractionFailure
{
    /// <summary>The model call failed (network, 5xx, provider limit, content filter); the kind is in <see cref="ExtractionAttempt{T}.ErrorKind"/>.</summary>
    ModelError,

    /// <summary>The model finished its response, but it is not JSON that matches the schema.</summary>
    InvalidJson,

    /// <summary>
    /// The response was truncated by the output token limit (<see cref="ChatFinishReason.Length"/>) before the end of the JSON, including
    /// when the whole limit went to reasoning and there is no text at all. A retry with the same limit does not help: raise
    /// <c>MaxOutputTokens</c> (task, model or <see cref="ExtractionOptions.ChatOptions"/>) or set
    /// <see cref="ExtractionOptions.MaxOutputTokensAfterTruncation"/>.
    /// </summary>
    OutputTruncated,
}

/// <summary>One extraction attempt: the task, the model that answered, the result or error, validation issues and cost.</summary>
public sealed record ExtractionAttempt<T>(string Task, string? Model, T? Value, IReadOnlyList<ExtractionIssue> Issues, decimal? Cost, string? Error)
{
    /// <summary>Cause of a failed attempt; null when the attempt gave a result.</summary>
    public ExtractionFailure? Failure { get; init; }

    /// <summary>Kind of call error for <see cref="ExtractionFailure.ModelError"/> (and for truncation inside a tool call).</summary>
    public LlmErrorKind? ErrorKind { get; init; }

    /// <summary>Token usage of the response (output, including reasoning); on truncation it shows how much of the limit reasoning consumed.</summary>
    public UsageDetails? Usage { get; init; }

    /// <summary>Output token limit of this attempt (from chat options, or from the task and model), when known.</summary>
    public int? MaxOutputTokens { get; init; }
}

/// <summary>
/// Extraction result: the best attempt (fewest issues), its issues and all attempts. Use <see cref="HasErrors"/> to show
/// "check against the original" in the UI; nothing is corrected by guessing.
/// </summary>
public sealed record ExtractionResult<T>(T? Value, IReadOnlyList<ExtractionIssue> Issues, IReadOnlyList<ExtractionAttempt<T>> Attempts)
{
    /// <summary>There is no result, or at least one issue has severity <see cref="IssueLevel.Error"/>.</summary>
    public bool HasErrors => Value is null || Issues.Any(i => i.Level == IssueLevel.Error);

    /// <summary>Total cost of the attempts, without those whose cost is not known (<see cref="CostIsComplete"/>). It assumes one currency for all tasks.</summary>
    public decimal Cost => Attempts.Sum(a => a.Cost ?? 0);

    /// <summary>False when the cost of an attempt is not known: a model without a price, or a call that ended with an error.</summary>
    public bool CostIsComplete => Attempts.All(a => a.Cost is not null);

    /// <summary>At least one attempt ended with a response truncated by the output limit (<see cref="ExtractionFailure.OutputTruncated"/>).</summary>
    public bool OutputTruncated => Attempts.Any(a => a.Failure == ExtractionFailure.OutputTruncated);
}

/// <summary>Settings of <see cref="StructuredExtraction.ExtractAsync{T}"/>.</summary>
public sealed record ExtractionOptions
{
    /// <summary>
    /// Tasks from <c>Ziarno:Tasks</c> in order: the first one reads, the following ones give an independent second opinion when the extraction
    /// has issues that need checking or a task failed. Preferably use models from different families.
    /// </summary>
    public required IReadOnlyList<string> Tasks { get; init; }

    /// <summary>Chat settings (instructions, reasoning, output limit); the extraction sets the response format.</summary>
    public ChatOptions? ChatOptions { get; init; }

    /// <summary>When to ask the next task. Default: any issue with severity <see cref="IssueLevel.Error"/>.</summary>
    public Func<IReadOnlyList<ExtractionIssue>, bool>? NeedsSecondOpinion { get; init; }

    /// <summary>
    /// Output token limit for a single retry of the same task when the response was truncated by the limit
    /// (<see cref="ExtractionFailure.OutputTruncated"/>), for example 32000 for a long requirements matrix. The retry is made only
    /// when this limit is higher than the limit of the truncated attempt (if that is known); after it, as always, comes the next task from
    /// <see cref="Tasks"/>. Default null: no retry, and a truncated attempt moves on to the next task like any failed one.
    /// </summary>
    public int? MaxOutputTokensAfterTruncation { get; init; }
}

/// <summary>
/// Extraction of structured data (invoice, contract, form) with validation in code and a second opinion from another model:
/// a model reads into a JSON schema, code checks totals, checksums (<c>PolishIds</c>) and dates, and on errors a second model
/// repeats the extraction independently, without seeing the first extraction or the list of errors.
/// Asking a model to "fix the tax number because the checksum is wrong" encourages it to invent a number that passes the check;
/// an independent second reading either confirms the document (the error is in it) or gives a better result. The attempt with the
/// fewest issues wins (error 10 points, warning 3).
/// </summary>
public static class StructuredExtraction
{
    /// <summary>
    /// Reads <typeparamref name="T"/> from messages (text, PDF, photo) using the tasks in <paramref name="options"/>.
    /// Pass <paramref name="serializerOptions"/> with the application's source generator context (AOT); <paramref name="validate"/> returns
    /// the extraction issues, and an empty list means a correct extraction.
    /// </summary>
    /// <remarks>
    /// A model error (network, 5xx, provider limit, content filter, all after the pipeline's retries and failover) is a failed attempt
    /// in the result and triggers the second opinion. As in <c>GenerateAsync</c>, the following propagate to the caller: <see cref="LlmException"/>
    /// with <see cref="LlmErrorKind.BudgetExceeded"/> (the payer's budget does not allow the call, so the next task could not run either),
    /// <see cref="LlmErrorKind.Unauthorized"/> (wrong key or no access: a configuration error, not an extraction error), and any
    /// error after <paramref name="cancellationToken"/> is canceled.
    /// </remarks>
    /// <exception cref="LlmException">Budget exceeded, or missing authentication or permissions.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled the extraction.</exception>
    public static async Task<ExtractionResult<T>> ExtractAsync<T>(
        this IZiarno ai,
        IEnumerable<ChatMessage> messages,
        Func<T, IReadOnlyList<ExtractionIssue>> validate,
        JsonSerializerOptions serializerOptions,
        ExtractionOptions options,
        CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(ai);
        ArgumentNullException.ThrowIfNull(validate);
        ArgumentNullException.ThrowIfNull(serializerOptions);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Tasks.Count == 0)
        {
            throw new ArgumentException("ExtractionOptions.Tasks: provide at least one task.", nameof(options));
        }

        if (options.MaxOutputTokensAfterTruncation is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxOutputTokensAfterTruncation, "MaxOutputTokensAfterTruncation must be positive.");
        }

        // Before a paid call: a misspelled second task would otherwise show up only after a bad first reading, and lose it.
        foreach (var task in options.Tasks)
        {
            _ = ai.Route(task);
        }

        // Before a paid call: without type metadata the extraction could not succeed anyway.
        StructuredOutputs.EnsureTypeInfo<T>(serializerOptions, nameof(ExtractAsync));
        serializerOptions = Providers.ModelJson.InAnyOrder(serializerOptions);

        var history = messages as IList<ChatMessage> ?? [.. messages];
        var needsSecondOpinion = options.NeedsSecondOpinion ?? (issues => issues.Any(i => i.Level == IssueLevel.Error));
        var attempts = new List<ExtractionAttempt<T>>();
        // C# 15 union in T: a schema with a "case" field and reading with a case classifier; types without a union give null and use the MEAI path.
        var unions = Tools.UnionJson.ForStructuredOutput<T>(serializerOptions);
        foreach (var task in options.Tasks)
        {
            var attempt = await AttemptAsync(ai, task, history, validate, serializerOptions, unions, options.ChatOptions, cancellationToken).ConfigureAwait(false);
            if (attempt.Failure == ExtractionFailure.OutputTruncated && options.MaxOutputTokensAfterTruncation is { } raised
                && (attempt.MaxOutputTokens is not { } used || raised > used))
            {
                // Retry the same task with a higher limit: the truncated attempt stays in the result with its cost.
                attempts.Add(attempt);
                var chat = options.ChatOptions?.Clone() ?? new ChatOptions();
                chat.MaxOutputTokens = raised;
                attempt = await AttemptAsync(ai, task, history, validate, serializerOptions, unions, chat, cancellationToken).ConfigureAwait(false);
            }

            attempts.Add(attempt);
            if (attempt.Error is null && !needsSecondOpinion(attempt.Issues))
            {
                break;
            }
        }

        // Error count first, then points: an extraction without errors but with a few warnings beats one with a single error.
        var best = attempts.Where(a => a.Error is null)
            .OrderBy(a => a.Issues.Count(i => i.Level == IssueLevel.Error))
            .ThenBy(a => Penalty(a.Issues))
            .FirstOrDefault();
        return best is null
            ? new ExtractionResult<T>(default, [new ExtractionIssue("", "No model could read the data: " + string.Join("; ", attempts.Select(a => $"{a.Task}: {a.Error}")))], attempts)
            : new ExtractionResult<T>(best.Value, best.Issues, attempts);
    }

    /// <summary>
    /// Errors that extraction does not turn into a failed attempt (the same as in <c>StructuredGeneration.GenerateAsync</c>):
    /// the application budget was exceeded, authentication or permissions are missing, or the error came after the caller canceled.
    /// </summary>
    private static bool MustPropagate(LlmException ex, CancellationToken cancellationToken) =>
        ex.Kind is LlmErrorKind.BudgetExceeded or LlmErrorKind.Unauthorized || cancellationToken.IsCancellationRequested;

    /// <summary>Extraction score used to pick the best attempt (lower is better): error 10, warning 3, info 0.</summary>
    public static int Penalty(IEnumerable<ExtractionIssue> issues) =>
        issues.Sum(i => i.Level switch { IssueLevel.Error => 10, IssueLevel.Warning => 3, _ => 0 });

    private static async Task<ExtractionAttempt<T>> AttemptAsync<T>(
        IZiarno ai,
        string task,
        IList<ChatMessage> history,
        Func<T, IReadOnlyList<ExtractionIssue>> validate,
        JsonSerializerOptions serializerOptions,
        Tools.StructuredUnionOutput? unions,
        ChatOptions? chatOptions,
        CancellationToken cancellationToken)
        where T : class
    {
        ChatResponse<T> response;
        try
        {
            response = unions is not null
                ? await unions.GetResponseAsync<T>(ai.Chat(task), history, chatOptions, cancellationToken).ConfigureAwait(false)
                : await ai.Chat(task).GetResponseAsync<T>(history, serializerOptions, chatOptions?.Clone(), useJsonSchemaResponseFormat: true,
                    cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException ex) when (!MustPropagate(ex, cancellationToken))
        {
            var cut = ex.Kind == LlmErrorKind.OutputTruncated;
            return new ExtractionAttempt<T>(task, null, default, [], null, $"{ex.Kind}: {ex.Message}")
            {
                Failure = cut ? ExtractionFailure.OutputTruncated : ExtractionFailure.ModelError,
                ErrorKind = ex.Kind,
                MaxOutputTokens = cut ? StructuredOutputs.OutputLimit(ai, task, chatOptions, null) : null,
            };
        }

        var alias = response.GetModelAlias();
        if (!StructuredOutputs.TryRead(response, serializerOptions, unions, out var value) || value is null)
        {
            var truncated = StructuredOutputs.IsTruncated(response);   // incomplete JSON and a response truncated by the limit
            var limit = StructuredOutputs.OutputLimit(ai, task, chatOptions, alias);
            return new ExtractionAttempt<T>(task, alias, default, [], response.GetCost(),
                truncated ? StructuredOutputs.TruncatedMessage(response, limit) : "the model did not return valid JSON matching the schema")
            {
                Failure = truncated ? ExtractionFailure.OutputTruncated : ExtractionFailure.InvalidJson,
                Usage = response.Usage,
                MaxOutputTokens = limit,
            };
        }

        if (StructuredOutputs.Mismatch<T>(response, serializerOptions, unions) is { } mismatch)
        {
            // The provider did not enforce the schema (a format given by instruction, a local server): the object can be read, but a missing amount
            // would be 0 in it, and the validator could not tell that from an amount of 0.
            return new ExtractionAttempt<T>(task, alias, default, [], response.GetCost(), $"the model did not return valid JSON matching the schema ({mismatch})")
            {
                Failure = ExtractionFailure.InvalidJson,
                Usage = response.Usage,
            };
        }

        return new ExtractionAttempt<T>(task, alias, value, validate(value), response.GetCost(), null) { Usage = response.Usage };
    }
}

/// <summary>Common checks of extracted data: ready-made issues for <see cref="StructuredExtraction.ExtractAsync{T}"/>.</summary>
public static class ExtractionChecks
{
    /// <summary>Required field: empty text or a missing value is an error.</summary>
    public static IEnumerable<ExtractionIssue> Required(string field, object? value, string label) =>
        value is null || (value is string text && string.IsNullOrWhiteSpace(text))
            ? [new ExtractionIssue(field, (ZiarnoTexts.Polish ? $"Nie odczytano: {label}." : $"Not read: {label}."))]
            : [];

    /// <summary>NIP (Polish tax identification number) with a checksum (empty gives no issue; use <see cref="Required"/> to require it).</summary>
    public static IEnumerable<ExtractionIssue> Nip(string field, string? nip) =>
        string.IsNullOrWhiteSpace(nip) || Polish.PolishIds.IsValidNip(nip)
            ? []
            : [new ExtractionIssue(field, (ZiarnoTexts.Polish
                ? $"NIP „{nip}” ma niepoprawną sumę kontrolną — prawdopodobnie błąd odczytu."
                : $"NIP '{nip}' has an invalid checksum; this is probably a reading error."))];

    /// <summary>Bank account number (IBAN or a 26-digit Polish NRB) with a checksum.</summary>
    public static IEnumerable<ExtractionIssue> Iban(string field, string? iban) =>
        string.IsNullOrWhiteSpace(iban) || Polish.PolishIds.IsValidIban(iban)
            ? []
            : [new ExtractionIssue(field, (ZiarnoTexts.Polish
                ? $"Numer rachunku „{iban}” ma niepoprawną sumę kontrolną — prawdopodobnie błąd odczytu."
                : $"Account number '{iban}' has an invalid checksum; this is probably a reading error."))];

    /// <summary>Net + VAT = gross (with a rounding tolerance, 0.02 by default).</summary>
    public static IEnumerable<ExtractionIssue> NetVatGross(string field, decimal? net, decimal? vat, decimal? gross, decimal tolerance = 0.02m)
    {
        if (net is not { } n || gross is not { } g)
        {
            return [];
        }

        // An amount invented by the model can be close to the decimal limit; report an issue instead of an exception that aborts the extraction.
        const decimal Limit = 1_000_000_000_000m;
        if (Math.Abs(n) > Limit || Math.Abs(g) > Limit || Math.Abs(vat ?? 0) > Limit)
        {
            return [new ExtractionIssue(field, (ZiarnoTexts.Polish
                ? "Kwota poza rozsądnym zakresem — błąd odczytu."
                : "The amount is outside a reasonable range; this is a reading error."))];
        }

        return BigInteger.Abs(Units(n) + Units(vat ?? 0) - Units(g)) > Units(tolerance)
            ? [new ExtractionIssue(field, (ZiarnoTexts.Polish
                ? $"Netto {AmountText(n)} + VAT {AmountText(vat ?? 0)} ≠ brutto {AmountText(g)}."
                : $"Net {AmountText(n)} + VAT {AmountText(vat ?? 0)} ≠ gross {AmountText(g)}."))]
            : [];
    }

    /// <summary>
    /// Checks the quote and values of an extracted row against the paged document (<see cref="Verification.AnswerVerifier.VerifyEvidence(string?, IEnumerable{Verification.EvidenceValue}, IReadOnlyList{Verification.SourcePage}, int?)"/>):
    /// the quote is not in the document: error; a value is not in the document: error; a value is in the document but outside
    /// <paramref name="scope"/> (by default outside the quoted fragment, for example a price from a catalog supplied next to the offer): warning;
    /// the quote is on a different page than the model stated: info with the correct page. The document is the source of truth, not the model's quote text.
    /// </summary>
    /// <param name="field">Row field (prefix of the issues, for example "items[3]").</param>
    /// <param name="quote">Quote from the extraction.</param>
    /// <param name="values">Numbers and dates from the extraction that should appear in the quoted fragment.</param>
    /// <param name="pages">Source document as pages or parts; pass only what the model was supposed to read (for example the offer alone, without the catalog).</param>
    /// <param name="statedPage">Page stated by the model.</param>
    /// <param name="scope">Where a value may appear: in the quoted fragment (default), on the page of the quote, or anywhere in the document.</param>
    public static IEnumerable<ExtractionIssue> Evidence(
        string field, string? quote, IEnumerable<Verification.EvidenceValue> values, IReadOnlyList<Verification.SourcePage> pages, int? statedPage = null,
        Verification.EvidenceScope scope = Verification.EvidenceScope.Quote)
    {
        var check = Verification.AnswerVerifier.VerifyEvidence(quote, values, pages, statedPage);
        var issues = new List<ExtractionIssue>();
        var prefix = string.IsNullOrEmpty(field) ? "" : field + ".";
        if (!check.Quote.Found)
        {
            issues.Add(new ExtractionIssue(prefix + (ZiarnoTexts.Polish ? "cytat" : "quote"),
                string.IsNullOrWhiteSpace(quote) ? (ZiarnoTexts.Polish
                    ? "Brak cytatu z dokumentu."
                    : "There is no quote from the document.") : (ZiarnoTexts.Polish
                    ? $"Cytatu „{Shorten(quote)}” nie ma w dokumencie."
                    : $"The quote '{Shorten(quote)}' is not in the document.")));
        }
        else if (statedPage is { } stated && !check.Quote.OnStatedPage)
        {
            issues.Add(new ExtractionIssue(prefix + (ZiarnoTexts.Polish ? "strona" : "page"), (ZiarnoTexts.Polish
                ? $"Cytat stoi na stronie {check.Quote.Page}, a nie {stated}."
                : $"The quote is on page {check.Quote.Page}, not {stated}."), IssueLevel.Info));
        }

        foreach (var value in check.Values)
        {
            if (value.Location == Verification.EvidenceLocation.Missing)
            {
                issues.Add(new ExtractionIssue(prefix + value.Value.Field, value.OnlyNegative
                    ? (ZiarnoTexts.Polish
                        ? $"Kwota {value.Value.Display} stoi w dokumencie tylko ze znakiem minus."
                        : $"The document gives the amount {value.Value.Display} only with a minus sign.")
                    : (ZiarnoTexts.Polish
                        ? $"Wartości {value.Value.Display} nie ma w dokumencie."
                        : $"The value {value.Value.Display} is not in the document.")));
            }
            else if (!Verification.EvidenceCheck.Within(value.Location, scope))
            {
                var where = value.Location == Verification.EvidenceLocation.OnQuotePage ? (ZiarnoTexts.Polish
                    ? "na stronie cytatu"
                    : "on the page of the quote") : (ZiarnoTexts.Polish
                    ? $"w dokumencie (strona {value.Page})"
                    : $"in the document (page {value.Page})");
                var expected = scope == Verification.EvidenceScope.QuotePage ? (ZiarnoTexts.Polish
                    ? "na stronie cytatu"
                    : "on the page of the quote") : (ZiarnoTexts.Polish
                    ? "w cytowanym fragmencie"
                    : "in the quoted fragment");
                issues.Add(new ExtractionIssue(prefix + value.Value.Field,
                    (ZiarnoTexts.Polish
                        ? $"Wartość {value.Value.Display} stoi {where}, ale nie {expected} — sprawdź, czy pochodzi z cytowanego miejsca."
                        : $"The value {value.Value.Display} is {where}, but not {expected}; check whether it comes from the cited place."),
                    IssueLevel.Warning));
            }
        }

        return issues;

        static string Shorten(string text) => text.Length <= 80 ? text : text[..77] + "…";
    }

    /// <summary>
    /// The date must not be in the future or older than <paramref name="maxAgeYears"/> years: warning (for example day and month
    /// swapped). An impossible date (more than a year ahead or over 100 years ago): reading error. In a measured case, a small model
    /// without reasoning transcribed "03.11.2026" as "0311-03-11".
    /// </summary>
    public static IEnumerable<ExtractionIssue> PlausibleDate(string field, DateOnly? date, DateOnly today, int maxAgeYears = 5) => date switch
    {
        { } d when d > today.AddYears(1) || d < today.AddYears(-100) =>
            [new ExtractionIssue(field, (ZiarnoTexts.Polish
                ? FormattableString.Invariant($"Data {d:yyyy-MM-dd} jest niemożliwa — błąd odczytu.")
                : FormattableString.Invariant($"The date {d:yyyy-MM-dd} is impossible; this is a reading error.")))],
        { } d when d > today => [new ExtractionIssue(field, (ZiarnoTexts.Polish
            ? FormattableString.Invariant($"Data {d:yyyy-MM-dd} jest w przyszłości — sprawdź odczyt.")
            : FormattableString.Invariant($"The date {d:yyyy-MM-dd} is in the future; check the extraction.")), IssueLevel.Warning)],
        { } d when d < today.AddYears(-maxAgeYears) => [new ExtractionIssue(field, (ZiarnoTexts.Polish
            ? FormattableString.Invariant($"Data {d:yyyy-MM-dd} jest sprzed ponad {maxAgeYears} lat — sprawdź odczyt.")
            : FormattableString.Invariant($"The date {d:yyyy-MM-dd} is more than {maxAgeYears} years old; check the extraction.")), IssueLevel.Warning)],
        _ => [],
    };
}
