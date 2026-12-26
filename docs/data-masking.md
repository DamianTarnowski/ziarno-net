# Mask personal data before a request

Start with the fields the task needs. If a model can answer without a contact list, leave the list out. Use masking for the remaining text and test the formats your application accepts. Recognition depends on labels, separators and checksums. A count of zero does not establish that the text is anonymous.

Both examples below run locally with the core package. Each is a complete `Program.cs`. Use a new console project and run one example at a time with `dotnet run`.

```sh
dotnet new console -o ContactCheck
cd ContactCheck
dotnet add package Ziarno --version 0.2.1
```

## Count and remove recognized values

```csharp
using Ziarno.Tools;

const string contact = "Email jan@example.org, tel. 601234567";
var result = PiiMasker.Mask(contact, PiiMaskOptions.StrictPrivacy);
Console.WriteLine($"Emails: {result.CountOf(PiiKind.Email)}");
Console.WriteLine($"Phones: {result.CountOf(PiiKind.Phone)}");
Console.WriteLine(result.RedactedText);
```

Expect one email and one phone. Only the returned text contains the replacements. The original string stays in memory. For counts alone, use `PiiMasker.Audit` with an explicit option set.

| Option set | What it looks for |
|---|---|
| `Default` | Bank accounts, PESEL identifiers and tokens |
| `Secrets` | Tokens and structured credentials |
| `PersonalData` | The default categories plus email, phone and payment card numbers |
| `StrictPrivacy` | All nine categories, including structured credentials and Polish NIP and REGON identifiers |

The short `PiiMasker.Mask(text)` overload returns a string. It covers accounts, PESEL and tokens. Use the overload with options for checksum validation, contact details or a count by category. Neither overload creates a map for restoring values.

## Restore a value for the same user

Use a separate `AiPseudonymizationSession` for one run in one authorized case. Set an `AiAuditContext` with a tenant, a user and a case scope before creating the session. Keep it active until you finish restoring values. The IDs below stand in for authenticated application data. This example opts into [two experimental APIs](experimental-apis.md) locally.

```csharp
using System.Text.Json;
using Ziarno.Audit;
using Ziarno.Tools;

#pragma warning disable ZIARNO006, ZIARNO008
using var context = new AiAuditContext("shop", "operator", "case-42").Use();
using var session = new AiPseudonymizationSession();

const string input = """{"name":"Jan","email":"jan@example.org","phone":[601234567,"601234567"]}""";
var masked = session.Protect("contact", input, [new AiPseudonymizationTerm("Jan", "person")]);

using var restored = JsonDocument.Parse(session.RestoreText(masked));
var phones = restored.RootElement.GetProperty("phone");
Console.WriteLine($"Email hidden: {!masked.Contains("example.org", StringComparison.Ordinal)}");
Console.WriteLine($"Phone types: {phones[0].ValueKind}, {phones[1].ValueKind}");
#pragma warning restore ZIARNO006, ZIARNO008
```

Expect `Email hidden: True` and `Phone types: Number, String`. The match for “Jan” cannot split the email address. A protected number occupies a quoted marker in JSON. A whole value regains its original type on restoration. A marker embedded in a longer string stays text. Common phone field names such as `phone`, `phoneNumber`, `tel`, `telefon` and `fax` apply to direct array entries too.

## Before sending text

The session masks recognized contact details, account and card numbers, PESEL, NIP, REGON, supported document numbers and your dictionary terms. It refuses tokens and structured credentials detected by `PiiMaskOptions.Secrets`. Handle a refusal locally. Never retry with the original text.

| Input | Limit |
|---|---|
| Source field | A non-blank name up to 256 characters |
| Text | At most 384,000 UTF-16 code units both before and after substitution |
| Case dictionary | At most 128 values per call, each 3 to 256 characters, unique ignoring case |
| Category (`Kind`) | 1 to 32 ASCII letters or underscores, such as `person` or `case_name` |
| Session | Up to 2,048 distinct marker entries |

Register forms with a changed stem separately. The marker prefix `[[ZP_` is reserved, including in dictionary entries and decoded JSON. A pre-existing marker or more than eight levels of JSON encoded inside strings can result in an `LlmException` with `InvalidRequest`.

For a classified request, use `session.ClassifyAsync` and keep the scope returned by `session.UseForRequest` in a `using` statement around the request. Pass the approved text unchanged. The optional `tool` argument accepts a declaration only. Handle execution and field validation separately.

Use `RestoreText` for display in the original context. Dispose the session after the response. Keep the input, markers and restored values out of logs. Protect any copies held by your application separately.

[Phone cases](../tests/Ziarno.Tests/PhoneMaskingTests.cs) · [Overlapping values](../tests/Ziarno.Tests/MaskingBoundariesTests.cs) · [How to upgrade](upgrading.md) · [What logs may contain](architecture.md#what-logs-may-contain)
