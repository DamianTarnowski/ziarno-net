# Check payment terms in a PDF

A print order gives the customer 14 days to pay EUR 1,230. The sample writes the order as a PDF, reads it back and checks the original wording and two deliberate edits. It uses no model, API key, system font or OCR service.

## Run from the repository root

Use the .NET 11 SDK and Git. Setup needs access to GitHub and NuGet. The program itself runs offline. On Linux or macOS, use a POSIX shell.

```sh
sh samples/DocumentCheck/run.sh
```

On Windows, use PowerShell 7.4 or newer.

```powershell
pwsh -NoProfile -File samples/DocumentCheck/run.ps1
```

To keep a copy of the one-page order, pass a new file name ending in `.pdf` to either script.

```sh
sh samples/DocumentCheck/run.sh "$PWD/order.pdf"
```

```powershell
pwsh -NoProfile -File samples/DocumentCheck/run.ps1 .\order.pdf
```

Both scripts verify the [Skan tag](https://github.com/DamianTarnowski/skan/tree/v0.1.0-preview.2) against commit `6ec6cd41ee05675de5b42842002256ea17acc0be` before checkout. They run `dotnet pack src/Skan/Skan.csproj -c Release` there and restore `Skan` from the resulting package. A temporary NuGet configuration maps that ID to the local feed. The scripts remove the checkout, feed, package cache and build outputs on exit. They leave your NuGet settings and any existing PDF untouched.

The default target is .NET 11. To use the .NET 10 runtime, keep the .NET 11 SDK for packing Skan and set `ZiarnoTargetFrameworks=net10.0` in the script's environment. You can also set `ZiarnoPackageVersion` to an exact version available on NuGet (1.0.0 or later) to replace the project reference with a package.

```sh
ZiarnoTargetFrameworks=net10.0 sh samples/DocumentCheck/run.sh
```

## What to look for

| Check | Expected result |
|---|---|
| PDF | One page of readable text and a 96 × 96 PNG |
| Original order | Two claims supported on page 1 |
| Replace 14 days with 7 days | Only the deadline is flagged |
| Replace EUR with USD | Only the amount with the wrong currency is flagged |

The program returns zero when all checks pass. An unexpected result or a failure to create the requested file produces a nonzero exit code.

[Program.cs](Program.cs) starts with a small RGB drawing. [Kadr](https://www.nuget.org/packages/Kadr/0.1.0-preview.6) resizes it and encodes a PNG. [Druk](https://www.nuget.org/packages/Druk/0.2.0-preview.4) embeds it alongside the order text using [Liberation Sans](https://www.nuget.org/packages/Druk.Fonts.Liberation/0.2.0-preview.4). Skan reads the PDF bytes, locates the payment term and extracts the image. Kadr inspects the recovered image header.

Only the text recovered by Skan goes into `AnswerVerifier.VerifyPages` as evidence. The checks require two recognized claims because `AllSupported` is also true when nothing was checked. Matching both values cannot prove the whole statement is correct. For example, two amounts could trade places. See [what the verifier checks](../../docs/verification.md).

## Use an existing package feed

If your feeds already supply the pinned packages, you can skip the script.

```sh
dotnet run --project samples/DocumentCheck -c Release
```

Add `--property:ZiarnoTargetFrameworks=net10.0` to select .NET 10. To test a Ziarno package from your own feed, pass `--property:ZiarnoPackageVersion=1.0.0` with the version you have. The sample stays outside the main solution so its document and image dependencies are optional.
