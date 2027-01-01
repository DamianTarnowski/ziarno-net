# Check payment terms in a PDF

A print order gives the customer 14 days to pay EUR 1,230. The sample writes the order as a PDF, reads it back and checks the original wording and two deliberate edits. It uses no model, API key, system font or OCR service.

## Run from the repository root

Use the .NET 11 SDK. Setup needs access to GitHub Releases and NuGet. The program itself runs offline. On Linux or macOS, use a POSIX shell with `curl` and either `sha256sum` or `shasum`.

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

Both scripts download `Skan.1.0.0.nupkg` from the [Skan 1.0.0 release](https://github.com/DamianTarnowski/skan/releases/tag/v1.0.0). Before restore they compare its SHA-256 with `dd3d38e40dc1c6d134e0e645bb220dad7e5530007840dd97c634f42070c16d3d`. A mismatch stops the run. Only Skan comes from this temporary feed. The scripts remove the feed, package cache and build outputs on exit and leave your NuGet settings unchanged.

The default target is .NET 11. To use the .NET 10 runtime, set `ZiarnoTargetFrameworks=net10.0` in the script's environment. The scripts use the Ziarno project when run in this repository. For a standalone copy they request Ziarno 1.0.0 from NuGet. Set `ZiarnoPackageVersion` to request an exact package version explicitly.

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
| Two columns | The whole page accepts the swapped amounts. Each service column flags its own incorrect amount. |

The program returns zero when all checks pass. An unexpected result or a failure to create the requested file produces a nonzero exit code.

[Program.cs](Program.cs) starts with a small RGB drawing. [Kadr 1.0.0](https://www.nuget.org/packages/Kadr/1.0.0) resizes it and encodes a PNG. [Druk](https://www.nuget.org/packages/Druk/0.2.0-preview.4) embeds it alongside the order text using [Liberation Sans](https://www.nuget.org/packages/Druk.Fonts.Liberation/0.2.0-preview.4). Skan reads the PDF bytes, locates the payment term and extracts the image. Kadr inspects the recovered image header.

Only the text recovered by Skan goes into `AnswerVerifier.VerifyPages` as evidence. The checks require two recognized claims because `AllSupported` is also true when nothing was checked. Matching both values cannot prove the whole statement is correct. For example, two amounts could trade places. See [what the verifier checks](../../docs/verification.md).

## Run using only NuGet.org

Once NuGet.org offers both Skan 1.0.0 and Ziarno 1.0.0, you can skip the scripts. This command restores all five packages from NuGet.org.

```sh
dotnet run --project samples/DocumentCheck -c Release --property:ZiarnoPackageVersion=1.0.0 --property:RestoreSources=https://api.nuget.org/v3/index.json
```

Add `--property:ZiarnoTargetFrameworks=net10.0` to select .NET 10. For a standalone copy, run the command from its folder with `--project DocumentCheck.csproj`. The sample stays outside the main solution so its document and image dependencies are optional.

## When the right amount belongs to the wrong service

A second PDF breaks down the same order. Printing costs EUR 680 and delivery costs EUR 550. Both numbers appear on the page, so checking the whole page accepts an answer that swaps them.

[TwoColumns.cs](TwoColumns.cs) uses the service named in the question to select the evidence **before** checking the answer. Skan locates the heading and returns word positions. The delivery column supports EUR 550 and flags EUR 680. The printing column supports EUR 680 and flags EUR 550. The console shows the delivery result. Both checks use words from the same PDF.

This example assumes a known one-page layout with equal columns. It declines to choose a column if the label is missing or repeated, the search is incomplete or a word crosses the middle. An arbitrary PDF needs its own layout rules. The example runs this second check in memory. The optional file path saves the original order confirmation.
