using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Ziarno.Google;
using Ziarno.Providers;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>Members that System.Text.Json reads although they are no property with a public getter.</summary>
public sealed class IncludedReadings
{
    private DeviceMode _written;

    [JsonInclude]
    public DeviceMode Mode;

    [JsonInclude, JsonPropertyName("power")]
    public float Level;

    /// <summary>Not read without the <c>IncludeFields</c> option.</summary>
    public DeviceMode Skipped;

    [JsonInclude]
    public DeviceMode Fixed { get; internal set; }

    [JsonInclude]
    internal DeviceMode Hidden { get; set; }

    public DeviceMode Written
    {
        internal get => _written;
        set => _written = value;
    }

    public string Text() => FormattableString.Invariant($"{Mode}|{Level}|{Skipped}|{Fixed}|{Hidden}|{Written}");
}

/// <summary>A field set by the constructor is required like its parameter.</summary>
[method: JsonConstructor]
public sealed class IncludedField(DeviceMode mode)
{
    [JsonInclude]
    public readonly DeviceMode Mode = mode;
}

/// <summary>Read with the <c>IncludeFields</c> option.</summary>
public sealed class FieldReadings
{
    public DeviceMode Mode;

    public readonly DeviceMode Skipped;

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public readonly List<DeviceMode> Modes = [];

    [JsonIgnore]
    public DeviceMode Ignored;

    public (int Door, DeviceMode Mode) Pair;

    internal DeviceMode Internal { get; set; }

    public string Text() => $"{Mode}|{Skipped}|{string.Join(",", Modes)}|{Ignored}|{Internal}|{Pair.Mode}";
}

[JsonDerivedType(typeof(IncludedSwitch), "switch")]
public abstract class IncludedCommand;

public sealed class IncludedSwitch : IncludedCommand
{
    [JsonInclude]
    public DeviceMode Mode;
}

/// <summary>Members that a derived type hides or overrides; the serializer still fills those that keep a JSON name of their own.</summary>
[JsonDerivedType(typeof(RelabelledChange), "change")]
public abstract class RelabelledCommand
{
    [JsonInclude, JsonPropertyName("baseMode")]
    public DeviceMode Mode;

    /// <summary>Hidden under the same name, so it is not read.</summary>
    public DeviceMode Level { get; set; }

    /// <summary>The member that hides it is ignored.</summary>
    public DeviceMode Kept { get; set; }

    /// <summary>The override is ignored, so it is not read.</summary>
    public virtual DeviceMode Dropped { get; set; }

    [JsonPropertyName("baseSpeed")]
    public virtual DeviceMode Speed { get; set; }

    public string BaseText() => $"{Mode}|{Level}|{Kept}|{Dropped}|{Speed}";
}

public sealed class RelabelledChange : RelabelledCommand
{
    [JsonPropertyName("label")]
    public new string Mode { get; set; } = "";

    public new string Level { get; set; } = "";

    [JsonIgnore]
    public new string Kept { get; set; } = "";

    [JsonIgnore]
    public override DeviceMode Dropped { get; set; }

    public override DeviceMode Speed { get; set; }
}

public class ReplacedMode
{
    [JsonPropertyName("baseMode")]
    public DeviceMode Mode { get; set; }
}

public class BuiltMode(DeviceMode mode)
{
    [JsonPropertyName("baseMode")]
    public DeviceMode Mode { get; } = mode;
}

/// <summary>Here the parameter sets the hidden member, and the one that hides it is optional.</summary>
public sealed class BuiltChange(DeviceMode mode) : BuiltMode(mode)
{
    public new string Mode { get; set; } = "-";

    public string Text() => $"{Mode}|{base.Mode}";
}

/// <summary>For the serializer a tuple with named fields is the same type as one without the names.</summary>
public sealed class PlacedLamp((int, int) position)
{
    public (int X, int Y) Position { get; } = position;

    public string Text() => $"{Position.X}|{Position.Y}";
}

/// <summary>The parameter of the constructor has the name of both members and the type of one.</summary>
public sealed class ConstructedChange(string mode) : ReplacedMode
{
    public new string Mode { get; } = mode;

    public string Text() => $"{Mode}|{base.Mode}";
}

/// <summary>Derived types at every place of a schema.</summary>
public sealed record OrderBatch(DeviceOrder First, DeviceOrder? Second, List<DeviceOrder> Rest, Dictionary<string, DevicePlan> ByRoom);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(IncludedReadings))]
[JsonSerializable(typeof(IncludedField))]
[JsonSerializable(typeof(IncludedCommand))]
[JsonSerializable(typeof(DeviceOrder))]
[JsonSerializable(typeof(DevicePlan))]
[JsonSerializable(typeof(OrderBatch))]
[JsonSerializable(typeof(RelabelledCommand))]
[JsonSerializable(typeof(ConstructedChange))]
[JsonSerializable(typeof(BuiltChange))]
[JsonSerializable(typeof(string))]
public sealed partial class ContractJson : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, IncludeFields = true)]
[JsonSerializable(typeof(FieldReadings))]
[JsonSerializable(typeof(PlacedLamp))]
[JsonSerializable(typeof(string))]
public sealed partial class FieldJson : JsonSerializerContext;

[ZiarnoToolJson(typeof(ContractJson))]
public static partial class ContractTools
{
    [ZiarnoTool("included", Writes = true), Description("Saves readings.")]
    public static string Included(IncludedReadings value) => value.Text();

    [ZiarnoTool("constructed", Writes = true), Description("Saves a mode.")]
    public static string Constructed(IncludedField value) => $"{value.Mode}";

    [ZiarnoTool("command", Writes = true), Description("Runs a command.")]
    public static string Command(IncludedCommand value) => $"{((IncludedSwitch)value).Mode}";

    [ZiarnoTool("relabelled", Writes = true), Description("Runs a command.")]
    public static string Relabelled(RelabelledCommand value) => value.BaseText() + "|" + ((RelabelledChange)value).Mode;

    [ZiarnoTool("replaced", Writes = true), Description("Saves modes.")]
    public static string Replaced(ConstructedChange value) => value.Text();

    [ZiarnoTool("built", Writes = true), Description("Saves modes.")]
    public static string Built(BuiltChange value) => value.Text();

    [ZiarnoTool("fields", Writes = true, JsonContext = typeof(FieldJson)), Description("Saves readings.")]
    public static string Fields(FieldReadings value) => value.Text();

    [ZiarnoTool("placed", Writes = true, JsonContext = typeof(FieldJson)), Description("Moves a lamp.")]
    public static string Placed(PlacedLamp value) => value.Text();

    [ZiarnoTool("order", Writes = true), Description("Runs an order.")]
    public static string Order([Description("What to do.")] DeviceOrder value, DeviceOrder? next = null) => $"{value} {next}";

    [ZiarnoTool("plan", Writes = true), Description("Runs a plan.")]
    public static string Plan(DevicePlan value) => $"{value}";

    [ZiarnoTool("orders", Writes = true), Description("Runs orders.")]
    public static string Orders(IReadOnlyList<DeviceOrder> value) => $"{value.Count}";

    [ZiarnoTool("batch", Writes = true), Description("Runs a batch.")]
    public static string Batch(OrderBatch value) => $"{value.Rest.Count}";
}

#if NET11_0_OR_GREATER
[JsonNamingPolicy(JsonKnownNamingPolicy.SnakeCaseLower)]
public sealed class RenamedReadings
{
    public DeviceMode FirstMode { get; set; }

    [JsonNamingPolicy(JsonKnownNamingPolicy.KebabCaseUpper)]
    public DeviceMode SecondMode { get; set; }
}

#pragma warning disable SYSLIB1227   // Ziarno reads the union with its own classifier
public union OrderOrText(DeviceOrder, string);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(RenamedReadings))]
[JsonSerializable(typeof(OrderOrText))]
public sealed partial class NewContractJson : JsonSerializerContext;

[ZiarnoToolJson(typeof(NewContractJson))]
public static partial class NewContractTools
{
    [ZiarnoTool("renamed", Writes = true), Description("Saves readings.")]
    public static string Renamed(RenamedReadings value) => $"{value.FirstMode}|{value.SecondMode}";

    [ZiarnoTool("choice", Writes = true), Description("Runs an order.")]
    public static string Choice(OrderOrText value) => value switch { DeviceOrder order => $"{order}", string text => text };
}
#endif

/// <summary>The generated schema and checks follow the contract that System.Text.Json has at run time: its members and its derived types.</summary>
public sealed class IncludedAndDerivedContractTests
{
    private static AIFunction Tool(string name) => (AIFunction)ContractTools.ZiarnoTools().Single(t => t.Name == name);

    private static AIFunction Reflection(string name) => name switch
    {
        "included" => AIFunctionFactory.Create(ContractTools.Included, name, serializerOptions: ContractJson.Default.Options),
        "constructed" => AIFunctionFactory.Create(ContractTools.Constructed, name, serializerOptions: ContractJson.Default.Options),
        "command" => AIFunctionFactory.Create(ContractTools.Command, name, serializerOptions: ContractJson.Default.Options),
        "relabelled" => AIFunctionFactory.Create(ContractTools.Relabelled, name, serializerOptions: ContractJson.Default.Options),
        "replaced" => AIFunctionFactory.Create(ContractTools.Replaced, name, serializerOptions: ContractJson.Default.Options),
        "built" => AIFunctionFactory.Create(ContractTools.Built, name, serializerOptions: ContractJson.Default.Options),
        _ => AIFunctionFactory.Create(ContractTools.Fields, name, serializerOptions: FieldJson.Default.Options),
    };

    /// <summary>The tool, its argument and what it returns; null = refused before the call.</summary>
    public static TheoryData<bool, string, string, string?> Values()
    {
        var data = new TheoryData<bool, string, string, string?>();
        foreach (var generated in new[] { true, false })
        {
            data.Add(generated, "included", """{"mode":1,"power":1.5,"skipped":999,"fixed":1,"hidden":4,"written":1}""", "On|1.5|Off|On|Boost|On");
            data.Add(generated, "included", """{"mode":999}""", null);
            data.Add(generated, "included", """{"power":1e40}""", null);
            data.Add(generated, "included", """{"fixed":999}""", null);
            data.Add(generated, "included", """{"hidden":999}""", null);
            data.Add(generated, "included", """{"written":999}""", null);
            data.Add(generated, "constructed", """{"mode":1}""", "On");
            data.Add(generated, "constructed", """{"mode":999}""", null);
            data.Add(generated, "command", """{"$type":"switch","mode":1}""", "On");
            data.Add(generated, "command", """{"$type":"switch","mode":999}""", null);
            data.Add(generated, "fields", """{"mode":1,"skipped":999,"modes":[1,4],"ignored":999,"internal":999,"pair":{"item1":1,"item2":1}}""", "On|Off|On,Boost|Off|Off|On");
            data.Add(generated, "fields", """{"pair":{"item1":1,"item2":999}}""", null);
            data.Add(generated, "fields", """{"mode":999}""", null);
            data.Add(generated, "fields", """{"modes":[999]}""", null);
        }

        foreach (var generated in new[] { true, false })
        {
            data.Add(generated, "relabelled", """{"$type":"change","label":"test","baseMode":1,"level":"high","kept":1,"dropped":999,"baseSpeed":1,"speed":4}""", "On|Off|On|Off|Boost|test");
            data.Add(generated, "relabelled", """{"$type":"change","label":"test","baseMode":999}""", null);
            data.Add(generated, "relabelled", """{"$type":"change","kept":999}""", null);
            data.Add(generated, "relabelled", """{"$type":"change","baseSpeed":999}""", null);
            data.Add(generated, "relabelled", """{"$type":"change","speed":999}""", null);
            data.Add(generated, "replaced", """{"mode":"slow","baseMode":4}""", "slow|Boost");
            data.Add(generated, "replaced", """{"mode":"slow"}""", "slow|Off");
            data.Add(generated, "replaced", """{"mode":"slow","baseMode":999}""", null);
            data.Add(generated, "built", """{"mode":"slow","baseMode":4}""", "slow|Boost");
            data.Add(generated, "built", """{"baseMode":4}""", "-|Boost");
            data.Add(generated, "built", """{"baseMode":999}""", null);
        }

        data.Add(true, "constructed", "{}", null);
        data.Add(true, "built", """{"mode":"slow"}""", null);
        data.Add(true, "placed", """{"position":{"item1":1,"item2":2}}""", "1|2");
        data.Add(true, "placed", "{}", null);
        data.Add(true, "orders", """[{"kind":2,"level":1}]""", "1");
        data.Add(true, "orders", "[false]", null);
        data.Add(true, "orders", """["{\"kind\":2,\"level\":1}"]""", "1");   // JSON text of an object, as for an argument
        data.Add(true, "batch", """{"first":{"kind":2,"level":1},"second":null,"rest":[{"kind":2,"level":1}],"byRoom":{}}""", "1");
        data.Add(true, "batch", """{"first":"{}","second":null,"rest":[],"byRoom":{}}""", null);
        data.Add(true, "batch", """{"first":{"kind":2,"level":1},"second":null,"rest":[],"byRoom":{"hall":false}}""", null);
        return data;
    }

    [Theory]
    [MemberData(nameof(Values))]
    public async Task Every_member_that_the_serializer_fills_is_checked_before_the_call(bool generated, string tool, string value, string? expected)
    {
        var function = generated ? Tool(tool) : Reflection(tool);
        var arguments = $$"""{"value":{{value}}}""";

        var result = await ArgumentValueRangeTests.InvokeAsync(function, arguments);

        Assert.Equal(expected is not null, ToolArguments.IsValid(function, ZiarnoJson.CreateFunctionCall("c1", tool, arguments)));
        if (expected is null)
        {
            Assert.StartsWith("Error: ", result, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(expected, result);
        }
    }

    [Theory]
    [InlineData("included")]
    [InlineData("constructed")]
    [InlineData("command")]
    [InlineData("relabelled")]
    [InlineData("replaced")]
    [InlineData("built")]
    [InlineData("fields")]
    [InlineData("placed")]
    [InlineData("order")]
    [InlineData("plan")]
    [InlineData("orders")]
    [InlineData("batch")]
    public void Generated_schema_describes_the_same_contract_as_the_exporter_of_the_serializer(string tool)
    {
        JsonSerializerOptions options = tool is "fields" or "placed" ? FieldJson.Default.Options : ContractJson.Default.Options;
        var type = typeof(ContractTools).GetMethods().Single(m => m.Name.Equals(tool, StringComparison.OrdinalIgnoreCase)).GetParameters()[0].ParameterType;
        var generated = JsonNode.Parse(Tool(tool).JsonSchema.GetProperty("properties").GetProperty("value").GetRawText())!;

        // The exporter knows a list only when the context has it.
        var exported = type == typeof(IReadOnlyList<DeviceOrder>)
            ? new JsonObject { ["type"] = "array", ["items"] = options.GetJsonSchemaAsNode(typeof(DeviceOrder), Exporter) }
            : options.GetJsonSchemaAsNode(type, Exporter);

        var (expected, actual) = (Contract(exported), Contract(generated));
        actual = actual.Replace("item1!", "item1", StringComparison.Ordinal).Replace("item2!", "item2", StringComparison.Ordinal);   // the generator requires every value of a struct
        Assert.True(expected == actual, $"{expected} <> {actual}");
    }

    private static readonly JsonSchemaExporterOptions Exporter = new() { TreatNullObliviousAsNonNullable = true };

    /// <summary>Fields, required ones with "!", the constants of discriminators and the alternatives of a schema; nothing else.</summary>
    private static string Contract(JsonNode node, JsonNode? sharedRequired = null)
    {
        if (node is not JsonObject schema)
        {
            return "any";
        }

        if (schema["anyOf"] is JsonArray alternatives)
        {
            return "(" + string.Join(" | ", alternatives.Where(a => a!["type"]?.ToJsonString() != "\"null\"").Select(a => Contract(a!, schema["required"]))) + ")";   // the exporter writes a discriminator required everywhere once
        }

        if (schema["properties"] is JsonObject properties)
        {
            var required = new[] { schema["required"], sharedRequired }.OfType<JsonArray>().SelectMany(names => names).Select(r => r!.GetValue<string>()).ToList();
            return "{" + string.Join(", ", properties.Select(p => p.Key + (required.Contains(p.Key) ? "!" : "")
                + ((p.Value!["const"] ?? (p.Value["enum"] as JsonArray)?[0]) is { } only ? "=" + only.ToJsonString() : ":" + Contract(p.Value))).Order(StringComparer.Ordinal)) + "}";
        }

        return (schema["items"] ?? schema["additionalProperties"]) is { } nested ? "[" + Contract(nested) + "]" : "value";
    }

    [Fact]
    public void Derived_types_are_alternatives_with_their_discriminator_first()
    {
        var properties = Tool("order").JsonSchema.GetProperty("properties");

        Assert.Equal("""{"description":"What to do.","anyOf":[{"type":"object","properties":{"kind":{"type":"string","enum":["switch"]},"mode":{"type":"integer"},"note":{"type":"string","default":""}},"required":["kind","mode"]},{"type":"object","properties":{"kind":{"type":"integer","enum":[2]},"level":{"type":"number"}},"required":["kind","level"]}]}""",
            properties.GetProperty("value").GetRawText());
        Assert.Equal("null", properties.GetProperty("next").GetProperty("anyOf")[2].GetProperty("type").GetString());
    }

    /// <summary>Every alternative is a whole closed object: Claude refuses <c>anyOf</c> next to <c>type</c> or <c>properties</c>, and OpenAI wants every object closed.</summary>
    [Theory]
    [InlineData("order", "value")]
    [InlineData("order", "next")]
    [InlineData("plan", "value")]
    [InlineData("command", "value")]
    public void Alternatives_stay_strict_for_OpenAI_and_Claude(string tool, string argument)
    {
        var schema = Tool(tool).JsonSchema;
        foreach (var requireAll in new[] { true, false })
        {
            var strict = StrictSchema.TryCreate(schema, requireAll, removeKeywords: null, allowRecursion: requireAll);

            var value = Assert.IsType<JsonObject>(strict?["properties"]?[argument]);
            Assert.Empty(value.Select(p => p.Key).Except(["anyOf", "description"]));
            Assert.All(value["anyOf"]!.AsArray().Where(a => a!["type"]!.GetValue<string>() != "null"), alternative =>
            {
                Assert.Equal("object", alternative!["type"]!.GetValue<string>());
                Assert.False(alternative["additionalProperties"]!.GetValue<bool>());
            });
        }
    }

    /// <summary>The counting endpoint of Gemini takes OpenAPI schemas, where <c>enum</c> holds only texts; the model itself gets JSON Schema.</summary>
    [Fact]
    public void Number_as_a_discriminator_is_not_sent_as_an_OpenAPI_schema()
    {
        Assert.False(GeminiTokenCountProvider.FitsOpenApiSchema(JsonNode.Parse("""{"type":"object","properties":{"kind":{"type":"integer","enum":[2]}}}""")));
        Assert.True(GeminiTokenCountProvider.FitsOpenApiSchema(JsonNode.Parse("""{"type":"object","properties":{"kind":{"type":"string","enum":["switch"]}}}""")));
    }

    [Theory]
    [InlineData("enum", """{"type":"integer","enum":[2]}""", false)]
    [InlineData("required", """{"$ref":"#/$defs/x"}""", false)]
    [InlineData("default", """{"oneOf":[{"type":"string"}]}""", false)]
    [InlineData("type", """{"type":["string","null"]}""", false)]
    [InlineData("not", """{"type":"string"}""", true)]
    [InlineData("properties", """{"type":"object","properties":{"enum":{"type":"string","enum":["a"]}}}""", true)]
    [InlineData("properties", """{"type":"object","properties":{"enum":{"type":"integer","enum":[1]}}}""", false)]
    public void Field_called_like_a_keyword_is_checked_as_a_field_of_the_OpenAPI_schema(string name, string field, bool fits) =>
        Assert.Equal(fits, GeminiTokenCountProvider.FitsOpenApiSchema(JsonNode.Parse($$"""{"type":"object","properties":{ "{{name}}":{{field}} } }""")));

#if NET11_0_OR_GREATER
    [Fact]
    public async Task Naming_policy_of_a_type_and_of_a_member_gives_the_names_of_the_serializer()
    {
        var function = NewContractTools.RenamedTool();

        Assert.Equal(Contract(NewContractJson.Default.Options.GetJsonSchemaAsNode(typeof(RenamedReadings), Exporter)),
            Contract(JsonNode.Parse(function.JsonSchema.GetProperty("properties").GetProperty("value").GetRawText())!));
        Assert.Equal("On|Boost", await ArgumentValueRangeTests.InvokeAsync(function, """{"value":{"first_mode":1,"SECOND-MODE":4}}"""));
        Assert.StartsWith("Error: ", await ArgumentValueRangeTests.InvokeAsync(function, """{"value":{"first_mode":999}}"""), StringComparison.Ordinal);
        Assert.StartsWith("Error: ", await ArgumentValueRangeTests.InvokeAsync(function, """{"value":{"SECOND-MODE":999}}"""), StringComparison.Ordinal);
    }

    /// <summary>A union case with derived types has both constants in each alternative, its own first, because the serializer reads it only there.</summary>
    [Fact]
    public async Task Union_case_with_derived_types_has_both_discriminators()
    {
        var function = NewContractTools.ChoiceTool();
        var alternatives = function.JsonSchema.GetProperty("properties").GetProperty("value").GetProperty("anyOf")[0].GetProperty("anyOf");

        Assert.Equal("""{"type":"object","properties":{"kind":{"type":"integer","enum":[2]},"level":{"type":"number"},"case":{"type":"string","enum":["DeviceOrder"]}},"required":["kind","level","case"]}""",
            alternatives[1].GetRawText());
        Assert.NotNull(StrictSchema.TryCreate(function.JsonSchema, requireAll: true));
        Assert.Equal(new DimOrder(1).ToString(), await ArgumentValueRangeTests.InvokeAsync(function, """{"value":{"kind":2,"level":1,"case":"DeviceOrder"}}"""));
        Assert.StartsWith("Error: ", await ArgumentValueRangeTests.InvokeAsync(function, """{"value":{"kind":"switch","mode":999,"case":"DeviceOrder"}}"""), StringComparison.Ordinal);
    }
#endif

    /// <summary>The text for the model may name a dictionary key of its call; an exception for the application may not.</summary>
    [Theory]
    [InlineData("""{"settings":{"byRoom":{"PRIVATE ARGUMENT":999}}}""")]
    [InlineData("""{"settings":{"byRoom":{"PRIVATE ARGUMENT":{}}}}""")]
    [InlineData("""{"settings":{"counts":{"PRIVATE ARGUMENT":1}}}""")]
    public async Task Exception_about_the_arguments_of_a_reflection_tool_does_not_contain_a_dictionary_key(string arguments)
    {
        var function = AIFunctionFactory.Create((DeviceSettings settings) => "saved", "apply", serializerOptions: NumericDeviceJson.Default.Options);
        var client = new OneCallClient(ZiarnoJson.CreateFunctionCall("c1", "apply", arguments));
        using var loop = new ToolLoopChatClient(client, new ToolLoopSettings("default", 5, null, Strict: true), null, null);

        var error = await Assert.ThrowsAsync<ToolCallException>(() => loop.GetResponseAsync("Set it.", new ChatOptions { Tools = [function] }, TestContext.Current.CancellationToken));

        Assert.DoesNotContain("PRIVATE", error.ToString(), StringComparison.Ordinal);
    }

    private sealed class OneCallClient(FunctionCallContent call) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])) { FinishReason = ChatFinishReason.ToolCalls });

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
