using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>A converter that quotes its input, as many do.</summary>
public sealed class QuotingConverter : JsonConverter<QuotedCode>
{
    public override QuotedCode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var text = reader.GetString()!;
        throw text[0] switch
        {
            'I' => new JsonException(null, new FormatException($"bad code {text}")),
            'F' => new FormatException($"bad code {text}"),
            _ => new JsonException($"bad code {text}"),
        };
    }

    public override void Write(Utf8JsonWriter writer, QuotedCode value, JsonSerializerOptions options) => writer.WriteStringValue(value.Value);
}

[JsonConverter(typeof(QuotingConverter))]
public sealed record QuotedCode(string Value);

public sealed record CodedOrder(int Id, QuotedCode? Code = null);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(CodedOrder))]
public sealed partial class CodedOrderJson : JsonSerializerContext;

[ZiarnoToolJson(typeof(CodedOrderJson))]
public static partial class CodedOrderTools
{
    [ZiarnoTool("order"), Description("An order.")]
    public static string Order(CodedOrder order) => "";

    [ZiarnoTool("numbers"), Description("Numbers.")]
    public static string Numbers(int id = 0, ulong big = 0, byte small = 0, float ratio = 0, double total = 0, DateOnly day = default, Guid key = default, DayOfWeek week = default) => "";
}

/// <summary>Exceptions of generated tools reach logs, so they carry names, types, bounds and positions, never the values of the arguments.</summary>
public sealed class GeneratedArgumentPrivacyTests
{
    private static async Task<ArgumentException> ErrorAsync(GeneratedAIFunction function, string arguments) =>
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            function.InvokeAsync(GeneratedArgumentPreflightTests.Arguments(arguments), TestContext.Current.CancellationToken).AsTask());

    [Theory]
    [InlineData("""{"id":44051401359}""", "44051401359", "-2147483648–2147483647")]
    [InlineData("""{"big":-44051401359}""", "44051401359", "non-negative integer")]
    [InlineData("""{"small":4405}""", "4405", "0–255")]
    [InlineData("""{"ratio":4.4051401359e40}""", "4.4051401359", "range of float")]
    [InlineData("""{"total":"44051401359x"}""", "44051401359", "a number")]
    [InlineData("""{"day":"44051401359"}""", "44051401359", "YYYY-MM-DD")]
    [InlineData("""{"key":"44051401359"}""", "44051401359", "GUID")]
    [InlineData("""{"week":"44051401359"}""", "44051401359", "Sunday, Monday")]
    public async Task Simple_argument_error_has_the_bounds_and_not_the_value(string arguments, string value, string helpful)
    {
        var error = await ErrorAsync(CodedOrderTools.NumbersTool(), arguments);

        Assert.DoesNotContain(value, error.ToString(), StringComparison.Ordinal);
        Assert.Null((error as ArgumentOutOfRangeException)?.ActualValue);
        Assert.Contains(helpful, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"order":{"id":1,"code":"PRIVATE"}}""", "$.code")]
    [InlineData("""{"order":{"id":1,"code":"FORMAT PRIVATE"}}""", "does not match the type")]
    [InlineData("""{"order":{"id":1,"code":"INNER PRIVATE"}}""", "$.code")]
    [InlineData("""{"order":{"id":"PRIVATE"}}""", "$.id | LineNumber: 0")]   // the message of System.Text.Json itself stays
    [InlineData("""{"order":{"id":1,"extra":"PRIVATE"}}""", "$[undeclared field]")]   // the name is text of the model too
    public async Task Error_of_a_complex_argument_has_the_position_and_not_the_message_of_a_converter(string arguments, string helpful)
    {
        var error = await ErrorAsync(CodedOrderTools.OrderTool(), arguments);

        Assert.DoesNotContain("PRIVATE", error.ToString(), StringComparison.Ordinal);
        Assert.Contains(helpful, error.Message, StringComparison.Ordinal);
        Assert.Contains("CodedOrder", error.Message, StringComparison.Ordinal);
        Assert.Contains("Exception", error.InnerException?.ToString() ?? "", StringComparison.Ordinal);
    }
}
