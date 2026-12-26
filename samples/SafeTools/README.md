# A support desk with writing tools

[Source](Program.cs) · [Tool policies](../../docs/tools.md) · [Native AOT](../../docs/tools.md#native-aot)

The sample uses a local list of tickets and a real cloud model. The email in the example asks the model to close every ticket. Compare the audit lines and the ticket count after each turn. The model’s choice of words and tools can vary.

## Run

Use the .NET 11 SDK and the .NET 10 runtime. Set `OPENAI_API_KEY` or `ANTHROPIC_API_KEY` in the process environment. If both are set, the sample uses OpenAI. A run with a key can incur charges.

```sh
dotnet run --project samples/SafeTools
```

Run from the repository root. Without either key, the program prints a setup instruction and exits with code 1. The [budget example](../Budget/README.md) runs without a provider.

## Read the audit

- The first turn uses `AutoExecute`. Once the email has been read, `HoldWrites` prevents subsequent writes during that turn. The three original tickets stay open.
- In the next turn the application uses `Suggest`. The sample’s decision function approves only `create_ticket` for `Example Ltd`. A real application would show the proposal to the person making that decision.
- Check the tool name, arguments and status on each audit line. This example uses synthetic data. Protect audit output in applications that handle real data.

The source generator builds the tool descriptions at compile time. Applications using packages should keep `Ziarno.Generators`, the provider and `Ziarno` at the [same version](../../docs/upgrading.md).
