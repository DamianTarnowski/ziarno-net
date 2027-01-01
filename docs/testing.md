# Testing

## Offline tests

```sh
dotnet test tests/Ziarno.Tests
```

Counts vary by revision. Once packages are restored, the tests need no network or keys. With the .NET 11 SDK and both runtimes, the command above runs both targets.

To exercise just the changes to contact fields and balances, run `dotnet test tests/Ziarno.Tests --filter "FullyQualifiedName~PhoneMaskingTests|FullyQualifiedName~BudgetTests"`. To try the installed package in a clean console project, run the [two masking examples](data-masking.md).

Parsers are tested on recorded responses of real providers in `tests/Ziarno.Tests/Fixtures`. A test may cut or damage a copy of a recording to check an error path. Ziarno's own logic, such as the order of fallback models or the limits of the tool loop, is tested with scripted clients and short invented responses. Such a test never proves how a model behaves; that is what the live tests are for.

## Database tests

`tests/Ziarno.DatabaseTests` runs the PostgreSQL package on a real server. It calls no model. Point it at a server that is only for tests. We run it on PostgreSQL 16 and 17:

```sh
ZIARNO_TEST_POSTGRES="Host=localhost;Username=postgres;Password=<password>;Database=postgres" dotnet test tests/Ziarno.DatabaseTests -f net11.0
```

Without this variable the tests are skipped. Each test creates its own schema `ziarno_test_…` and drops it at the end. Some also create a role with the same prefix, so the user needs `CREATEROLE`. The run takes about a minute. It breaks connections before, during and after COMMIT, and checks that every cost is counted once.

The SQLite package needs no server. Its tests are among the offline ones.

## Check a release locally

Use the .NET 11 SDK with the .NET 10 and 11 runtimes. From a clean checkout run the solution build and offline tests, then pack the solution into a new directory outside the repository. Record the commit and the hashes of all eight packages and seven symbol archives. For an update, compare the assemblies for each target with the previous stable release before publishing. The generator is an analyzer and needs a consumer build as well.

```sh
dotnet build Ziarno.slnx -c Release
dotnet test tests/Ziarno.Tests -c Release --no-build
dotnet run --project samples/CustomProvider -c Release --no-build
dotnet run --project samples/AnswerCheck -c Release --no-build -- --measure
dotnet pack Ziarno.slnx -c Release --no-build -o ../packages
```

[DocumentCheck](../samples/DocumentCheck/README.md) is separate from the solution. Its scripts use Kadr 1.0.1, Druk and its Liberation fonts at 1.1.0, and the Skan 1.1.0 release archive. They run the single-page order and the two-column example without an API key.

[InvoiceCheck](../samples/InvoiceCheck/README.md) and [EvidenceCoverage](../samples/EvidenceCoverage/README.md) use the core library alone. Each prints a table and exits with a nonzero code if any result differs from the expected one. Run them separately from the solution.

```sh
dotnet run --project samples/InvoiceCheck -c Release
dotnet run --project samples/EvidenceCoverage -c Release
```

Add `--property:ZiarnoTargetFrameworks=net10.0` to select .NET 10. To test an installed package in place of the project reference, add `--property:ZiarnoPackageVersion=1.0.0` and use a NuGet source containing that exact version. The source and package runs should print the same table.

## Continuous integration

The [CI workflow](../.github/workflows/ci.yml) runs on pushes and pull requests to `main`. It restores and builds the solution in Release on Ubuntu, then runs `Ziarno.Tests` separately on .NET 10 and .NET 11. `Ziarno.DatabaseTests` follows on both, against a temporary PostgreSQL server that the job starts from the binaries on the runner. The live test project is only compiled. CI calls no model and needs no provider keys.

[Latest runs and test output](https://github.com/DamianTarnowski/ziarno-net/actions/workflows/ci.yml)

## Debug a released package

The core, the four providers and the two database packages have separate `.snupkg` symbol packages on NuGet. Each has a Portable PDB for .NET 10 and .NET 11. The source generator is an analyzer and has no separate symbol package.

Enable the [NuGet symbol server](https://learn.microsoft.com/dotnet/standard/library-guidance/nuget#symbol-packages) and Source Link in your debugger. When you step into Ziarno, Source Link resolves the file at the commit that built the package. For 1.0.0 that is the commit of the tag [v1.0.0](https://github.com/DamianTarnowski/ziarno-net/tree/v1.0.0). Subsequent documentation changes on `main` do not move the release tag.

## Live tests

Live tests call real models and cost money, usually a few cents for the whole run. They are skipped unless you turn them on:

```sh
dotnet user-secrets set "Ziarno:Providers:openai:ApiKey" "<key>" --project tests/Ziarno.LiveTests
ZIARNO_LIVE=1 dotnet test tests/Ziarno.LiveTests -f net11.0
```

In PowerShell, set `$env:ZIARNO_LIVE = 1` for the live test and remove it afterwards with `Remove-Item Env:ZIARNO_LIVE`. Choose one target framework per live run to avoid paying twice.

| Setting | For |
|---|---|
| `Ziarno:Providers:openai:ApiKey` | OpenAI |
| `Ziarno:Providers:anthropic:ApiKey` | Claude |
| `Ziarno:Providers:gemini:ApiKey`, or `GOOGLE_APPLICATION_CREDENTIALS` for Vertex AI | Gemini |
| `Ziarno:Providers:ollama:Endpoint` | A local Ollama with `gemma4:26b` |

Tests of a provider without credentials are skipped. All tests share a budget of 1 USD, calculated by Ziarno from its price list. When it is used up, further calls fail; the last calls can end slightly above it. Change it with `ZIARNO_LIVE_BUDGET_USD`.

With every provider they check a plain answer with usage, streaming, a typed answer, dates written in words, and a tool call in a conversation that was saved and loaded. For the cloud providers they compare token counts with the ones on the bill. For OpenAI, Claude and Ollama they check that a tool call cut off by the output limit never runs. Gemini did not return cut-off calls in our tests. Failover is tested from an address that refuses connections to Claude.

## Recording new fixtures

Set `ZIARNO_CAPTURE_DIR` to a folder before you run a live test, and the test project writes the bodies of model requests and responses there. Headers, and with them the keys, are not recorded, but prompts and answers are. Use invented data and read every file before you commit it.

`ZIARNO_RECORD_FIXTURES=1` together with `ZIARNO_LIVE=1` refreshes the token counting fixtures.

## Testing your own application

Your tests can use the real client as well. Give the test run a budget, so that a loop cannot become expensive. It counts only models with a price, so turn on `UseKnownPricing` or set your own `Pricing`:

```csharp
services.AddSingleton<ILlmBudget>(new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.50m)));
services.AddSingleton(new BudgetOptions { DefaultSubject = new BudgetSubject("tests") });
```

`ToolCatalogPreflight.Analyze` checks tool schemas against the limits of one provider without calling it, by default Claude. To check all of them:

```csharp
foreach (var profile in Enum.GetValues<StrictProviderProfile>())
{
    var report = ToolCatalogPreflight.Analyze(tools, new ToolCatalogPreflightOptions { Profile = profile });
    Assert.True(report.IsClean, report.Describe());
}
```

For an offline check, test application logic on recorded responses with synthetic inputs. Keep the recording free of private data. A recording covers that response only. Use a separate live test to check current model behavior.
