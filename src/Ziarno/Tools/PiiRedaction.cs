using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ziarno.Polish;

namespace Ziarno.Tools;

/// <summary>Category of sensitive or personal data detected by <see cref="PiiMasker"/>.</summary>
public enum PiiKind
{
    /// <summary>Bank account number (IBAN or the Polish 26-digit NRB).</summary>
    Account = 0,

    /// <summary>PESEL, the Polish national identification number (11 digits).</summary>
    Pesel = 1,

    /// <summary>Long token, API key or JWT/JWS.</summary>
    Token = 2,

    /// <summary>Email address.</summary>
    Email = 3,

    /// <summary>An international number, a grouped Polish number, or nine digits after a phone or fax label.</summary>
    Phone = 4,

    /// <summary>Payment card number (13–19 digits with an IIN prefix and a Luhn checksum).</summary>
    PaymentCard = 5,

    /// <summary>NIP, the Polish tax identification number (10 digits, optionally prefixed with PL).</summary>
    Nip = 6,

    /// <summary>REGON, the Polish business registry number (9 or 14 digits).</summary>
    Regon = 7,

    /// <summary>
    /// Credential or secret key in a structured form: a PEM private key block, a password in connection string parameters
    /// or a URI, an <c>Authorization</c>/<c>x-api-key</c> header, a secret or password assignment in JSON/YAML/<c>.env</c>,
    /// or a shorter cloud provider key (for example AWS <c>AKIA…</c>, Google <c>ya29.…</c>, Slack <c>xoxb-…</c>).
    /// </summary>
    Credential = 8,
}

/// <summary>
/// Options for masking and auditing personal data and secrets in <see cref="PiiMasker"/>.
/// Checksum validation is on by default (<see cref="ValidateChecksums"/> = <c>true</c>) and eliminates false
/// positives on ordinary order numbers, EAN codes, timestamps and amounts.
/// </summary>
public sealed record PiiMaskOptions
{
    /// <summary>Default set of categories, the same as <see cref="PiiMasker.Mask(string?)"/> but with checksum validation (IBAN/NRB, PESEL, tokens).</summary>
    public static PiiMaskOptions Default { get; } = new();

    /// <summary>Only tokens and secret credentials (PEM keys, passwords in connection strings and URIs, authorization headers, API keys and JWT), without redacting accounts, PESEL and email addresses.</summary>
    public static PiiMaskOptions Secrets { get; } = new()
    {
        Accounts = false,
        Pesel = false,
        Tokens = true,
        Credentials = true,
        ValidateChecksums = true,
    };

    /// <summary>Personal and payment data (accounts, PESEL, tokens, email, phones, cards); company identifiers (NIP, REGON) are left in place.</summary>
    public static PiiMaskOptions PersonalData { get; } = new()
    {
        Accounts = true,
        Pesel = true,
        Tokens = true,
        Email = true,
        Phone = true,
        PaymentCards = true,
        Nip = false,
        Regon = false,
        ValidateChecksums = true,
    };

    /// <summary>Full redaction of all 9 categories (credentials, accounts, PESEL, tokens, email, phones, cards, NIP, REGON) with checksum validation.</summary>
    public static PiiMaskOptions StrictPrivacy { get; } = new()
    {
        Accounts = true,
        Pesel = true,
        Tokens = true,
        Credentials = true,
        Email = true,
        Phone = true,
        PaymentCards = true,
        Nip = true,
        Regon = true,
        ValidateChecksums = true,
    };

    /// <summary>Masks IBAN bank account numbers and Polish 26-digit NRB numbers (default <c>true</c>).</summary>
    public bool Accounts { get; init; } = true;

    /// <summary>Masks PESEL numbers (default <c>true</c>).</summary>
    public bool Pesel { get; init; } = true;

    /// <summary>Masks long tokens, API keys and JWT/JWS (default <c>true</c>).</summary>
    public bool Tokens { get; init; } = true;

    /// <summary>Masks structured credentials and secrets (PEM, passwords in connection strings and URIs, Authorization/x-api-key headers, key=secret pairs and cloud keys; default <c>false</c>).</summary>
    public bool Credentials { get; init; }

    /// <summary>Masks email addresses (default <c>false</c>).</summary>
    public bool Email { get; init; }

    /// <summary>Masks phone numbers (default <c>false</c>).</summary>
    public bool Phone { get; init; }

    /// <summary>Masks payment card numbers of 13–19 digits (default <c>false</c>).</summary>
    public bool PaymentCards { get; init; }

    /// <summary>Masks Polish NIP numbers (default <c>false</c>, because accounting applications often need company NIP numbers).</summary>
    public bool Nip { get; init; }

    /// <summary>Masks Polish 9- and 14-digit REGON numbers (default <c>false</c>).</summary>
    public bool Regon { get; init; }

    /// <summary>
    /// Verifies checksums before redaction (default <c>true</c>): IBAN/NRB mod-97, payment cards IIN + Luhn,
    /// PESEL with the date of birth, NIP mod-11, REGON 9/14 mod-11. Protects ordinary case numbers, EAN codes and timestamps from excessive masking.
    /// </summary>
    public bool ValidateChecksums { get; init; } = true;

    internal bool AnyEnabled => Accounts || Pesel || Tokens || Credentials || Email || Phone || PaymentCards || Nip || Regon;
}

/// <summary>
/// Result of personal data redaction by <see cref="PiiMasker.Mask(string?, PiiMaskOptions)"/>.
/// Contains only the redacted text and per-category counts; it never stores the raw detected values.
/// </summary>
public sealed record PiiRedactionResult(
    string RedactedText,
    int TotalMatches,
    IReadOnlyDictionary<PiiKind, int> CountsByKind)
{
    /// <summary>Whether at least one value was detected and masked in the text.</summary>
    public bool HasMatches => TotalMatches > 0;

    /// <summary>Number of masked occurrences of the given category.</summary>
    public int CountOf(PiiKind kind) => CountsByKind.TryGetValue(kind, out var count) ? count : 0;

    public bool Equals(PiiRedactionResult? other) =>
        other is not null
        && TotalMatches == other.TotalMatches
        && string.Equals(RedactedText, other.RedactedText, StringComparison.Ordinal)
        && PiiMasker.CountsEqual(CountsByKind, other.CountsByKind);

    public override int GetHashCode() =>
        HashCode.Combine(RedactedText, TotalMatches, PiiMasker.HashCounts(CountsByKind));
}

/// <summary>
/// GDPR-safe audit report of a text from <see cref="PiiMasker.Audit"/>: only category counts and
/// no raw personal data, so it is safe for logs, metrics and CI tests before an export or before sending the text to a model.
/// </summary>
public sealed record PiiAuditReport(
    int TotalMatches,
    IReadOnlyDictionary<PiiKind, int> CountsByKind)
{
    /// <summary>Whether at least one sensitive value was detected in the text.</summary>
    public bool HasMatches => TotalMatches > 0;

    /// <summary>Number of detected occurrences of the given category.</summary>
    public int CountOf(PiiKind kind) => CountsByKind.TryGetValue(kind, out var count) ? count : 0;

    /// <summary>Concise summary of the counts without any personal data (safe to log).</summary>
    public string Describe()
    {
        if (TotalMatches <= 0)
        {
            return "No sensitive data detected.";
        }

        var countPhrase = PolishPlural.Format(TotalMatches, "occurrence", "occurrences", "occurrences");
        var parts = CountsByKind
            .Where(static pair => pair.Value > 0)
            .OrderBy(static pair => pair.Key)
            .Select(static pair => string.Create(CultureInfo.InvariantCulture, $"{pair.Key}={pair.Value}"))
            .ToArray();
        return parts.Length == 0
            ? $"Detected {countPhrase} of sensitive data."
            : $"Detected {countPhrase} of sensitive data: {string.Join(", ", parts)}.";
    }

    public bool Equals(PiiAuditReport? other) =>
        other is not null
        && TotalMatches == other.TotalMatches
        && PiiMasker.CountsEqual(CountsByKind, other.CountsByKind);

    public override int GetHashCode() =>
        HashCode.Combine(TotalMatches, PiiMasker.HashCounts(CountsByKind));
}

public static partial class PiiMasker
{
    public const string EmailPlaceholder = "[email]";
    public static string PhonePlaceholder => ZiarnoTexts.Polish ? "[telefon]" : "[phone]";
    public static string PaymentCardPlaceholder => ZiarnoTexts.Polish ? "[karta]" : "[card]";
    public const string NipPlaceholder = "[NIP]";
    public const string RegonPlaceholder = "[REGON]";
    public static string CredentialPlaceholder => ZiarnoTexts.Polish ? "[sekret]" : "[secret]";

    private const int MaxPemBlockChars = 65_536;

    private static readonly FrozenSet<string> PlaceholderValues = new[]
    {
        "[secret]", "[token]", "[email]", "[phone]", "[card]", "[PESEL]", "[NIP]", "[REGON]", "[account]",
        "[sekret]", "[telefon]", "[karta]", "[rachunek]",
        "redacted", "masked", "hidden", "changeme", "change_me", "your_secret", "your-secret", "your_api_key",
        "your-api-key", "your_password", "your-password", "placeholder", "example", "null", "true", "false", "none",
        "missing", "expired", "required", "invalid", "revoked", "rotated", "string", "empty", "unknown", "undefined",
        "disabled", "enabled", "unconfigured", "wymagane", "brak", "niepoprawne", "wygasły", "wygasly",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<PiiKind, int> EmptyCounts =
        new Dictionary<PiiKind, int>().ToFrozenDictionary();

    // Official IBAN lengths from the ISO 13616 registry (prevents greedy consumption of adjacent words, spaces and further IBANs).
    private static readonly FrozenDictionary<string, int> IbanCountryLengths = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["AD"] = 24, ["AE"] = 23, ["AL"] = 28, ["AT"] = 20, ["AZ"] = 28, ["BA"] = 20, ["BE"] = 16, ["BG"] = 22,
        ["BH"] = 22, ["BI"] = 27, ["BR"] = 29, ["BY"] = 28, ["CH"] = 21, ["CR"] = 22, ["CY"] = 28, ["CZ"] = 24,
        ["DE"] = 22, ["DJ"] = 27, ["DK"] = 18, ["DO"] = 28, ["EE"] = 20, ["EG"] = 29, ["ES"] = 24, ["FI"] = 18,
        ["FK"] = 18, ["FO"] = 18, ["FR"] = 27, ["GB"] = 22, ["GE"] = 22, ["GI"] = 23, ["GL"] = 18, ["GR"] = 27,
        ["GT"] = 28, ["HR"] = 21, ["HU"] = 28, ["IE"] = 22, ["IL"] = 23, ["IQ"] = 23, ["IS"] = 26, ["IT"] = 27,
        ["JO"] = 30, ["KW"] = 30, ["KZ"] = 20, ["LB"] = 28, ["LC"] = 32, ["LI"] = 21, ["LT"] = 20, ["LU"] = 20,
        ["LV"] = 21, ["LY"] = 25, ["MC"] = 27, ["MD"] = 24, ["ME"] = 22, ["MK"] = 19, ["MN"] = 20, ["MR"] = 27,
        ["MT"] = 31, ["MU"] = 30, ["NI"] = 28, ["NL"] = 18, ["NO"] = 15, ["OM"] = 23, ["PK"] = 24, ["PL"] = 28,
        ["PS"] = 29, ["PT"] = 25, ["QA"] = 29, ["RO"] = 24, ["RS"] = 22, ["RU"] = 33, ["SA"] = 24, ["SC"] = 31,
        ["SD"] = 18, ["SE"] = 24, ["SI"] = 19, ["SK"] = 24, ["SM"] = 27, ["SO"] = 23, ["ST"] = 25, ["SV"] = 28,
        ["TL"] = 23, ["TN"] = 24, ["TR"] = 26, ["UA"] = 29, ["VA"] = 22, ["VG"] = 24, ["XK"] = 20, ["YE"] = 30,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly string[] KnownSecretPrefixes =
        ["sk-", "sk_", "pk_", "rk_", "ghp_", "gho_", "ghu_", "ghs_", "ghr_", "AIza", "AKIA", "ASIA", "xoxb-", "xoxp-", "xoxa-", "glpat-", "npm_", "hf_"];

    /// <summary>
    /// Redacts sensitive data according to <paramref name="options"/> (with optional checksum validation for
    /// IBAN/NRB, payment cards IIN + Luhn, PESEL, NIP and REGON) and returns the redacted text with per-category counts
    /// (without raw values).
    /// </summary>
    public static PiiRedactionResult Mask(string? text, PiiMaskOptions options) => Mask(text, options, null);

    internal static PiiRedactionResult Mask(string? text, PiiMaskOptions options, Func<PiiKind, string, string>? substitute, bool decodeJson = true, bool phoneField = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrEmpty(text))
        {
            return new PiiRedactionResult("", 0, EmptyCounts);
        }

        if (!options.AnyEnabled)
        {
            return new PiiRedactionResult(text, 0, EmptyCounts);
        }

        var counts = new Dictionary<PiiKind, int>();

        // Texts written in JSON with escape sequences are masked decoded: a number after "\n" has a letter right before it, and a hard space
        // inside a number is the six characters "\u00A0". Then the whole text as usual, so that pairs "field name: password" and JSON numbers are checked too.
        var result = !decodeJson ? text : JsonEscapes.MaskValues(text, MaskLiteral, options.Phone ? MaskNumber : null);

        string MaskLiteral(string value, bool labeled)
        {
            var inner = Mask(value, options, substitute, phoneField: labeled);
            foreach (var (kind, count) in inner.CountsByKind)
            {
                counts[kind] = counts.GetValueOrDefault(kind) + count;
            }

            return inner.RedactedText;
        }

        string MaskNumber(string value)
        {
            Increment(counts, PiiKind.Phone);
            return substitute?.Invoke(PiiKind.Phone, value) ?? PhonePlaceholder;
        }

        // 0. Structured credentials and secrets (PEM, passwords in URIs and connection strings, Authorization/x-api-key headers,
        //    key=value pairs and shorter cloud keys) BEFORE email and generic tokens, to keep the safe key and header names.
        if (options.Credentials)
        {
            result = ReplaceCredentials(result, counts);
        }

        // 1. Email (does not cut off a sentence-ending period; full support for Polish letters and punycode).
        if (options.Email && result.Contains('@'))
        {
            if (options.Pesel)
                result = PeselBeforeEmailPattern().ReplaceWithRetry(result, MaskPesel);

            result = EmailPattern().ReplaceWithRetry(result, _ =>
            {
                Increment(counts, PiiKind.Email);
                return substitute?.Invoke(PiiKind.Email, _.Value) ?? EmailPlaceholder;
            });
        }

        // 2. Bank accounts: first a linear ISO 13616 IBAN scanner (exact country length, so it never swallows adjacent words or a second IBAN),
        //    then the Polish 26-digit NRB.
        if (options.Accounts)
        {
            result = ReplaceIbans(result, options.ValidateChecksums, counts, substitute);
            result = StrictNrbPattern().ReplaceWithRetry(result, m =>
            {
                if (options.ValidateChecksums && !PolishIds.IsValidIban(m.Value))
                {
                    return m.Value;
                }

                Increment(counts, PiiKind.Account);
                return substitute?.Invoke(PiiKind.Account, m.Value) ?? AccountPlaceholder;
            });
        }

        // 3. Tokens and secrets (JWT/JWS and high-entropy keys; no false alarms on URLs, paths and key=value).
        if (options.Tokens)
        {
            result = JwtPattern().ReplaceWithRetry(result, _ =>
            {
                Increment(counts, PiiKind.Token);
                return TokenPlaceholder;
            });

            result = ReplaceTokens(result, counts);
        }

        // 4. International phones (+CC..., (+CC)..., 00CC...) BEFORE national numbers, so that PESEL/NIP/REGON/card patterns do not split +48...
        if (options.Phone)
        {
            result = CompactPhones(result);

            // The pattern also takes digits that follow the number (postal code, date, another number). Only the number itself is masked and
            // the search continues right behind it, so a second number next to it is found too.
            var source = result;
            var masked = new StringBuilder();
            var position = 0;
            while (InternationalGroupedPhonePattern().MatchWithRetry(source, position) is { Success: true } match)
            {
                var phone = TrimToInternationalPhone(match.Value);
                var plausible = IsPlausibleInternationalPhone(phone) && !StartsWithSignedAmount(source, match.Index)
                    && !IsCodeWithLetters(source, match.Index, phone);
                masked.Append(source, position, match.Index - position);
                if (plausible)
                {
                    Increment(counts, PiiKind.Phone);
                    masked.Append(substitute?.Invoke(PiiKind.Phone, phone) ?? PhonePlaceholder);
                }
                else
                {
                    masked.Append(match.Value);
                }

                position = match.Index + (plausible ? phone.Length : match.Length);
            }

            if (position > 0)
            {
                result = masked.Append(source, position, source.Length - position).ToString();
            }
        }

        // 5. 14-digit REGON of a local unit BEFORE payment cards, PESEL and NIP.
        if (options.Regon)
        {
            result = Regon14CandidatePattern().ReplaceWithRetry(result, m =>
            {
                if (options.ValidateChecksums && !PolishIds.IsValidRegon(m.Value))
                {
                    return m.Value;
                }

                Increment(counts, PiiKind.Regon);
                return substitute?.Invoke(PiiKind.Regon, m.Value) ?? RegonPlaceholder;
            });
        }

        // 6. Payment cards (13–19 digits with an IIN prefix and a Luhn checksum; protects 14-digit REGON, timestamps, EAN-13 and fragments of invalid NRB numbers).
        if (options.PaymentCards)
        {
            var source = result;
            result = CardCandidatePattern().ReplaceWithRetry(source, m =>
            {
                // Digits after a 4-4-4-4 number can also be an expiry date, a CVV or a day ("4532 0151 1283 0366 12/28"), or the start of
                // another number. The checksum of all the digits fits by chance once in ten times, so it also matters whether the last of them
                // continue in a date or start another number ("0366 120-456-32-19", "0366 609 234 567").
                var card = m.Value;
                var plausible = IsPlausibleCard(card, options.ValidateChecksums);
                var end = m.Index + m.Length;
                if (card.Length > 19
                    && !char.IsAsciiDigit(card[4]) && !char.IsAsciiDigit(card[9]) && !char.IsAsciiDigit(card[14]) && !char.IsAsciiDigit(card[19])
                    && IsPlausibleCard(card[..19], options.ValidateChecksums) && (!plausible || OtherNumberFollows(end)))
                {
                    card = card[..19];
                }
                else if (!plausible)
                {
                    return m.Value;
                }

                if (IsLongCode(source, m.Index, card)) return m.Value;
                Increment(counts, PiiKind.PaymentCard);
                return (substitute?.Invoke(PiiKind.PaymentCard, card) ?? PaymentCardPlaceholder) + m.Value[card.Length..];

                // Even with phone masking turned off, the first digits of a phone number do not belong to the card.
                bool OtherNumberFollows(int end) => end + 1 < source.Length && char.IsAsciiDigit(source[end + 1])
                    && (source[end] is '-' or '/' or '.' or ',' or ':' || Mask(source.Substring(m.Index + 20, Math.Min(source.Length - m.Index - 20, 48)),
                        PiiMaskOptions.StrictPrivacy with { PaymentCards = false, Credentials = false, Tokens = false, ValidateChecksums = options.ValidateChecksums },
                        (_, _) => "\0", decodeJson: false).RedactedText.StartsWith('\0'));
            });
        }

        // A complete pair of phones takes precedence over a PESEL or NIP formed by some of their groups.
        if (options.Phone)
        {
            // Complete adjacent numbers are separate phones. Keep the original space between them.
            if (phoneField) result = PhoneFieldPattern().ReplaceWithRetry(result, MaskPhones);
            result = ReplaceDomesticPhones(result, AdjacentPhonePattern(), MaskPhones, scanPairs: true);

            string MaskPhones(Match match)
            {
                var phones = match.Groups["phone"].Captures;
                var joined = new StringBuilder(match.Length);
                var from = 0;
                foreach (Capture part in phones)
                {
                    var offset = part.Index - match.Index;
                    joined.Append(match.ValueSpan[from..offset]);
                    var number = part.Value;
                    if (!match.Groups["labeled"].Success && number[0] != '(' && char.IsAsciiDigit(number[2]) && !IsPlausiblePolishGroupedPhone(number))
                    {
                        joined.Append(number);
                    }
                    else
                    {
                        Increment(counts, PiiKind.Phone);
                        joined.Append(substitute?.Invoke(PiiKind.Phone, number) ?? PhonePlaceholder);
                    }
                    from = offset + part.Length;
                }
                return joined.ToString();
            }
        }

        // 7. PESEL in one piece or in groups of 6 and 5 or 3, 3, 3 and 2 digits.
        if (options.Pesel)
        {
            result = StrictPeselPattern().ReplaceWithRetry(result, MaskPesel);
        }

        string MaskPesel(Match match)
        {
            if (options.ValidateChecksums && !PolishIds.IsValidPesel(match.Value))
                return match.Value;

            Increment(counts, PiiKind.Pesel);
            return substitute?.Invoke(PiiKind.Pesel, match.Value) ?? PeselPlaceholder;
        }

        // 8. NIP with an optional PL prefix. Check a short final group before interpreting it as an extension.
        if (options.Nip)
        {
            result = NipCandidatePattern().ReplaceWithRetry(result, m =>
            {
                if (options.ValidateChecksums && !PolishIds.IsValidNip(m.Value))
                {
                    return m.Value;
                }

                Increment(counts, PiiKind.Nip);
                return substitute?.Invoke(PiiKind.Nip, m.Value) ?? NipPlaceholder;
            });
        }

        // 9. 9-digit REGON of an entity (contiguous, so it does not collide with a grouped Polish phone number).
        if (options.Regon)
        {
            result = Regon9CandidatePattern().ReplaceWithRetry(result, m =>
            {
                if (options.ValidateChecksums && !PolishIds.IsValidRegon(m.Value))
                {
                    return m.Value;
                }

                Increment(counts, PiiKind.Regon);
                return substitute?.Invoke(PiiKind.Regon, m.Value) ?? RegonPlaceholder;
            });
        }

        // 10. Polish landline phones and phones grouped 3-3-3 (long amounts and currency values are protected).
        if (options.Phone)
        {
            if (!ReferenceEquals(text, result) && result.Contains('+')) result = CompactPhones(result);
            result = ReplaceDomesticPhones(result, PolishLandlinePattern(), _ =>
            {
                Increment(counts, PiiKind.Phone);
                return substitute?.Invoke(PiiKind.Phone, _.Value) ?? PhonePlaceholder;
            });

            result = ReplaceDomesticPhones(result, PolishGroupedPhonePattern(), m =>
            {
                if (m.Value[0] != '(' && char.IsAsciiDigit(m.Value[2]) && !IsPlausiblePolishGroupedPhone(m.Value))
                {
                    return m.Value;
                }

                Increment(counts, PiiKind.Phone);
                return substitute?.Invoke(PiiKind.Phone, m.Value) ?? PhonePlaceholder;
            });
        }

        string CompactPhones(string source) => InternationalE164PhonePattern().ReplaceWithRetry(source, m =>
        {
            var series = m.Groups["phone"].Captures;
            if (series.Count > 1)
            {
                if (m.Index > 0 && source[m.Index - 1] == ')') return m.Value;
                var phones = new StringBuilder(m.Length);
                foreach (Capture part in series)
                {
                    Increment(counts, PiiKind.Phone);
                    phones.Append(substitute?.Invoke(PiiKind.Phone, part.Value) ?? PhonePlaceholder);
                }
                return phones.ToString();
            }

            if (!IsPlausibleInternationalPhone(m.Value) || IsCodeWithLetters(source, m.Index, m.Value))
                return m.Value;
            Increment(counts, PiiKind.Phone);
            return substitute?.Invoke(PiiKind.Phone, m.Value) ?? PhonePlaceholder;
        });

        var total = 0;
        foreach (var count in counts.Values)
        {
            total += count;
        }

        return new PiiRedactionResult(
            total > 0 && decodeJson && substitute is null ? QuoteJsonPlaceholders(text, result) : result,
            total,
            counts.Count == 0 ? EmptyCounts : counts.ToFrozenDictionary());
    }

    /// <summary>
    /// Audits a text for sensitive data without returning raw values.
    /// When <paramref name="options"/> is <c>null</c>, it uses <see cref="PiiMaskOptions.StrictPrivacy"/>
    /// (fail-closed: all 9 categories with checksum validation).
    /// </summary>
    public static PiiAuditReport Audit(string? text, PiiMaskOptions? options = null)
    {
        var result = Mask(text, options ?? PiiMaskOptions.StrictPrivacy);
        return new PiiAuditReport(result.TotalMatches, result.CountsByKind);
    }

    private static string QuoteJsonPlaceholders(string original, string masked) =>
        ReferenceEquals(original, masked) || original.AsSpan().TrimStart() is not ['{' or '[', ..] ? masked
            : JsonEscapes.QuoteRedactions(original, masked,
                [AccountPlaceholder, PeselPlaceholder, TokenPlaceholder, NipPlaceholder, RegonPlaceholder, PaymentCardPlaceholder, PhonePlaceholder, CredentialPlaceholder]);

    private static string ReplaceCredentials(string text, Dictionary<PiiKind, int> counts)
    {
        var result = ReplacePemPrivateKeys(text, counts);

        // Passwords in URIs: scheme://user:password@host (keeps the scheme, user and host; leaves ordinary addresses without a password alone).
        if (result.Contains("://", StringComparison.Ordinal))
        {
            result = UriCredentialPattern().ReplaceWithRetry(result, m =>
            {
                var password = m.Groups["secret"].Value;
                if (IsSafePlaceholderValue(password))
                {
                    return m.Value;
                }

                Increment(counts, PiiKind.Credential);
                return m.Groups["prefix"].Value + CredentialPlaceholder + "@";
            });
        }

        // HTTP headers Authorization / Proxy-Authorization / x-api-key / api-key.
        if (result.Contains(':', StringComparison.Ordinal))
        {
            result = AuthHeaderCredentialPattern().ReplaceWithRetry(result, m =>
            {
                var secret = m.Groups["secret"].Value;
                if (IsSafePlaceholderValue(secret))
                {
                    return m.Value;
                }

                Increment(counts, PiiKind.Credential);
                return m.Groups["prefix"].Value + CredentialPlaceholder;
            });
        }

        // Connection parameters (Password=...;, Pwd=...;, User Secret=...;, SharedAccessKey=...;, SharedAccessSignature=...;, AccountKey=...;).
        if (result.Contains('=', StringComparison.Ordinal))
        {
            result = ConnectionStringCredentialPattern().ReplaceWithRetry(result, m =>
            {
                var secret = m.Groups["secret"].Value.Trim();
                if (IsSafePlaceholderValue(secret))
                {
                    return m.Value;
                }

                Increment(counts, PiiKind.Credential);
                var q = m.Groups["quote"].Value;
                return m.Groups["prefix"].Value + q + CredentialPlaceholder + q;
            });
        }

        // Structured JSON/YAML/.env/INI assignments (api_key, OPENAI_API_KEY, client_secret, access_token, private_key, password…).
        if (result.AsSpan().IndexOfAny(':', '=') >= 0)
        {
            result = ReplaceKeyValueCredentials(result, counts);
        }

        // Known shorter cloud and messenger keys (< 32 characters, or with '.' or short prefixes that StrictTokenPattern does not cover).
        result = ShortVendorCredentialPattern().ReplaceWithRetry(result, _ =>
        {
            Increment(counts, PiiKind.Credential);
            return CredentialPlaceholder;
        });

        return result;
    }

    private static string ReplaceKeyValueCredentials(string text, Dictionary<PiiKind, int> counts)
    {
        var masked = new StringBuilder();
        var copied = 0;
        var position = 0;
        while (CredentialKeyPattern().MatchWithRetry(text, position) is { Success: true } key)
        {
            // The name first and then the value: "reset-password" is not a key, so its value is not read, but it may hold a key:
            // alias reset-password="API_KEY='…' ./reset".
            var core = key.Groups["core"];
            position = core.Index + core.Length;
            if (!HasValidCredentialKeyLeftBoundary(text, core.Index, allowHyphenPrefix: !core.Value.StartsWith("pass", StringComparison.OrdinalIgnoreCase))
                || KeyValueCredentialPattern().MatchWithRetry(text, core.Index) is not { Success: true } m)
            {
                continue;
            }

            position = m.Index + m.Length;
            var secret = m.Groups["secret"].Value.Trim();
            if (IsSafePlaceholderValue(secret))
            {
                continue;
            }

            // Protects prose after "password: " / "passwd: " (for example "Password: required, at least 12 characters", "invalid password: expected at least 8…"):
            // without quotes, with ':' as the separator and further words of the sentence after the value on the same line, the value must look like a secret.
            var q = m.Groups["quote"].Value;
            var prefix = m.Groups["prefix"].Value;
            if (q.Length == 0 && prefix.Contains(':', StringComparison.Ordinal) && IsProseWordFollowedByWords(text, position, secret))
            {
                continue;
            }

            Increment(counts, PiiKind.Credential);
            masked.Append(text, copied, m.Index - copied).Append(prefix).Append(q).Append(CredentialPlaceholder).Append(q);
            copied = position;
        }

        return copied == 0 ? text : masked.Append(text, copied, text.Length - copied).ToString();
    }

    private static bool HasValidCredentialKeyLeftBoundary(string text, int coreStart, bool allowHyphenPrefix)
    {
        // Parts of the name before the key: POSTGRES_PASSWORD, and in .NET environment variables also Smtp__Password and Providers__0__ApiKey.
        var cursor = coreStart;
        for (var segment = 0; segment < 8 && cursor > 0; segment++)
        {
            var end = cursor;
            while (end > 0 && text[end - 1] == '_')
            {
                end--;
            }

            if (end == cursor && allowHyphenPrefix && text[end - 1] == '-')
            {
                end--;
            }

            if (end == cursor)
            {
                break;
            }

            var start = end;
            while (start > 0 && end - start < 32 && char.IsAsciiLetterOrDigit(text[start - 1]))
            {
                start--;
            }

            cursor = start;
            if (start == end)
            {
                break;
            }
        }

        // A command-line switch: --password=…, -password=…
        while (cursor > 0 && text[cursor - 1] == '-')
        {
            cursor--;
        }

        return cursor == 0 || (!char.IsAsciiLetterOrDigit(text[cursor - 1]) && text[cursor - 1] is not ('_' or '-'));
    }

    private static bool IsProseWordFollowedByWords(string text, int afterMatch, string candidate)
    {
        // An ordinary word (letters only, no digits or symbols, length < 16) followed by more prose on the same line.
        if (candidate.Length >= 16)
        {
            return false;
        }

        foreach (var ch in candidate)
        {
            if (!char.IsLetter(ch))
            {
                return false;
            }
        }

        var cursor = afterMatch;
        if (cursor >= text.Length || text[cursor] is not (' ' or '\t'))
        {
            return false;
        }

        while (cursor < text.Length && text[cursor] is ' ' or '\t')
        {
            cursor++;
        }

        return cursor < text.Length && char.IsLetter(text[cursor]);
    }

    /// <summary>
    /// Linear O(N) scanner for PEM and PGP private key blocks (no regex backtracking). Recognizes full blocks
    /// <c>-----BEGIN ... PRIVATE KEY[ BLOCK]----- … -----END ... PRIVATE KEY[ BLOCK]-----</c>, variants with escaped <c>\n</c>
    /// in JSON, encrypted PEM with <c>Proc-Type:</c>/<c>DEK-Info:</c> headers and a blank line, and truncated blocks without the END footer.
    /// </summary>
    private static string ReplacePemPrivateKeys(string text, Dictionary<PiiKind, int> counts)
    {
        if (!text.Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            return text;
        }

        StringBuilder? sb = null;
        var lastCopied = 0;
        var pos = 0;

        while (pos < text.Length)
        {
            var beginIdx = text.IndexOf("-----BEGIN ", pos, StringComparison.Ordinal);
            if (beginIdx < 0)
            {
                break;
            }

            if (!TryMatchPemMarkerLine(text, beginIdx + 11, out var bodyStart))
            {
                pos = beginIdx + 11;
                continue;
            }

            var searchLimit = Math.Min(text.Length, beginIdx + MaxPemBlockChars);
            var blockEnd = FindMatchingPemEnd(text, bodyStart, searchLimit);
            if (blockEnd < 0)
            {
                blockEnd = ScanTruncatedPemBody(text, bodyStart, searchLimit);
            }

            sb ??= new StringBuilder(text.Length);
            sb.Append(text, lastCopied, beginIdx - lastCopied);
            sb.Append(CredentialPlaceholder);
            Increment(counts, PiiKind.Credential);
            lastCopied = blockEnd;
            pos = blockEnd;
        }

        if (sb is null)
        {
            return text;
        }

        sb.Append(text, lastCopied, text.Length - lastCopied);
        return sb.ToString();
    }

    // Bounded O(1) scan (at most 64 characters) per PEM header/footer line, so no O(N²).
    private static bool TryMatchPemMarkerLine(string text, int afterPrefix, out int afterMarker)
    {
        afterMarker = -1;
        const int maxLabelWindow = 64;
        var window = Math.Min(maxLabelWindow, text.Length - afterPrefix);
        if (window < "PRIVATE KEY-----".Length)
        {
            return false;
        }

        var pkIdx = text.IndexOf("PRIVATE KEY", afterPrefix, window, StringComparison.Ordinal);
        if (pkIdx < 0)
        {
            return false;
        }

        var labelSpan = text.AsSpan(afterPrefix, pkIdx - afterPrefix);
        foreach (var ch in labelSpan)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not (' ' or '-'))
            {
                return false;
            }
        }

        var tailStart = pkIdx + "PRIVATE KEY".Length;
        if (text.AsSpan(tailStart).StartsWith("-----", StringComparison.Ordinal))
        {
            afterMarker = tailStart + 5;
            return true;
        }

        if (text.AsSpan(tailStart).StartsWith(" BLOCK-----", StringComparison.Ordinal))
        {
            afterMarker = tailStart + " BLOCK-----".Length;
            return true;
        }

        return false;
    }

    private static int FindMatchingPemEnd(string text, int bodyStart, int searchLimit)
    {
        var scan = bodyStart;
        while (scan < searchLimit)
        {
            var endIdx = text.IndexOf("-----END ", scan, searchLimit - scan, StringComparison.Ordinal);
            if (endIdx < 0)
            {
                return -1;
            }

            // Do not jump over another "-----BEGIN ... PRIVATE KEY" block (prevents swallowing the next key in a bundle).
            var nextBegin = text.IndexOf("-----BEGIN ", scan, endIdx - scan, StringComparison.Ordinal);
            if (nextBegin >= 0 && TryMatchPemMarkerLine(text, nextBegin + 11, out _))
            {
                return -1;
            }

            if (TryMatchPemMarkerLine(text, endIdx + 9, out var afterEnd))
            {
                return afterEnd;
            }

            scan = endIdx + 9;
        }

        return -1;
    }

    /// <summary>Length of the line break at the start of the text: a real one, or one written in JSON as "\r\n", "\n" or "\r"; 0 when there is none.</summary>
    private static int LineBreakLength(ReadOnlySpan<char> text)
    {
        foreach (var lineBreak in (ReadOnlySpan<string>)["\r\n", "\n", "\r", "\\r\\n", "\\n", "\\r"])
        {
            if (text.StartsWith(lineBreak, StringComparison.Ordinal))
            {
                return lineBreak.Length;
            }
        }

        return 0;
    }

    private static int ScanTruncatedPemBody(string text, int start, int limit)
    {
        var cursor = start;
        var lastConsumedEnd = start;
        var sawHeader = false;
        var sawBlankAfterHeader = false;

        while (cursor < limit)
        {
            var lineStart = cursor + LineBreakLength(text.AsSpan(cursor, limit - cursor));
            var lineEnd = lineStart;
            while (lineEnd < limit && text[lineEnd] != '"' && LineBreakLength(text.AsSpan(lineEnd, limit - lineEnd)) == 0)
            {
                lineEnd++;
            }

            var line = text.AsSpan(lineStart, lineEnd - lineStart).Trim();
            if (line.Length == 0)
            {
                // RFC 1421: encrypted PEM has a blank line after the Proc-Type:/DEK-Info: headers, before the base64 body.
                if (sawHeader && !sawBlankAfterHeader && lineEnd < limit && text[lineEnd] != '"')
                {
                    sawBlankAfterHeader = true;
                    cursor = lineEnd;
                    continue;
                }

                break;
            }

            if (!IsPemBodyLine(line, out var isHeader))
            {
                break;
            }

            if (isHeader)
            {
                sawHeader = true;
            }

            lastConsumedEnd = lineEnd;
            cursor = lineEnd;
            if (cursor < limit && text[cursor] == '"')
            {
                break;
            }
        }

        return lastConsumedEnd;
    }

    private static bool IsPemBodyLine(ReadOnlySpan<char> line, out bool isHeader)
    {
        isHeader = false;
        // Proc-Type / DEK-Info / Version / Comment headers in encrypted PEM or PGP, or a pure base64 line.
        if (line.StartsWith("Proc-Type:", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("DEK-Info:", StringComparison.OrdinalIgnoreCase))
        {
            isHeader = true;
            return true;
        }

        if (line.Length < 4)
        {
            return false;
        }

        foreach (var ch in line)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('+' or '/' or '='))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafePlaceholderValue(string value)
    {
        // Strip an escaped "\n" that may remain after a PEM block was replaced with a marker inside a JSON value.
        var trimmed = value.Trim();
        while (trimmed.EndsWith("\\n", StringComparison.Ordinal) || trimmed.EndsWith("\\r", StringComparison.Ordinal))
        {
            trimmed = trimmed[..^2].Trim();
        }

        if (trimmed.Length == 0 || PlaceholderValues.Contains(trimmed))
        {
            return true;
        }

        // A single template in angle brackets, for example "<your-key>" (but NOT "<a>secret<b>"!).
        if (trimmed.Length >= 3 && trimmed[0] == '<' && trimmed.IndexOf('>', 1) == trimmed.Length - 1)
        {
            return true;
        }

        // Only asterisks or dots (for example "******", "••••") or short "xxxx"/"XXXX" placeholders (<= 32 characters) are already redacted.
        var allStarOrDot = true;
        var allX = trimmed.Length <= 32;
        foreach (var ch in trimmed)
        {
            if (ch is not ('*' or '•'))
            {
                allStarOrDot = false;
            }

            if (ch is not ('x' or 'X'))
            {
                allX = false;
            }
        }

        return allStarOrDot || allX;
    }

    internal static bool CountsEqual(IReadOnlyDictionary<PiiKind, int> a, IReadOnlyDictionary<PiiKind, int> b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (var (kind, count) in a)
        {
            if (!b.TryGetValue(kind, out var otherCount) || otherCount != count)
            {
                return false;
            }
        }

        return true;
    }

    internal static int HashCounts(IReadOnlyDictionary<PiiKind, int> counts)
    {
        var hash = new HashCode();
        foreach (var (kind, count) in counts.OrderBy(static p => p.Key))
        {
            hash.Add(kind);
            hash.Add(count);
        }

        return hash.ToHashCode();
    }

    private static void Increment(Dictionary<PiiKind, int> counts, PiiKind kind) =>
        counts[kind] = counts.TryGetValue(kind, out var current) ? current + 1 : 1;

    /// <summary>
    /// Linear O(N) IBAN scanner based on exact ISO 13616 lengths: it stops exactly at the end of the IBAN
    /// (does not consume the next word or an adjacent second IBAN) and accepts spaces, NBSP, narrow NBSP and hyphens.
    /// </summary>
    private static string ReplaceIbans(string text, bool validateChecksum, Dictionary<PiiKind, int> counts,
        Func<PiiKind, string, string>? substitute)
    {
        StringBuilder? sb = null;
        var lastCopied = 0;
        var pos = 0;
        Span<char> countryBuf = stackalloc char[2];

        while (pos < text.Length)
        {
            var prefix = IbanPrefixPattern().MatchWithRetry(text, pos);
            if (!prefix.Success)
            {
                break;
            }

            var start = prefix.Index;
            countryBuf[0] = char.ToUpperInvariant(text[start]);
            countryBuf[1] = char.ToUpperInvariant(text[start + 1]);
            var country = new string(countryBuf);

            if (!IbanCountryLengths.TryGetValue(country, out var expectedLen))
            {
                pos = start + 2;
                continue;
            }

            // Collect exactly expectedLen ASCII alphanumeric characters, with allowed separators between groups.
            var cursor = start;
            var alnumCount = 0;
            var bbanDigits = 0;
            var prevWasSep = false;
            var validStructure = true;
            while (cursor < text.Length && alnumCount < expectedLen)
            {
                var ch = text[cursor];
                if (char.IsAsciiLetterOrDigit(ch))
                {
                    if (country == "PL" && alnumCount >= 2 && !char.IsAsciiDigit(ch))
                    {
                        validStructure = false;
                        break;
                    }

                    if (alnumCount >= 4 && char.IsAsciiDigit(ch))
                    {
                        bbanDigits++;
                    }

                    alnumCount++;
                    prevWasSep = false;
                    cursor++;
                }
                else if (ch is ' ' or '\u00A0' or '\u202F' or '-' && !prevWasSep && alnumCount >= 2)
                {
                    prevWasSep = true;
                    cursor++;
                }
                else
                {
                    validStructure = false;
                    break;
                }
            }

            // The end of the IBAN must not split a longer identifier (the next character must not be an ASCII letter or digit).
            if (!validStructure
                || alnumCount != expectedLen
                || bbanDigits == 0
                || (cursor < text.Length && char.IsAsciiLetterOrDigit(text[cursor])))
            {
                pos = start + 2;
                continue;
            }

            var candidate = text[start..cursor];
            if (validateChecksum && !PolishIds.IsValidIban(candidate))
            {
                pos = start + 2;
                continue;
            }

            sb ??= new StringBuilder(text.Length);
            sb.Append(text, lastCopied, start - lastCopied);
            sb.Append(substitute?.Invoke(PiiKind.Account, candidate) ?? AccountPlaceholder);
            Increment(counts, PiiKind.Account);
            lastCopied = cursor;
            pos = cursor;
        }

        if (sb is null)
        {
            return text;
        }

        sb.Append(text, lastCopied, text.Length - lastCopied);
        return sb.ToString();
    }

    private static string ReplaceTokens(string text, Dictionary<PiiKind, int> counts) =>
        StrictTokenPattern().ReplaceWithRetry(text, m =>
        {
            if (!IsPlausibleToken(text, m))
            {
                return m.Value;
            }

            Increment(counts, PiiKind.Token);
            return TokenPlaceholder;
        });

    private static bool IsPlausibleToken(string text, Match m)
    {
        var value = m.Value;
        var start = m.Index;
        var end = start + m.Length;

        // Do not cut into the local part of an email address (for example when Email = false, Tokens = true).
        if (end < text.Length && text[end] == '@')
        {
            return false;
        }

        // Do not redact URL paths (preceded by "://" in the same word without spaces).
        if (IsInsideUrl(text, start))
        {
            return false;
        }

        // Do not redact absolute Unix file paths (for example "/mnt/data/builds/app-20261128/...").
        if (value[0] == '/')
        {
            return false;
        }

        // Known API key or token prefix -> always a secret.
        foreach (var prefix in KnownSecretPrefixes)
        {
            if (value.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        var hasUpper = false;
        var hasLower = false;
        var hasDigit = false;
        var hasBase64Mark = false;
        var letterCount = 0;
        var hyphenCount = 0;
        var slashCount = 0;
        foreach (var ch in value)
        {
            if (char.IsAsciiLetterUpper(ch)) { hasUpper = true; letterCount++; }
            else if (char.IsAsciiLetterLower(ch)) { hasLower = true; letterCount++; }
            else if (char.IsAsciiDigit(ch)) { hasDigit = true; }
            else if (ch is '+' or '=') { hasBase64Mark = true; }
            else if (ch == '-') { hyphenCount++; }
            else if (ch == '/') { slashCount++; }
        }

        if (!hasDigit || letterCount == 0)
        {
            return false;
        }

        // Exclude malformed hyphenated IBAN/account numbers with only the two country letters (for example PL00-1090-1014-...).
        if (letterCount <= 3 && hyphenCount >= 4)
        {
            return false;
        }

        // Exclude ordinary multi-segment paths in lowercase (without the base64 characters "+"/"=" and without mixed case).
        if (slashCount >= 2 && !hasBase64Mark && !(hasUpper && hasLower))
        {
            return false;
        }

        // Exclude long lowercase word identifiers with many hyphens (for example "invoice-summary-report-2026-11-28-v1").
        if (hyphenCount >= 3 && !hasUpper && !hasBase64Mark && slashCount == 0)
        {
            return false;
        }

        return true;
    }

    private static bool IsInsideUrl(string text, int start)
    {
        var i = start;
        while (i > 0 && !char.IsWhiteSpace(text[i - 1]) && text[i - 1] is not ('"' or '\'' or '<' or '(' or '['))
        {
            i--;
        }

        if (i == start)
        {
            return false;
        }

        return text.AsSpan(i, start - i).Contains("://", StringComparison.Ordinal);
    }

    private static bool IsLongCode(string text, int start, string value)
    {
        if (value.Length != 19 || !AllHyphenGroups(value)) return false;
        return IsOtherHalf(start - 20, start - 1) || IsOtherHalf(start + 20, start + 19);

        bool IsOtherHalf(int index, int separator) => index >= 0 && index <= text.Length - 19 && text[separator] == '-'
            && (index == 0 || !char.IsAsciiDigit(text[index - 1]))
            && (index + 19 == text.Length || !char.IsAsciiDigit(text[index + 19]))
            && AllHyphenGroups(text.AsSpan(index, 19))
            && (!IsPlausibleCard(value, validateChecksum: true) || !IsPlausibleCard(text.Substring(index, 19), validateChecksum: true));

        static bool AllHyphenGroups(ReadOnlySpan<char> span)
        {
            for (var i = 0; i < span.Length; i++)
            {
                if (i % 5 == 4 ? span[i] != '-' : !char.IsAsciiDigit(span[i])) return false;
            }
            return true;
        }
    }

    private const string CardTail = @"(?:[ \u00A0\u202F\-]\d{4}[ \u00A0\u202F\-]\d{4}[ \u00A0\u202F\-]\d{4,7}|[ \u00A0\u202F\-]\d{6}[ \u00A0\u202F\-]\d{4,5})";
    private const string FullCard = @"(?:\d{4}" + CardTail + @"|\d{13,19})";

    private static bool IsPlausibleCard(string raw, bool validateChecksum)
    {
        if (validateChecksum)
        {
            return PolishIds.IsValidPaymentCard(raw) && !PolishIds.IsValidRegon(raw);
        }

        var digits = 0;
        var allZeros = true;
        foreach (var ch in raw)
        {
            if (char.IsAsciiDigit(ch))
            {
                digits++;
                if (ch != '0')
                {
                    allZeros = false;
                }
            }
        }

        return digits is >= 13 and <= 19 && !allZeros;
    }

    private static readonly char[] PhoneSeparators = [' ', '\u00A0', '\u202F', '.', '-'];

    private static string TrimToInternationalPhone(string raw)
    {
        // +48: exactly 9 national digits. "+48 (0) 601 234 567" does not match this pattern and stays whole.
        if (PolishInternationalPhonePrefix().MatchWithRetry(raw) is { Success: true } polish)
        {
            return polish.Value;
        }

        // Other countries: groups are cut from the end until the number fits the 15 digits of E.164. The 00... notation stays as it is
        // (more often it is an ordinary digit sequence, for example an invalid account number).
        var phone = raw;
        while (raw[0] != '0' && !IsPlausibleInternationalPhone(phone) && phone.LastIndexOfAny(PhoneSeparators) is > 0 and var cut)
        {
            phone = phone[..cut].TrimEnd(PhoneSeparators);
        }

        return phone;
    }

    [GeneratedRegex(@"^(?:\(\+48\)|\+48|0048)(?:[ \u00A0\u202F.\-]*\(?\d\)?){9}(?!\d)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PolishInternationalPhonePrefix();

    private static bool StartsWithSignedAmount(string text, int start) =>
        text[start] == '+' && SignedAmountPattern().MatchWithRetry(text.Substring(start, Math.Min(64, text.Length - start))).Success;

    // A 00 prefix in an alphanumeric code is ambiguous. Recognize 0048 followed by nine national digits.
    private static bool IsCodeWithLetters(string source, int start, string value)
    {
        var end = start + value.Length;
        return value.StartsWith("00", StringComparison.Ordinal) && end < source.Length && char.IsAsciiLetter(source[end])
            && !(value.StartsWith("0048", StringComparison.Ordinal) && value.Count(char.IsAsciiDigit) == 13);
    }

    private static bool IsPlausibleInternationalPhone(string raw)
    {
        var digits = 0;
        var i = 0;
        // Skip the international "00" prefix when counting the E.164 length (at most 15 digits after the prefix).
        if (raw.StartsWith("00", StringComparison.Ordinal))
        {
            i = 2;
        }

        for (; i < raw.Length; i++)
        {
            if (char.IsAsciiDigit(raw[i]))
            {
                digits++;
            }
        }

        return digits is >= 9 and <= 15;
    }

    // Find possible phone numbers before checking labels, nearby numbers and currencies. The \G anchor
    // keeps the regex at the candidate's start while preserving the original context. This gives each
    // candidate its own timeout even after a large column of amounts.
    private static string ReplaceDomesticPhones(string text, Regex pattern, MatchEvaluator replace, bool scanPairs = false)
    {
        StringBuilder? result = null;
        HashSet<int>? rejected = null;
        var copied = 0;
        for (var start = 0; start <= text.Length - 9; start++)
        {
            if (start > 0 && char.IsDigit(text[start - 1])) continue;
            if (!CouldStartPhone(text.AsSpan(start), scanPairs) || rejected?.Remove(start) == true) continue;
            var match = pattern.MatchWithRetry(text, start);
            if (!match.Success) continue;
            if (scanPairs && match.Groups["rejected"].Success)
            {
                // A rejected series has no valid ending. Each subsequent number follows a digit and a
                // space, which rules out PhoneLabelEnd and PhoneBeforeDetail as well. Skip those exact
                // starts to avoid scanning the same suffix repeatedly. Later passes can still mask
                // individual numbers.
                rejected ??= [];
                foreach (Capture part in match.Groups["phone"].Captures)
                    if (part.Index != start) rejected.Add(part.Index);
                continue;
            }

            result ??= new StringBuilder(text.Length);
            result.Append(text, copied, start - copied).Append(replace(match));
            copied = start + match.Length;
            start = copied - 1;
        }

        return result is null ? text : result.Append(text, copied, text.Length - copied).ToString();

        static bool CouldStartPhone(ReadOnlySpan<char> tail, bool allowCompact)
        {
            // Look for an area code in parentheses or separators in a 2-3-2-2 or 3-3-3 layout.
            // Nine consecutive digits need a phone label. A decimal fraction rules them out.
            if (tail[0] == '(') return char.IsAsciiDigit(tail[1]);
            if (tail[0] is < '1' or > '9') return false;
            if (Separator(tail[2])) return tail.Length >= 12 && Separator(tail[6]) && Separator(tail[9]);
            if (Separator(tail[3])) return tail.Length >= 11 && Separator(tail[7]);
            return allowCompact && !tail[..9].ContainsAnyExceptInRange('0', '9')
                && !(tail.Length >= 11 && tail[9] is ',' or '.' && char.IsDigit(tail[10]));
        }

        static bool Separator(char ch) => ch is ' ' or '\u00A0' or '\u202F' or '-';
    }

    private static bool IsPlausiblePolishGroupedPhone(string raw)
    {
        // Reject round millions from Polish financial documents (for example "100 000 000") and numbers starting with 0.
        Span<char> digits = stackalloc char[9];
        var index = 0;
        foreach (var ch in raw)
        {
            if (char.IsAsciiDigit(ch))
            {
                if (index >= 9)
                {
                    return false;
                }

                digits[index++] = ch;
            }
        }

        if (index != 9 || digits[0] == '0')
        {
            return false;
        }

        return !(digits[3] == '0' && digits[4] == '0' && digits[5] == '0'
            && digits[6] == '0' && digits[7] == '0' && digits[8] == '0');
    }

    // Email: supports Polish/Unicode letters in the local part, punycode labels (xn--) and a sentence-ending period; bounded repetition, no ReDoS.
    [GeneratedRegex(
        @"(?<![\p{L}\d])[\p{L}\d](?:[\p{L}\d._%+\-]{0,62}[\p{L}\d])?@(?:[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?\.){1,16}(?:xn--[A-Za-z0-9\-]{2,59}|[A-Za-z]{2,24})(?![A-Za-z0-9]|\.[A-Za-z0-9])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"(?<![\dA-Za-z+])\d{6}[ \u00A0\u202F\-]\d{5}(?=[.+\-][\p{L}\d][\p{L}\d._%+\-]{0,62}@)",
        RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PeselBeforeEmailPattern();

    // IBAN candidate prefix (2 country letters + optional separator + 2 check digits), without splitting words or identifiers.
    [GeneratedRegex(
        @"(?<![\dA-Za-z])[A-Za-z]{2}[ \u00A0\u202F\-]?\d{2}",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex IbanPrefixPattern();

    // Polish NRB: 26 digits, contiguous or grouped 2-4-4-4-4-4-4.
    [GeneratedRegex(
        @"(?<![\dA-Za-z+])\d{2}(?:[ \u00A0\u202F\-]?\d{4}){6}(?![\dA-Za-z])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex StrictNrbPattern();

    // JWT/JWS: 3 base64url segments (including ew/ey and == padding), without leaving a "==" tail.
    [GeneratedRegex(
        @"(?<![A-Za-z0-9_\-])e[wy][A-Za-z0-9_\-]{6,}={0,2}\.[A-Za-z0-9_\-]{4,}={0,2}\.[A-Za-z0-9_\-]{4,}={0,2}(?![A-Za-z0-9_\-=])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex JwtPattern();

    // Long tokens/secrets (at least 32 characters, optional "={0,2}" padding only at the end, GUIDs excluded).
    [GeneratedRegex(
        @"(?<![A-Za-z0-9_\-+=/])(?![0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}(?![A-Za-z0-9_\-+=/]))(?=[A-Za-z0-9_\-+/]*\d)(?=[A-Za-z0-9_\-+/]*[A-Za-z])[A-Za-z0-9_\-+/]{32,}={0,2}(?![A-Za-z0-9_\-+=/])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex StrictTokenPattern();

    // A grouped phone may touch the next word. An attached currency or another digit group still belongs to the number.
    private const string AttachedPhoneLabel = @"(?<=(?<!\p{L})(?:tel|telefon|nr|gsm|fax))";
    private const string MonthYear = @"(?:0[1-9]|1[0-2])/(?:\d{2}|(?:19|20)\d{2})(?![\d/\-])";
    private const string ExcludeLabeledCode = @"(?!(?<=\b(?:kod|code|sku|id|ref|seria|symbol)[ .:#\t\u00A0\u202F]{1,6})"
        + @"\d{2,3}-\d{3}-(?:\d{3}|\d{2}-\d{2})(?-i:[A-Z]{1,3})\d{0,3}\b)";
    private const string PhoneEnd = @"(?!\d|-(?!" + MonthYear + "))";
    private const string PhoneCurrency = @"(?:z(?:ł|\\+u014[12])(?:oty|ote|otego|otych)?|PLN|EUR|USD|GBP|CHF)(?:netto|brutto)?\b";
    private const string QuantitySuffix = @"(?:[ \t\u00A0\u202F]|\\+u(?:0020|00A0|202F)|\\+t)*(?:" + PhoneCurrency
        + @"|(?:szt(?:uk[ai]?)?|kg|kWh|MWh|km|cm|mm|mg|ml|pcs)\b)";
    private const string AmountEnd = @"(?![,.]\d|" + QuantitySuffix + ")";
    private const string BeforeNextGroup = @"(?!(?:[ \u00A0\u202F]|\\+u(?:0020|00A0|202F)(?=\d{3}(?!\d)))(?!(?:\d{2}-\d{3}\b|" + MonthYear
        + @"|(?:19|20)\d{2}-\d{2}-\d{2}(?=\b|T\d{2}:\d{2})|\d{1,2}\.\d{1,2}\.(?:19|20)\d{2}\b))\d)";

    private const string DomesticPhone = @"(?<phone>[1-9]\d{2}[ \u00A0\u202F\-]\d{3}[ \u00A0\u202F\-]\d{3}"
        + @"|(?:\(0?[1-9]\d\)[ \u00A0\u202F\-]?|[1-9]\d[ \u00A0\u202F\-])\d{3}[ \u00A0\u202F\-]\d{2}[ \u00A0\u202F\-]\d{2})";

    private const string PhoneLabelEnd = @"(?<=(?<!\w[-\u2010\u2011])\b(?:tel\.?|telefonu?|telephone|gsm|faxu?|faksu?|phone|mobile)[:= \t\u00A0\u202F]{0,6})";
    // An explicit label distinguishes a phone from a nine-digit company ID or a round amount without a unit.
    private const string LabeledNumber = @"(?:(?<phone>(?<!\w)[1-9][0-9]{8})(?:(?!\w)|(?=(?:wew|ext|nr)\b))|" + DomesticPhone + ")";
    private const string DateAfterPhone = @"(?:0?[1-9]|[12]\d|3[01])[./](?:0?[1-9]|1[0-2])[./](?:19|20)\d{2}\b";
    private const string PhoneRun = "(?<labeled>" + LabeledNumber + @"(?:[ \u00A0\u202F]" + LabeledNumber
        + ")*)(?:" + BeforeNextGroup + @"(?!\d|-\d)" + AmountEnd
        + @"|(?=[ \u00A0\u202F](?:" + DateAfterPhone + @"|\d{1,2}[.,]\d{1,2}(?!\d))))";
    private const string PhoneBeforeNumber = "(?:" + PhoneLabelEnd
        + @"|(?<![\dA-Za-z+\-])(?<!\d[ \u00A0\u202F])(?<!\b(?:kod|code|sku|id|ref|seria|symbol|nip|(?<!\.)pl|pesel)[ .:#\t\u00A0\u202F]{1,6}))"
        + DomesticPhone;
    private const string ShortNumberAfterPhone = PhoneBeforeNumber + @"(?=[ \u00A0\u202F]\d{1,2}(?!\d|[/\-]\d))";
    private const string PhoneBeforeDetail = PhoneBeforeNumber + @"(?=[ \u00A0\u202F](?:\d{2}-\d{3}\b|"
        + MonthYear + "|" + DateAfterPhone + @"|\d{1,2}[.,]\d{1,2}" + QuantitySuffix + "))";

    [GeneratedRegex(@"\A\s*" + PhoneRun, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PhoneFieldPattern();

    private const string PhoneSeries = @"(?:(?<![\dA-Za-z+\-])|" + AttachedPhoneLabel + @")"
        + @"(?:(?<!\d[ \u00A0\u202F])|(?=\(|[1-9]\d{2}-\d{3}-|[1-9]\d-\d{3}-\d{2}-))"
        + DomesticPhone + @"(?:[ \u00A0\u202F]" + DomesticPhone + ")+";

    [GeneratedRegex(@"\G(?:" + PhoneLabelEnd + PhoneRun + "|" + PhoneSeries + BeforeNextGroup + PhoneEnd + AmountEnd
        + "|" + PhoneBeforeDetail + "|(?<rejected>" + PhoneSeries + "))",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AdjacentPhonePattern();

    // Contiguous international E.164 phone (+48601234567 or 0048601234567), no backtracking.
    [GeneratedRegex(
        @"(?:(?<![\dA-Za-z+])|" + AttachedPhoneLabel + @")(?:(?<phone>\+[1-9]\d{8,14})+|00[1-9]\d{8,14})"
        + @"(?!\d|\+[1-9]\d{8}|[eE][+\-]?\d|ms\b)"
        + @"(?!(?:\+\d+(?:[,.]\d+)?)+[ \t\u00A0\u202F]*" + PhoneCurrency + ")" + AmountEnd,
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex InternationalE164PhonePattern();

    // Grouped international phone (+48 601 234 567, +48 601234567, (+48) 601 234 567, +48 (22) 123-45-67, 0048 22 123 45 67),
    // also with a long last group (+49 30 12345678, +49 (0)30 12345678, +48 22 6210000), but only after "+", because "00..." can be
    // a bank account number: required separator, balanced parentheses, no ReDoS. Last branch: a country code joined with the first group (+48601 234 567).
    [GeneratedRegex(
        @"(?:(?<![\dA-Za-z+])|" + AttachedPhoneLabel + @")(?:\(\+[1-9]\d{0,2}\)|(?:\+|00)[1-9]\d{0,2})(?:[ \u00A0\u202F.\-]+\d{6,14}|(?<=\+[\d)]{1,4})[ \u00A0\u202F.\-]*(?:\(0\)[ \u00A0\u202F.\-]*)?(?:\(\d{1,5}\)|\d{1,5})[ \u00A0\u202F.\-]+\d{5,8}|(?:[ \u00A0\u202F.\-]+(?:\(\d{1,4}\)|\d{1,4})){2,5}|(?<=\+[\d)]{1,4})\d{2,4}(?:[ \u00A0\u202F.\-]+\d{2,4}){2,4})(?!\d|" + PhoneCurrency + ")",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex InternationalGroupedPhonePattern();

    // An amount with a sign from a bank statement: up to 8 digits, then a date, or decimals and then a date or another amount
    // ("+1500 2026-12-24", "+1 500.00 24.12.2026", "+1500.00 2300.00"). A phone has more digits, or other groups, before a date.
    // Two amounts that together are a country code and nine digits ("+48 601.23 45.67") stay a phone.
    [GeneratedRegex(
        @"^\+(?![2-689]\d{1,2}[ \u00A0\u202F]?\d{3}\.\d{2}[ \u00A0\u202F]+\d{2}[.,]\d{2}(?!\d|[.\-]\d))(?:\d{4,8}|\d{1,2}(?:[ \u00A0\u202F]\d{3}){1,2}|\d{3}[ \u00A0\u202F]\d{3})(?:(?:\.\d{2})?[ \u00A0\u202F]+(?:(?:19|20)\d{2}([.\-])(?:0[1-9]|1[0-2])\1(?:0[1-9]|[12]\d|3[01])|(?:0?[1-9]|[12]\d|3[01])([.\-])(?:0[1-9]|1[0-2])\2(?:19|20)\d{2})(?![\d\-]|\.\d)|\.\d{2}[ \u00A0\u202F]+[+\-]?\d{1,3}(?:[ \u00A0\u202F]?\d{3})*[.,]\d{2}(?![\d\-]|\.\d))",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex SignedAmountPattern();

    // Payment cards: 4-4-4-4-1..3 (19 digits), 4-4-4-1..7, Amex 4-6-5, Diners 4-6-4 or 13–19 contiguous digits;
    // A neighboring group can belong to a larger bank account. Allow a complete second card or the year of a date.
    [GeneratedRegex(
        @"(?<![\dA-Za-z+])(?:(?:(?<!(?<!\.)\d{4}[ \u00A0\u202F\-])|(?<=(?<![\dA-Za-z+])" + FullCard + @"[ \u00A0\u202F\-]))"
        + @"(?:\d{4}[ \u00A0\u202F\-]\d{4}[ \u00A0\u202F\-]\d{4}[ \u00A0\u202F\-]\d{4}[ \u00A0\u202F\-]\d{1,3}|\d{4}[ \u00A0\u202F\-]\d{4}[ \u00A0\u202F\-]\d{4}[ \u00A0\u202F\-]\d{1,7}|\d{4}[ \u00A0\u202F\-]\d{6}[ \u00A0\u202F\-]\d{4,5})"
        + @"(?![ \u00A0\u202F]\d{4}\b(?!-\d{2}-\d{2}\b|" + CardTail + @"(?!\d)))"
        + @"(?!-\d{4}\b(?!-\d{2}-\d{2}\b|" + CardTail + @"(?![\dA-Za-z])))|\d{13,19})"
        + @"(?:(?![\dA-Za-z])|(?=\p{L}{3})(?<=(?<![\dA-Za-z+])" + FullCard + @"[ \u00A0\u202F]" + FullCard + @"))",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex CardCandidatePattern();

    [GeneratedRegex(@"(?<![\dA-Za-z+])\d{14}(?![\dA-Za-z])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Regon14CandidatePattern();

    private const string ThreeDigitGroups = @"(?:(?:\d{3}[ \u00A0\u202F]){3}|(?:\d{3}-){3})";

    [GeneratedRegex(@"(?<![\dA-Za-z+])(?:\d{6}[ \u00A0\u202F\-]\d{5}|" + ThreeDigitGroups + @"\d{2}|\d{11})(?![\dA-Za-z])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex StrictPeselPattern();

    [GeneratedRegex(
        @"(?<![\dA-Za-z+])(?:PL[ \u00A0\u202F\-]?)?(?:\d{3}[ \u00A0\u202F\-]\d{3}[ \u00A0\u202F\-]\d{2}[ \u00A0\u202F\-]\d{2}|\d{3}[ \u00A0\u202F\-]\d{2}[ \u00A0\u202F\-]\d{2}[ \u00A0\u202F\-]\d{3}|" + ThreeDigitGroups + @"\d|\d{10})(?![\dA-Za-z])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex NipCandidatePattern();

    [GeneratedRegex(@"(?<![\dA-Za-z+])\d{9}(?![\dA-Za-z])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Regon9CandidatePattern();

    // Polish landline phone: (22) 123-45-67, (022) 123-45-67 or 22 123 45 67 / 22-123-45-67. A digit next to a number written with
    // spaces may belong to a larger number; not next to parentheses, and not when it starts a postal code (00-950).
    [GeneratedRegex(
        @"\G" + ExcludeLabeledCode + @"(?:(?<![\dA-Za-z+\-])|" + AttachedPhoneLabel + @")(?:\(0?[1-9]\d\)[ \u00A0\u202F\-]?|(?<!\d[ \u00A0\u202F])[1-9]\d[ \u00A0\u202F\-])\d{3}[ \u00A0\u202F\-]\d{2}[ \u00A0\u202F\-]\d{2}" + BeforeNextGroup + PhoneEnd + @"(?!" + PhoneCurrency + ")",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex PolishLandlinePattern();

    // Polish phone grouped 3-3-3 (for example 601 234 567 or 601-234-567); excludes amounts with a fraction, a currency or an adjacent digit group
    // (a number written only with hyphens is not an amount, so a house number before it does not matter).
    [GeneratedRegex(
        @"\G(?:" + ShortNumberAfterPhone + "|"
        + ExcludeLabeledCode + @"(?:(?<![\dA-Za-z+\-])|" + AttachedPhoneLabel + @")(?:[1-9]\d{2}-\d{3}-\d{3}|(?<!\d[ \u00A0\u202F])[1-9]\d{2}[ \u00A0\u202F\-]\d{3}[ \u00A0\u202F\-]\d{3}" + BeforeNextGroup + ")" + PhoneEnd + AmountEnd + ")",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex PolishGroupedPhonePattern();

    // Passwords in URIs: scheme://user:password@host (also redis://:password@host); excludes '?' and '#' (protects port + query ?user=a@b.pl).
    [GeneratedRegex(
        @"(?<prefix>\b[a-zA-Z][a-zA-Z0-9+.\-]{1,15}://[^/\s:@""'<>?#]{0,64}:)(?<secret>[^/\s@""'<>?#]{1,2048})@",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex UriCredentialPattern();

    // HTTP headers Authorization (Bearer/Basic/Token/ApiKey) / Proxy-Authorization / x-api-key / api-key / Ocp-Apim-Subscription-Key / x-goog-api-key.
    // The default System.Text.Json encoder writes the "+" of a base64 value as "\u002B", so such an escape belongs to the value.
    [GeneratedRegex(
        @"(?<prefix>(?<![A-Za-z0-9_\-])(?:(?:\\?""?(?:proxy-)?authorization\\?""?[ \t]*:[ \t]*\\?""?(?:bearer|basic|token|apikey)[ \t]+)|(?:\\?""?(?:x-api-key|api-key|ocp-apim-subscription-key|x-goog-api-key)\\?""?[ \t]*:[ \t]*\\?""?)))(?<secret>\[[^\s\]\r\n]{1,32}\]|(?:[^\s""';,\\\r\n]|\\u[0-9A-Fa-f]{4}|\\/){6,8192})",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex AuthHeaderCredentialPattern();

    // Passwords and keys in connection strings (Password=, Pwd=, User Secret=, SharedAccessKey=, SharedAccessSignature=, AccountKey=);
    // excludes '-' before the key (protects reset-password=...) and '&'/'|' in queries and logs; handles spaces before ';' and doubled "" inside quotes.
    [GeneratedRegex(
        @"(?<prefix>(?<![A-Za-z0-9_\-])(?:password|pwd|user[ \t]+secret|sharedaccesskey|sharedaccesssignature|accountkey)[ \t]*=[ \t]*)(?:(?<quote>"")(?<secret>(?:[^""\r\n]|""""){4,8192})""|(?<quote>')(?<secret>(?:[^'\r\n]|''){4,8192})'|(?<quote>)(?<secret>\[[^\s\]\r\n]{1,32}\]|[^;""'\r\n&=|]{4,8192}(?=;)|[^;\s""'\r\n&|]{4,8192}))",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex ConnectionStringCredentialPattern();

    // Structured key=secret / key: secret pairs in JSON (with every JSON escape in the value), YAML, .env and INI.
    // The pattern is anchored directly on the core of the key name (SearchValues/SIMD); the earlier parts of the name
    // (for example AZURE_OPENAI_API_KEY, Smtp__Password; not reset-password) are checked linearly by HasValidCredentialKeyLeftBoundary.
    [GeneratedRegex(
        @"(?<core>api[_\-]?key|apikey|client[_\-]?secret|access[_\-]?token|refresh[_\-]?token|private[_\-]?key|secret[_\-]?key|signing[_\-]?key|webhook[_\-]?secret|auth[_\-]?token|passwd|password)(?:\\?[""'])?[ \t]*[:=]",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex CredentialKeyPattern();

    // The same key with its value, only at the place where the key was found (\G).
    [GeneratedRegex(
        @"\G(?<prefix>(?<core>api[_\-]?key|apikey|client[_\-]?secret|access[_\-]?token|refresh[_\-]?token|private[_\-]?key|secret[_\-]?key|signing[_\-]?key|webhook[_\-]?secret|auth[_\-]?token|passwd|password)(?:\\?[""'])?[ \t]*[:=][ \t]*)(?:(?<quote>\\?"")(?<secret>(?:[^""\\\r\n]|\\u[0-9A-Fa-f]{4}|\\[""\\/bfnrt]){6,8192})\k<quote>|(?<quote>\\?')(?<secret>(?:[^'\\\r\n]|\\u[0-9A-Fa-f]{4}|\\[""'\\/bfnrt]){6,8192})\k<quote>|(?<quote>)(?<secret>\[[^\s\]\r\n]{1,32}\]|[^\s""';,}\]\r\n&]{6,8192}))",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex KeyValueCredentialPattern();

    // Known cloud provider and messenger keys (including those < 32 characters or with dots that StrictTokenPattern misses; no collision with sk_live_).
    [GeneratedRegex(
        @"(?<![A-Za-z0-9_\-])(?:(?:AKIA|ASIA)[0-9A-Z]{16}|glpat-[A-Za-z0-9_\-]{16,64}|xox[baprs]-[0-9A-Za-z\-]{10,256}|sk-(?:ant|proj|live|test)-[A-Za-z0-9_\-]{12,256}|github_pat_[A-Za-z0-9_]{16,256}|ya29\.[A-Za-z0-9_\-\.]{16,512})(?![A-Za-z0-9_\-])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex ShortVendorCredentialPattern();
}
