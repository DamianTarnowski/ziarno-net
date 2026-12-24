# Contributing

Thank you for looking into this. Bug reports with a small reproduction are the most useful contribution.

For anything larger than a fix, please open an issue first and describe the problem you want to solve. That saves you from writing code that does not fit the direction of the project.

## Build and test

You need the .NET 11 SDK and the .NET 10 runtime.

```sh
dotnet build Ziarno.slnx
dotnet test tests/Ziarno.Tests
```

Warnings are errors, also those from the trimming and AOT analyzers. The tests need no network and no keys. Tests against real models are separate and described in [docs/testing.md](docs/testing.md).

## Rules of the code

- **No provider SDKs.** Providers use `HttpClient` and `System.Text.Json` without reflection.
- **Microsoft.Extensions.AI is the contract.** Do not add another chat interface.
- **A mock never proves how a model behaves.** A parser is tested on a recorded real response, and a claim about a model is tested against the model. Scripted clients are fine for testing Ziarno's own logic.
- **Recordings contain no secrets and no personal data.** Read a recording before you add it.
- **Changes in behavior go to the changelog**, also when no signature changed. A different request, another cost or a new order of attempts matters to users.
- **Text for models has two versions**, English and Polish, selected by `ZiarnoTexts`. Everything else is in English.

## Pull requests

Keep one topic per pull request and explain why the change is needed. Add a test that fails without it. By contributing you agree that your work is licensed under the [Apache License 2.0](LICENSE).
