using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Providers;
using Ziarno.Tools;

namespace Ziarno.Tests;

public enum DeviceMode
{
    Off,
    On,
    Boost = 4,
}

[Flags]
public enum DeviceChannels
{
    Mail = 1,
    Phone = 2,
}

/// <summary>Names that look like numbers of other members.</summary>
public enum VatRate
{
    [JsonStringEnumMemberName("8")]
    Reduced,

    [JsonStringEnumMemberName("23")]
    Standard,
}

/// <summary>The converter of the application accepts any number on purpose.</summary>
[JsonConverter(typeof(OpenStatusConverter))]
public enum OpenStatus
{
    New,
}

public sealed class OpenStatusConverter : JsonConverter<OpenStatus>
{
    public override OpenStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => (OpenStatus)reader.GetInt32();

    public override void Write(Utf8JsonWriter writer, OpenStatus value, JsonSerializerOptions options) => writer.WriteNumberValue((int)value);
}

/// <summary>Reads a number too large for a float as the largest one, on purpose.</summary>
public sealed class CappedFloatConverter : JsonConverter<float>
{
    public override float Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => (float)Math.Min(reader.GetDouble(), float.MaxValue);

    public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
}

public sealed record DeviceSettings(
    DeviceMode Mode = DeviceMode.Off,
    float Amount = 0,
    double? Total = null,
    DeviceMode? Next = null,
    DeviceChannels Channels = DeviceChannels.Mail,
    VatRate Vat = VatRate.Reduced,
    List<DeviceMode>? Modes = null,
    HashSet<float>? Levels = null,
    Dictionary<string, DeviceMode>? ByRoom = null,
    Dictionary<DeviceMode, int>? Counts = null,
    DeviceSettings? Inner = null,
    OpenStatus Status = OpenStatus.New,
    [property: JsonConverter(typeof(CappedFloatConverter))] float Capped = 0,
    [property: JsonConverter(typeof(JsonStringEnumConverter<DeviceMode>))] DeviceMode Named = DeviceMode.Off,
    [property: JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)] double Limit = 0)
{
    public Half Share { get; init; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(DeviceSettings))]
public sealed partial class NamedDeviceJson : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(DeviceSettings))]
public sealed partial class NumericDeviceJson : JsonSerializerContext;

public static class DeviceText
{
    public static string Of(DeviceSettings s) => string.Create(CultureInfo.InvariantCulture,
        $"{s.Mode}|{s.Amount}|{s.Channels}|{s.Vat}|{(int)s.Status}|{s.Named}|{s.Limit}|{s.Capped}|{string.Join(",", s.Modes ?? [])}|{string.Join(",", s.Counts?.Keys.ToList() ?? [])}");
}

[ZiarnoToolJson(typeof(NamedDeviceJson))]
public sealed partial class NamedDeviceTools
{
    public int Calls { get; private set; }

    [ZiarnoTool("apply", Writes = true), Description("Applies the settings.")]
    public string Apply(DeviceSettings settings)
    {
        Calls++;
        return DeviceText.Of(settings);
    }
}

[ZiarnoToolJson(typeof(NumericDeviceJson))]
public sealed partial class NumericDeviceTools
{
    public int Calls { get; private set; }

    [ZiarnoTool("apply", Writes = true), Description("Applies the settings.")]
    public string Apply(DeviceSettings settings)
    {
        Calls++;
        return DeviceText.Of(settings);
    }
}

/// <summary>
/// System.Text.Json turns a number without a member into an undefined enum value and a number that is too large into infinity. Neither may reach
/// the tool method, at any depth, in tools from the generator and from <see cref="AIFunctionFactory"/>, with enums read by name and by number.
/// </summary>
public sealed class ArgumentValueRangeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (AIFunction Function, Func<int> Calls) Tool(string kind)
    {
        var executed = 0;
        switch (kind)
        {
            case "generated":
                var named = new NamedDeviceTools();
                return (named.ApplyTool(), () => named.Calls);
            case "generated-numeric":
                var numeric = new NumericDeviceTools();
                return (numeric.ApplyTool(), () => numeric.Calls);
            default:
                var options = kind == "reflection" ? null : new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
                };
                return (AIFunctionFactory.Create((DeviceSettings settings) => { executed++; return DeviceText.Of(settings); }, "apply", serializerOptions: options), () => executed);
        }
    }

    private static readonly string[] Kinds = ["generated", "generated-numeric", "reflection", "reflection-numeric"];

    internal static async Task<string> InvokeAsync(AIFunction function, string arguments)
    {
        var settings = new ToolLoopSettings("default", 5, null, Strict: false);
        using var loop = new ToolLoopChatClient(new UnusedClient(), settings, NullLoggerFactory.Instance, null);
        var options = new ChatOptions { Tools = [function] };
        var call = ZiarnoJson.CreateFunctionCall("c1", function.Name, arguments);
        var context = new FunctionInvocationContext
        {
            Function = function,
            CallContent = call,
            Arguments = new AIFunctionArguments(call.Arguments),
            Options = new ToolTurnState(settings, options.Tools).Attach(options),
        };
        try
        {
            return (await loop.InvokeToolAsync(context, Ct))?.ToString() ?? "";
        }
        catch (ArgumentException error)
        {
            return "Error: " + error.Message;   // the loop of MEAI gives the model an error result
        }
    }

    public static TheoryData<string, string> Refused()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in Kinds)
        {
            foreach (var settings in new[]
            {
                """{"mode":999}""",
                """{"mode":2}""",
                """{"mode":-1}""",
                """{"next":999}""",
                """{"named":999}""",
                """{"channels":8}""",
                """{"channels":5}""",
                """{"vat":7}""",
                """{"amount":1e40}""",
                """{"amount":-1e40}""",
                """{"amount":"1e40"}""",
                """{"total":1e400}""",
                """{"share":1e6}""",
                """{"limit":1e400}""",
                """{"modes":[1,999]}""",
                """{"levels":[1.5,1e40]}""",
                """{"byRoom":{"hall":999}}""",
                """{"counts":{"999":1}}""",
                """{"counts":{"On, Boost":1}}""",
                """{"named":"999"}""",
                """{"inner":{"inner":{"mode":999}}}""",
                """{"inner":{"amount":1e40}}""",
            })
            {
                data.Add(kind, settings);
            }
        }

        foreach (var kind in new[] { "generated", "reflection" })
        {
            data.Add(kind, """{"mode":"999"}""");
            data.Add(kind, """{"mode":"On, Boost"}""");
            data.Add(kind, """{"vat":"7"}""");
        }

        data.Add("reflection", """{"status":999}""");

        return data;
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Undefined_enum_value_and_infinity_do_not_reach_the_tool_at_any_depth(string kind, string settings)
    {
        var (function, calls) = Tool(kind);
        var arguments = $$"""{"settings":{{settings}}}""";

        var result = await InvokeAsync(function, arguments);

        Assert.Equal(0, calls());
        Assert.StartsWith("Error: ", result, StringComparison.Ordinal);
        Assert.DoesNotContain("999", result, StringComparison.Ordinal);
        Assert.False(ToolArguments.IsValid(function, ZiarnoJson.CreateFunctionCall("c1", "apply", arguments)));

        // The whole object sent as JSON text.
        Assert.StartsWith("Error: ", await InvokeAsync(function, $$"""{"settings":{{JsonSerializer.Serialize(settings)}}}"""), StringComparison.Ordinal);
        Assert.Equal(0, calls());
    }

    public static TheoryData<string, string, string> Accepted()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var kind in Kinds)
        {
            data.Add(kind, """{"mode":4,"amount":3e38}""", "Boost|3E+38|Mail|Reduced|0|Off|0|0||");
            data.Add(kind, """{"channels":3}""", "Off|0|Mail, Phone|Reduced|0|Off|0|0||");
            data.Add(kind, """{"channels":0}""", "Off|0|0|Reduced|0|Off|0|0||");
            data.Add(kind, """{"capped":1e40}""", "Off|0|Mail|Reduced|0|Off|0|3.4028235E+38||");
            data.Add(kind, """{"named":"boost"}""", "Off|0|Mail|Reduced|0|Boost|0|0||");
            data.Add(kind, """{"named":1}""", "Off|0|Mail|Reduced|0|On|0|0||");
            data.Add(kind, """{"limit":"Infinity"}""", "Off|0|Mail|Reduced|0|Off|Infinity|0||");   // allowed by an attribute of the application
            data.Add(kind, """{"modes":[0,1],"next":null}""", "Off|0|Mail|Reduced|0|Off|0|0|Off,On|");
        }

        // The converter of the application decides. The default options of AIFunctionFactory have their own enum converter, which wins over the attribute.
        foreach (var kind in Kinds.Where(k => k != "reflection"))
        {
            data.Add(kind, """{"status":999}""", "Off|0|Mail|Reduced|999|Off|0|0||");
        }

        foreach (var kind in new[] { "generated", "reflection" })
        {
            data.Add(kind, """{"mode":"boost","channels":"Mail, Phone"}""", "Boost|0|Mail, Phone|Reduced|0|Off|0|0||");
            data.Add(kind, """{"vat":"23"}""", "Off|0|Mail|Standard|0|Off|0|0||");
            data.Add(kind, """{"counts":{"On":2}}""", "Off|0|Mail|Reduced|0|Off|0|0||On");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Accepted))]
    public async Task Values_that_the_serializer_or_a_converter_accepts_on_purpose_reach_the_tool(string kind, string settings, string expected)
    {
        var (function, calls) = Tool(kind);
        var arguments = $$"""{"settings":{{settings}}}""";

        Assert.True(ToolArguments.IsValid(function, ZiarnoJson.CreateFunctionCall("c1", "apply", arguments)));
        Assert.Equal(expected, await InvokeAsync(function, arguments));
        Assert.Equal(1, calls());
    }

    [Theory]
    [InlineData("""{"settings":{"modes":[1,999]}}""", "settings.modes[1]", "Off (0), On (1), Boost (4)")]
    [InlineData("""{"settings":{"inner":{"amount":1e40}}}""", "settings.inner.amount", "float")]
    public async Task Error_of_a_generated_tool_names_the_place_and_what_is_allowed(string arguments, string path, string allowed)
    {
        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            new NamedDeviceTools().ApplyTool().InvokeAsync(GeneratedArgumentPreflightTests.Arguments(arguments), Ct).AsTask());

        Assert.Contains(path, error.Message, StringComparison.Ordinal);
        Assert.Contains(allowed, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"level":1e40}""", true)]
    [InlineData("""{"level":"1e40"}""", true)]
    [InlineData("""{"levels":[1,1e400]}""", true)]
    [InlineData("""{"modes":[999]}""", true)]
    [InlineData("""{"renamed":999}""", true)]
    [InlineData("""{"level":1.5,"levels":[1,2],"modes":["On",4],"renamed":"On"}""", false)]
    public async Task Parameters_of_a_reflection_tool_are_checked_the_same_way(string arguments, bool refused)
    {
        var executed = 0;
        var function = AIFunctionFactory.Create(
            (float level = 0, double[]? levels = null, DeviceMode[]? modes = null, [AIParameterName("renamed")] DeviceMode mode = DeviceMode.Off) => { executed++; return "executed"; }, "apply");

        var result = await InvokeAsync(function, arguments);

        Assert.Equal(refused ? 0 : 1, executed);
        Assert.Equal(refused, result.StartsWith("Error: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Derived_type_of_a_reflection_tool_is_checked()
    {
        var executed = 0;
        var function = AIFunctionFactory.Create((DeviceCommand command) => { executed++; return "executed"; }, "apply");

        Assert.StartsWith("Error: ", await InvokeAsync(function, """{"command":{"$type":"switch","mode":999}}"""), StringComparison.Ordinal);
        Assert.Equal(0, executed);
        Assert.Equal("executed", await InvokeAsync(function, """{"command":{"$type":"switch","mode":"On"}}"""));
    }

    [JsonPolymorphic]
    [JsonDerivedType(typeof(SwitchCommand), "switch")]
    public abstract record DeviceCommand;

    public sealed record SwitchCommand(DeviceMode Mode) : DeviceCommand;

#if NET11_0_OR_GREATER
    [Theory]
    [InlineData("""{"reading":{"value":999}}""", true)]
    [InlineData("""{"reading":{"value":"999"}}""", true)]
    [InlineData("""{"reading":{"value":[1,1e40]}}""", true)]
    [InlineData("""{"reading":{"value":1}}""", false)]
    [InlineData("""{"reading":{"value":"on"}}""", false)]
    [InlineData("""{"reading":{"value":[1,2]}}""", false)]
    [InlineData("""{"reading":{"value":1,"other":999}}""", false)]   // a number is the int case, not the enum
    [InlineData("""{"reading":{"value":1,"other":"999"}}""", true)]
    public async Task Simple_case_of_a_union_is_checked(string arguments, bool refused)
    {
        var function = ReadingTools.SaveTool();
        var call = GeneratedArgumentPreflightTests.Arguments(arguments);

        Assert.Equal(refused, function.PreflightArguments(call) == false);
        if (refused)
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => function.InvokeAsync(call, Ct).AsTask());
        }
        else
        {
            Assert.Equal("saved", (await function.InvokeAsync(call, Ct))?.ToString());
        }
    }
#endif

    private sealed class UnusedClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

#if NET11_0_OR_GREATER
public union ReadingValue(DeviceMode, IReadOnlyList<float>);

#pragma warning disable SYSLIB1227   // Ziarno reads the union with its own classifier
public union CountOrMode(int, DeviceMode);

public sealed record Reading(ReadingValue Value, CountOrMode? Other = null);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(Reading))]
public sealed partial class ReadingJson : JsonSerializerContext;

[ZiarnoToolJson(typeof(ReadingJson))]
public static partial class ReadingTools
{
    [ZiarnoTool("save", Writes = true), Description("Saves a reading.")]
    public static string Save(Reading reading) => "saved";
}
#endif
