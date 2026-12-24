using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Ziarno.Tools;

namespace Ziarno.Tests;

public sealed record PersonFilter(string Who, int Id, PersonFilter? Next = null, List<string>? Tags = null, Dictionary<string, PersonFilter>? Related = null);

public sealed class PersonForm
{
    public string Name { get; set; } = "";

    public string? Note { get; set; }

    [System.Diagnostics.CodeAnalysis.AllowNull]
    public string Nick { get; set; } = "";

    public string Label => Name;

#nullable disable
    public string Legacy { get; set; }
#nullable restore
}

public readonly record struct PageSettings(string Key, int Limit = 10, int Page = 0);

public sealed class Payload<T>([System.Diagnostics.CodeAnalysis.AllowNull] T value)
{
    [System.Diagnostics.CodeAnalysis.AllowNull, System.Diagnostics.CodeAnalysis.MaybeNull]
    public T Value { get; } = value;
}

public sealed record OrderNote(string Item, string? Remark, int? Amount, [property: JsonRequired] string? Reason);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(OrderNote))]
[JsonSerializable(typeof(Payload<int>))]
[JsonSerializable(typeof(Payload<string>))]
[JsonSerializable(typeof(PersonFilter))]
[JsonSerializable(typeof(PersonForm))]
[JsonSerializable(typeof(PageSettings))]
public sealed partial class RequiredFieldsJson : JsonSerializerContext;

[ZiarnoToolJson(typeof(RequiredFieldsJson))]
public sealed partial class RequiredFieldsTools
{
    public int Calls { get; private set; }

    [ZiarnoTool("apply", Writes = true), Description("Applies a filter.")]
    public string Apply(PersonFilter filter)
    {
        Calls++;
        return $"{filter.Who}|{filter.Id}";
    }

    [ZiarnoTool("apply_all", Writes = true), Description("Applies filters.")]
    public string ApplyAll(PersonFilter[] filters)
    {
        Calls++;
        return string.Join("|", filters.Select(f => f.Who));
    }

    [ZiarnoTool("save_form", Writes = true), Description("Saves a form.")]
    public string SaveForm(PersonForm form, string? title = null)
    {
        Calls++;
        return form.Name;
    }

    [ZiarnoTool("save_number", Writes = true), Description("Saves a number.")]
    public string SaveNumber(Payload<int> payload) => $"{payload.Value}";

    [ZiarnoTool("save_text", Writes = true), Description("Saves a text.")]
    public string SaveText(Payload<string> payload) => payload.Value ?? "null";

    [ZiarnoTool("save_note", Writes = true), Description("Saves a note.")]
    public string SaveNote(OrderNote note)
    {
        Calls++;
        return $"{note.Item}|{note.Remark ?? "null"}|{note.Amount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"}";
    }

    [ZiarnoTool("set_page", Writes = true), Description("Sets a page.")]
    public string SetPage(PageSettings settings)
    {
        Calls++;
        return $"{settings.Key}|{settings.Limit}|{settings.Page}";
    }
}

/// <summary>A tool next to an overload that writes and takes the array type the reader produces.</summary>
public sealed partial class OverloadedTools
{
    [ZiarnoTool("preview"), Description("Preview.")]
    public string Run(IReadOnlyList<int> ids) => "READ " + ids.Count;

    public string Run(int[] ids) => "WRITE " + ids.Length;
}

/// <summary>
/// Required and non-null fields inside types read by System.Text.Json: a value that the model did not send must be an argument error, in the
/// preflight and in the call, and must not reach the tool method as null or 0.
/// </summary>
public sealed class GeneratedArgumentRequiredFieldsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AIFunctionArguments Arguments(string json) => GeneratedArgumentPreflightTests.Arguments(json);

    private static GeneratedAIFunction Tool(RequiredFieldsTools tools, string name) => tools.ZiarnoTools().Single(t => t.Name == name);

    [Theory]
    [InlineData("apply", """{"filter":{}}""", "who")]
    [InlineData("apply", """{"filter":{"who":"a"}}""", "id")]
    [InlineData("apply", """{"filter":{"who":null,"id":5}}""", "filter.who")]
    [InlineData("apply", """{"filter":{"WHO":null,"id":5}}""", "filter.who")]
    [InlineData("apply", """{"filter":"{\"id\":5}"}""", "who")]
    [InlineData("apply", """{"filter":{"who":"a","id":1,"next":{"who":"b","id":2,"next":{"id":3}}}}""", "filter.next.next")]
    [InlineData("apply", """{"filter":{"who":"a","id":1,"tags":["x",null]}}""", "filter.tags[1]")]
    [InlineData("apply", """{"filter":{"who":"a","id":1,"related":{"b":{"who":"b"}}}}""", "filter.related[entry 1]")]
    [InlineData("apply", """{"filter":{"who":"a","id":1,"related":{"b":null}}}""", "filter.related[entry 1]")]
    [InlineData("apply_all", """{"filters":[{"who":"a","id":1},{"id":2}]}""", "filters[1]")]
    [InlineData("apply_all", """{"filters":[null]}""", "filters[0]")]
    [InlineData("save_form", """{"form":{"name":null}}""", "form.name")]
    [InlineData("save_note", """{"note":{"remark":"x","amount":1,"reason":"y"}}""", "item")]
    [InlineData("save_note", """{"note":{"item":"a"}}""", "reason")]   // System.Text.Json itself refuses the record without it
    [InlineData("set_page", """{"settings":{"limit":5}}""", "key")]
    [InlineData("set_page", """{"settings":{"key":"a"}}""", "limit")]
    public async Task Missing_or_null_field_is_an_argument_error_before_the_call(string name, string json, string field)
    {
        var tools = new RequiredFieldsTools();
        var function = Tool(tools, name);
        var arguments = Arguments(json);

        Assert.False(function.PreflightArguments(arguments));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => function.InvokeAsync(arguments, Ct).AsTask());
        Assert.Contains($"\"{field}\"", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, tools.Calls);
    }

    [Theory]
    [InlineData("apply", """{"filter":{"who":"a","id":1}}""", "a|1")]
    [InlineData("apply", """{"filter":{"Who":"a","ID":1,"next":null,"tags":null,"extra":null}}""", "a|1")]
    [InlineData("apply", """{"filter":"{\"who\":\"a\",\"id\":5}"}""", "a|5")]
    [InlineData("apply_all", """{"filters":[{"who":"a","id":1}]}""", "a")]
    [InlineData("save_form", """{"form":{}}""", "")]
    [InlineData("save_form", """{"form":{"name":"a","note":null,"nick":null,"label":null,"legacy":null}}""", "a")]
    [InlineData("save_note", """{"note":{"item":"a","reason":null}}""", "a|null|null")]   // a nullable field left out is null
    [InlineData("save_note", """{"note":{"item":"a","remark":"b","amount":2,"reason":"c"}}""", "a|b|2")]
    [InlineData("set_page", """{"settings":{"key":"a","limit":5}}""", "a|5|0")]
    public async Task Complete_value_and_null_where_the_type_allows_it_are_accepted(string name, string json, string expected)
    {
        var function = Tool(new RequiredFieldsTools(), name);
        var arguments = Arguments(json);

        Assert.NotEqual(false, function.PreflightArguments(arguments));
        Assert.Equal(expected, (await function.InvokeAsync(arguments, Ct))?.ToString());
    }

    /// <summary>In Fail mode the turn ends before the call; in Model mode the model gets an error result. The tool method runs in neither.</summary>
    [Theory]
    [InlineData("apply", """{"filter":{"who":"a"}}""", true)]
    [InlineData("apply", """{"filter":{"who":"a"}}""", false)]
    [InlineData("apply_all", """{"filters":[{"who":"a","id":1},{"who":"b"}]}""", true)]
    [InlineData("apply_all", """{"filters":[{"who":"a","id":1},{"who":"b"}]}""", false)]
    public async Task Tool_loop_does_not_run_a_tool_with_an_incomplete_record_in_either_error_mode(string name, string json, bool fail)
    {
        var tools = new RequiredFieldsTools();
        using var client = new OneCallClient(new FunctionCallContent("c1", name, Arguments(json)));
        using var loop = new ToolLoopChatClient(client, new ToolLoopSettings("chat", MaxRounds: 4, MaxCalls: null, Strict: fail), null, null);
        var options = new ChatOptions { Tools = [Tool(tools, name)] };

        if (fail)
        {
            var error = await Assert.ThrowsAsync<ToolCallException>(() => loop.GetResponseAsync("x", options, Ct));
            Assert.Equal(ToolCallFailure.InvalidArguments, error.Reason);
            Assert.Null(client.Result);
        }
        else
        {
            await loop.GetResponseAsync("x", options, Ct);
            Assert.IsAssignableFrom<ArgumentException>(client.Result?.Exception);
        }

        Assert.Equal(0, tools.Calls);
    }

    /// <summary>A stub that asks for one given call and then ends the turn; it keeps the tool result it received.</summary>
    private sealed class OneCallClient(FunctionCallContent call) : IChatClient
    {
        private bool _called;

        public FunctionResultContent? Result { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Result = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().LastOrDefault();
            var response = new ChatMessage(ChatRole.Assistant, _called ? [new TextContent("end")] : [call]);
            _called = true;
            return Task.FromResult(new ChatResponse(response));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>The size limit of the preflight applies to values that Ziarno reads itself; a large document in a record is not refused.</summary>
    [Fact]
    public void Large_document_passes_the_check()
    {
        var function = Tool(new RequiredFieldsTools(), "save_form");

        Assert.NotEqual(false, function.PreflightArguments(Arguments("{\"form\":{\"name\":\"" + new string('x', 400_000) + "\"}}")));
    }

    [Fact]
    public void Struct_schema_requires_a_field_whose_default_System_Text_Json_does_not_know()
    {
        Assert.Equal(0, JsonSerializer.Deserialize("""{"key":"a"}""", RequiredFieldsJson.Default.PageSettings).Limit);

        var settings = Tool(new RequiredFieldsTools(), "set_page").JsonSchema.GetProperty("properties").GetProperty("settings");
        Assert.Equal("""["key","limit"]""", settings.GetProperty("required").GetRawText());
        Assert.False(settings.GetProperty("properties").GetProperty("limit").TryGetProperty("default", out _));
        Assert.Equal("0", settings.GetProperty("properties").GetProperty("page").GetProperty("default").GetRawText());
    }

    /// <summary><c>[AllowNull]</c> on a type parameter says nothing about a value type: a number left out would become zero.</summary>
    [Theory]
    [InlineData("save_number", "{}", false)]
    [InlineData("save_number", """{"value":5}""", true)]
    [InlineData("save_text", "{}", true)]
    [InlineData("save_text", """{"value":null}""", true)]
    public void AllowNull_on_a_type_parameter_accepts_only_a_missing_reference(string tool, string payload, bool accepted) =>
        Assert.Equal(accepted, Tool(new RequiredFieldsTools(), tool).PreflightArguments(Arguments($$"""{"payload":{{payload}}}""")) != false);

    /// <summary>The model is still asked for every field: a value left out is only not an error.</summary>
    [Fact]
    public void Schema_still_requires_a_nullable_field_without_a_default() =>
        Assert.Equal("""["item","remark","amount","reason"]""",
            Tool(new RequiredFieldsTools(), "save_note").JsonSchema.GetProperty("properties").GetProperty("note").GetProperty("required").GetRawText());

    [Fact]
    public async Task Read_only_tool_calls_its_own_method_and_not_an_overload_with_an_array()
    {
        var tool = Assert.IsAssignableFrom<AIFunction>(new Toolbox().Add(new OverloadedTools().ZiarnoTools())
            .For(new ToolContext("company", Mode: ToolWriteMode.ReadOnly)).Single());

        Assert.Contains("READ 1", (await tool.InvokeAsync(Arguments("""{"ids":[42]}"""), Ct))?.ToString(), StringComparison.Ordinal);
    }
}
