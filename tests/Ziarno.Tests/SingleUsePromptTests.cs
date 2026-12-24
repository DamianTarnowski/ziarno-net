using Microsoft.Extensions.AI;
using Ziarno.Pipeline;

namespace Ziarno.Tests;

/// <summary>A single-use prompt is sent without a cache write, unless the application set a cache lifetime or there is something to read from the cache.</summary>
public sealed class SingleUsePromptTests
{
    private static ModelRoute Route(string? taskTtl = null, string? taskInstructions = null) =>
        new("m", "openai", "OpenAI", "gpt-6-luna", null, null, null, null, taskInstructions, false, null) { PromptCacheTtl = taskTtl };

    private static ChatOptions SingleUse(string? instructions = "Be brief.") =>
        new() { Instructions = instructions, AdditionalProperties = new() { [ZiarnoKeys.SingleUsePrompt] = true } };

    private static object? Ttl(ChatOptions options) => options.AdditionalProperties?.GetValueOrDefault(ZiarnoKeys.PromptCacheTtl);

    [Fact]
    public void Single_use_prompt_turns_off_the_write_and_the_call_options_stay_untouched()
    {
        var options = SingleUse();

        Assert.Equal("off", Ttl(ModelDefaultsChatClient.Apply(options, Route())));
        Assert.Null(Ttl(options));
        Assert.Null(Ttl(ModelDefaultsChatClient.Apply(new ChatOptions { Instructions = "Be brief." }, Route())));
    }

    [Fact]
    public void Setting_of_the_call_and_of_the_task_takes_precedence()
    {
        Assert.Equal("1h", Ttl(ModelDefaultsChatClient.Apply(SingleUse().WithPromptCacheTtl("1h"), Route(taskTtl: "off"))));
        Assert.Equal("5m", Ttl(ModelDefaultsChatClient.Apply(SingleUse(), Route(taskTtl: "5m"))));
    }

    [Fact]
    public void Tools_or_long_instructions_keep_the_write()
    {
        var tools = SingleUse();
        tools.Tools = [AIFunctionFactory.Create(() => "ok", "tool")];

        Assert.Null(Ttl(ModelDefaultsChatClient.Apply(tools, Route())));
        Assert.Null(Ttl(ModelDefaultsChatClient.Apply(SingleUse(new string('a', 3001)), Route())));
        Assert.Null(Ttl(ModelDefaultsChatClient.Apply(SingleUse(), Route(taskInstructions: new string('a', 3000)))));   // the sum counts
        Assert.Equal("off", Ttl(ModelDefaultsChatClient.Apply(SingleUse(new string('a', 3000)), Route())));
    }
}
