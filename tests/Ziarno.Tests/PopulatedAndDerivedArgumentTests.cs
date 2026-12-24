using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Ziarno.Providers;
using Ziarno.Tools;

namespace Ziarno.Tests;

public sealed class ReadingLimits
{
    public double Max { get; set; }
}

public sealed class CollectedReadings
{
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public List<float> Amounts { get; } = [];

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, DeviceMode> ByRoom { get; } = [];

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public ReadingLimits? Limits { get; } = new();

    /// <summary>System.Text.Json skips it.</summary>
    public List<DeviceMode> Skipped { get; } = [];
}

[JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
public sealed class CollectedModes
{
    public List<DeviceMode> Modes { get; } = [];

    /// <summary>It cannot grow, so System.Text.Json skips it.</summary>
    public IReadOnlyList<DeviceMode> Skipped { get; } = [];
}

public sealed class ContextModes
{
    public List<DeviceMode> Modes { get; } = [];

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Replace)]
    public List<DeviceMode> Skipped { get; } = [];
}

/// <summary>The setting of the context does not apply to a type created by a constructor with parameters.</summary>
public sealed class ConstructedModes(int id)
{
    public int Id { get; } = id;

    public List<DeviceMode> Skipped { get; } = [];
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(SwitchOrder), "switch")]
[JsonDerivedType(typeof(DimOrder), 2)]
public abstract record DeviceOrder;

public sealed record SwitchOrder(DeviceMode Mode, string Note = "") : DeviceOrder;

public sealed record DimOrder(float Level) : DeviceOrder;

[JsonPolymorphic(IgnoreUnrecognizedTypeDiscriminators = true)]
[JsonDerivedType(typeof(TimedPlan), "timed")]
public record DevicePlan(DeviceMode Mode);

public sealed record TimedPlan(DeviceMode Mode, DeviceMode Later) : DevicePlan(Mode);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CollectedReadings))]
[JsonSerializable(typeof(CollectedModes))]
[JsonSerializable(typeof(DeviceOrder))]
[JsonSerializable(typeof(DevicePlan))]
public sealed partial class CollectedJson : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate)]
[JsonSerializable(typeof(ContextModes))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(ConstructedModes))]
public sealed partial class PopulatingJson : JsonSerializerContext;

[ZiarnoToolJson(typeof(CollectedJson))]
public static partial class CollectedTools
{
    [ZiarnoTool("readings", Writes = true), Description("Saves readings.")]
    public static string Readings(CollectedReadings value) =>
        $"saved {string.Join(",", value.Amounts.Select(a => a.ToString(CultureInfo.InvariantCulture)))}|{string.Join(",", value.ByRoom.Values)}|{value.Limits!.Max}|{value.Skipped.Count}";

    [ZiarnoTool("modes", Writes = true), Description("Saves modes.")]
    public static string Modes(CollectedModes value) => $"saved {string.Join(",", value.Modes)}|{value.Skipped.Count}";

    [ZiarnoTool("context", Writes = true, JsonContext = typeof(PopulatingJson)), Description("Saves modes.")]
    public static string Context(ContextModes value) => $"saved {string.Join(",", value.Modes)}|{value.Skipped.Count}";

    [ZiarnoTool("constructed", Writes = true, JsonContext = typeof(PopulatingJson)), Description("Saves modes.")]
    public static string Constructed(ConstructedModes value) => $"saved {value.Id}|{value.Skipped.Count}";

    [ZiarnoTool("order", Writes = true), Description("Runs an order.")]
    public static string Order(DeviceOrder value) => $"saved {value.GetType().Name}";

    [ZiarnoTool("plan", Writes = true), Description("Runs a plan.")]
    public static string Plan(DevicePlan value) => $"saved {value.GetType().Name}";
}

/// <summary>
/// Values that System.Text.Json puts into an object without a setter or a declared field: collections that it fills in place and derived types
/// selected by a discriminator. The rules of <see cref="ArgumentValueRangeTests"/> apply to them too.
/// </summary>
public sealed class PopulatedAndDerivedArgumentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AIFunction Tool(string name, bool generated)
    {
        var collected = CollectedJson.Default.Options;
        var populating = PopulatingJson.Default.Options;
        return (name, generated) switch
        {
            (_, true) => (AIFunction)CollectedTools.ZiarnoTools().Single(t => t.Name == name),
            ("readings", _) => AIFunctionFactory.Create(CollectedTools.Readings, name, serializerOptions: collected),
            ("modes", _) => AIFunctionFactory.Create(CollectedTools.Modes, name, serializerOptions: collected),
            ("context", _) => AIFunctionFactory.Create(CollectedTools.Context, name, serializerOptions: populating),
            ("constructed", _) => AIFunctionFactory.Create(CollectedTools.Constructed, name, serializerOptions: populating),
            ("order", _) => AIFunctionFactory.Create(CollectedTools.Order, name, serializerOptions: collected),
            _ => AIFunctionFactory.Create(CollectedTools.Plan, name, serializerOptions: collected),
        };
    }

    /// <summary>The tool, its argument and what it returns; null = refused before the call.</summary>
    public static TheoryData<bool, string, string, string?> Values()
    {
        var data = new TheoryData<bool, string, string, string?>();
        foreach (var generated in new[] { true, false })
        {
            data.Add(generated, "readings", """{"amounts":[1.5],"byRoom":{"hall":1},"limits":{"max":2}}""", "saved 1.5|On|2|0");
            data.Add(generated, "readings", """{"amounts":[1,1e40]}""", null);
            data.Add(generated, "readings", """{"byRoom":{"hall":999}}""", null);
            data.Add(generated, "readings", """{"limits":{"max":1e400}}""", null);
            data.Add(generated, "readings", """{"skipped":[999]}""", "saved ||0|0");
            data.Add(generated, "modes", """{"modes":[1]}""", "saved On|0");
            data.Add(generated, "modes", """{"modes":[999]}""", null);
            data.Add(generated, "modes", """{"skipped":[999]}""", "saved |0");
            data.Add(generated, "context", """{"modes":[1]}""", "saved On|0");
            data.Add(generated, "context", """{"modes":[999]}""", null);
            data.Add(generated, "context", """{"skipped":[999]}""", "saved |0");
            data.Add(generated, "constructed", """{"id":1,"skipped":[999]}""", "saved 1|0");

            data.Add(generated, "order", """{"kind":"switch","mode":1}""", "saved SwitchOrder");
            data.Add(generated, "order", """{"kind":"switch","mode":999}""", null);
            data.Add(generated, "order", """{"kind":2,"level":1}""", "saved DimOrder");
            data.Add(generated, "order", """{"kind":2,"level":1e40}""", null);
            data.Add(generated, "plan", """{"mode":1}""", "saved DevicePlan");
            data.Add(generated, "plan", """{"mode":999}""", null);
            data.Add(generated, "plan", """{"$type":"timed","mode":1,"later":4}""", "saved TimedPlan");
            data.Add(generated, "plan", """{"$type":"timed","mode":1,"later":999}""", null);
            data.Add(generated, "plan", """{"$type":"other","mode":1}""", "saved DevicePlan");
            data.Add(generated, "plan", """{"$type":"other","mode":999}""", null);
            foreach (var wrong in new[] { "true", "null", "2.5", "99999999999", "[1]", "{}" })
            {
                data.Add(generated, "order", $$"""{"kind":{{wrong}},"mode":1}""", null);
                data.Add(generated, "plan", $$"""{"$type":{{wrong}},"mode":1}""", null);
            }
        }

        // Only an object has a discriminator; the generated tool also takes an object sent as JSON text.
        foreach (var other in new[] { "false", "1", "\"switch\"", "[]", """[{"kind":"switch","mode":1}]""", "\"[]\"" })
        {
            data.Add(true, "order", other, null);
            data.Add(true, "plan", other, null);
        }

        data.Add(true, "order", """ "{\"kind\":\"switch\",\"mode\":1}" """, "saved SwitchOrder");
        data.Add(true, "plan", """ "{\"mode\":1}" """, "saved DevicePlan");

        // The generated check also knows required fields and nulls.
        data.Add(true, "order", """{"kind":"switch"}""", null);
        data.Add(true, "order", """{"kind":"switch","mode":1,"note":null}""", null);
        data.Add(true, "order", """{"kind":"other"}""", null);
        data.Add(true, "order", """{"kind":"2","level":1}""", null);
        data.Add(true, "order", """{"mode":1}""", null);
        data.Add(true, "readings", """{"limits":null}""", null);
        return data;
    }

    [Theory]
    [MemberData(nameof(Values))]
    public async Task Value_in_a_filled_property_or_a_derived_type_is_checked_before_the_call(bool generated, string tool, string value, string? expected)
    {
        var function = Tool(tool, generated);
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

    /// <summary>Models do not keep the order of the schema: Gemini usually writes the discriminator last, and System.Text.Json by default wants it first.</summary>
    [Theory]
    [InlineData("order", """{"mode":1,"kind":"switch"}""", "saved SwitchOrder")]
    [InlineData("order", """{"level":1,"kind":2}""", "saved DimOrder")]
    [InlineData("plan", """{"mode":1,"$type":"timed","later":4}""", "saved TimedPlan")]
    [InlineData("plan", """{"mode":1,"later":4,"$type":"timed"}""", "saved TimedPlan")]
    public async Task Discriminator_may_come_after_other_fields(string tool, string value, string expected) =>
        Assert.Equal(expected, await ArgumentValueRangeTests.InvokeAsync(Tool(tool, generated: true), $$"""{"value":{{value}}}"""));

    /// <summary>A dictionary key is text of the model, so an exception, which can reach a log, says only where it is.</summary>
    [Theory]
    [InlineData("""{"byRoom":{"PRIVATE ARGUMENT":999}}""", "settings.byRoom[entry 1]")]
    [InlineData("""{"byRoom":{"hall":1,"PRIVATE.ARGUMENT":999}}""", "settings.byRoom[entry 2]")]
    [InlineData("""{"byRoom":{"PRIVATE ARGUMENT":{}}}""", "$.byRoom[...]")]
    [InlineData("""{"byRoom":{"PRIVATE":[]}}""", "$.byRoom[...]")]
    [InlineData("""{"inner":{"byRoom":{"PRIVATE'].amount":true}}}""", "$.inner.byRoom[...]")]
    [InlineData("""{"modes":[1,{}]}""", "$.modes[1]")]
    [InlineData("""{"counts":{"PRIVATE":1}}""", "settings")]
    public async Task Exception_of_a_generated_tool_does_not_contain_a_dictionary_key(string settings, string place)
    {
        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() => new NamedDeviceTools().ApplyTool()
            .InvokeAsync(GeneratedArgumentPreflightTests.Arguments($$"""{"settings":{{settings}}}"""), Ct).AsTask());

        Assert.DoesNotContain("PRIVATE", error.ToString(), StringComparison.Ordinal);
        Assert.Contains(place, error.Message, StringComparison.Ordinal);
    }
}
