using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Providers;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// The default <see cref="ToolErrorMode.Model"/>: which argument sets do not reach the function, and which lenient ones still do.
/// No model takes part; the calls are given to the loop directly.
/// </summary>
public sealed class ToolArgumentRefusalTests
{
    private enum Unit
    {
        Hours,
        Days,
    }

    [Flags]
    private enum Channels
    {
        Mail = 1,
        Phone = 2,
    }

    private sealed class NoModel : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static async Task<string> InvokeAsync(AIFunction function, string arguments, bool insideTurn = true, bool detailed = false)
    {
        var settings = new ToolLoopSettings("default", 5, null, Strict: false);
        using var loop = new ToolLoopChatClient(new NoModel(), settings, NullLoggerFactory.Instance, null) { IncludeDetailedErrors = detailed };
        var options = new ChatOptions { Tools = [function] };
        var call = ZiarnoJson.CreateFunctionCall("c1", function.Name, arguments);
        var context = new FunctionInvocationContext
        {
            Function = function,
            CallContent = call,
            Arguments = new AIFunctionArguments(call.Arguments),
            Options = insideTurn ? new ToolTurnState(settings, options.Tools).Attach(options) : options,
        };
        return (await loop.InvokeToolAsync(context, TestContext.Current.CancellationToken))?.ToString() ?? "";
    }

    [Theory]
    [InlineData("""{"client":"Acme","limitt":3}""", true, true)]      // the misspelled limit would silently become 100
    [InlineData("""{"client":"Acme","limitt":3}""", false, true)]
    [InlineData("""{"client":"Acme","Limit":3}""", true, true)]       // names are bound with their exact case
    [InlineData("""{"client":"Acme","unit":999}""", true, true)]      // a number outside the enum
    [InlineData("""{"client":"Acme","unit":"999"}""", true, true)]
    [InlineData("""{"client":"Acme"}""", true, false)]
    [InlineData("""{"client":"Acme","limit":"3"}""", true, false)]    // the binder reads numbers from text
    [InlineData("""{"client":"Acme","unit":"days"}""", true, false)]  // and enum names in another case
    [InlineData("""{"client":"Acme","unit":1}""", true, false)]       // and numbers of enum members
    [InlineData("""{"client":"Acme","limit":3,"unit":"Days","note":"x"}""", true, false)]   // nothing is missing: no value gets lost
    public async Task Arguments_that_would_silently_become_defaults_do_not_run_the_tool(string arguments, bool insideTurn, bool refused)
    {
        var executed = 0;
        var tool = AIFunctionFactory.Create(
            (string client, int limit = 100, Unit unit = Unit.Hours) => { executed++; return "executed"; }, "transfer");

        var result = await InvokeAsync(tool, arguments, insideTurn);

        Assert.Equal(refused ? 0 : 1, executed);
        if (refused)
        {
            Assert.StartsWith("Error: ", result, StringComparison.Ordinal);
            Assert.DoesNotContain("999", result, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal("executed", result);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_unknown_name_is_repeated_only_with_detailed_errors(bool detailed)
    {
        var tool = AIFunctionFactory.Create((string client, int limit = 100) => "executed", "transfer");

        var result = await InvokeAsync(tool, """{"client":"Acme","limitt":3}""", detailed: detailed);

        Assert.StartsWith("Error: ", result, StringComparison.Ordinal);
        Assert.Equal(detailed, result.Contains("limitt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_refusal_names_the_accepted_arguments_in_the_configured_language()
    {
        var tool = AIFunctionFactory.Create((string client, int limit = 100) => "executed", "transfer");

        Assert.Contains("Accepted arguments: client, limit.", await InvokeAsync(tool, """{"client":"Acme","max":3}"""), StringComparison.Ordinal);
        using var polish = ZiarnoTexts.Use(ZiarnoLanguage.Polish);
        Assert.Contains("Przyjmowane argumenty: client, limit.", await InvokeAsync(tool, """{"client":"Acme","max":3}"""), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"channels":3}""", false)]
    [InlineData("""{"channels":"Mail, Phone"}""", false)]
    [InlineData("""{"channels":8}""", true)]
    [InlineData("""{"channels":null}""", false)]
    public async Task Flags_accept_combinations_of_their_members(string arguments, bool refused)
    {
        var tool = AIFunctionFactory.Create((Channels? channels = null) => "executed", "notify");

        Assert.Equal(!refused, await InvokeAsync(tool, arguments) == "executed");
    }

    [Fact]
    public async Task A_tool_behind_a_toolbox_is_checked_too()
    {
        var executed = 0;
        var tool = new Toolbox()
            .Write(AIFunctionFactory.Create((string client, int limit = 100) => { executed++; return "executed"; }, "transfer"))
            .For(new ToolContext("t1")).OfType<AIFunction>().Single();

        Assert.StartsWith("Error: ", await InvokeAsync(tool, """{"client":"Acme","limitt":3}"""), StringComparison.Ordinal);
        Assert.Equal(0, executed);
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"id":{"type":"string"},"limit":{"type":"integer"}}}""", false)]
    [InlineData("""{"type":"object","properties":{"id":{"type":"string"},"limit":{"type":"integer"}},"additionalProperties":true}""", false)]
    [InlineData("""{"type":"object","properties":{"id":{"type":"string"},"limit":{"type":"integer"}},"additionalProperties":false}""", true)]
    [InlineData("""{"type":"object"}""", false)]
    public async Task A_function_with_its_own_schema_decides_about_extra_arguments(string schema, bool refused)
    {
        var result = await InvokeAsync(new RemoteTool(schema), """{"id":"7","trace":"x"}""");

        Assert.Equal(!refused, result == "executed");
    }

    [Fact]
    public async Task A_function_that_takes_the_whole_argument_set_gets_undeclared_names()
    {
        var tool = AIFunctionFactory.Create(
            ([Description("Identifier")] string id, AIFunctionArguments all, int limit = 100) => all.ContainsKey("trace") ? "executed" : "lost", "lookup");

        Assert.Equal("executed", await InvokeAsync(tool, """{"id":"7","trace":"x"}"""));
    }

    private sealed class RemoteTool(string schema) : AIFunction
    {
        private readonly JsonElement _schema = JsonDocument.Parse(schema).RootElement.Clone();

        public override string Name => "remote";

        public override JsonElement JsonSchema => _schema;

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) => new("executed");
    }
}
