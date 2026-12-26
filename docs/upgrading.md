# Upgrade to Ziarno 0.2.1

[NuGet](https://www.nuget.org/packages/Ziarno/0.2.1) · [Source at v0.2.1](https://github.com/DamianTarnowski/ziarno-net/tree/v0.2.1) · [Full change list](../CHANGELOG.md#021-2026-12-26)

This guide covers the public packages for .NET 10 and .NET 11. The changes from 0.2.0 affect how requests are handled even if your project builds unchanged.

## Keep the packages together

1. Set each Ziarno package your application already uses to `0.2.1`. If you use central package management, edit the existing entries in `Directory.Packages.props`.
2. Include `Ziarno.Generators` if you use generated tools. Each provider declares an exact dependency on the core. Resolve any `NU1608` warning before running the application.
3. Restore and rebuild. Run your own checks on each target framework you ship.

For a project with the core and OpenAI provider, run these commands in the application directory. Adjust the package list for [your providers](providers.md).

```sh
dotnet add package Ziarno --version 0.2.1 --no-restore
dotnet add package Ziarno.OpenAI --version 0.2.1 --no-restore
dotnet restore
dotnet build --no-restore
```

## What to check in your application

| If you use | Check after upgrading |
|---|---|
| [Masking](data-masking.md) | Try a name that also occurs inside an email address. Check phone arrays, JSON escapes and restoration of a numeric value next to a string of digits. Keep a refused document local. |
| [Budgets](budgets.md#read-a-pending-balance) | Read the balance at the expiry of an exported reservation. An expired estimate is released. A late receipt still counts once within the in-memory history. |
| [Batches](budgets.md#background-jobs) | Set the payer when you submit. A batch submitted without one stays outside the collector’s budget. Record usage only on the first read of the results. |
| [Generated tools](tools.md#optional-fields-and-strict-mode) | Check nested fields that can be omitted. Mark a property as required only if the model must supply it. |
| [Drafts and durable runs](experimental-apis.md#your-own-store) | In a concurrent store, override the two-step `RejectAsync` default. Compare `approvalHash` and reject in one update. Preserve renewed leases and resume the same run ID after an uncertain save. |
| [Realtime voice](providers.md#realtime-voice) | Check the order of queued messages when changing Gemini Live settings. Reconcile interrupted turns with the provider’s bill when usage never arrived. |

## Check without a provider

Run the [budget example](../samples/Budget/README.md) from the source tree or either [masking example](data-masking.md) against the installed package. The [web service guide](getting-started.md#check-startup-without-a-key) also has a local startup check. Calling a model or running live tests can incur a charge.
