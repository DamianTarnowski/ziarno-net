using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>Members that differ only in case.</summary>
public enum CasedDirection
{
    None,
    Up,
    UP,
    Down,
}

/// <summary>One byte, with two names of one value.</summary>
public enum ByteMode : byte
{
    Off = 0,
    On = 1,
    Enabled = 1,
}

/// <summary>Tools that return the argument they read, so a test sees the value that would reach the application method.</summary>
public static partial class ArgumentNotationTools
{
    [ZiarnoTool("day"), Description("A day.")]
    public static string Day(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    [ZiarnoTool("moment"), Description("Date and time.")]
    public static string Moment(DateTime value) => value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    [ZiarnoTool("moment_with_offset"), Description("Date and time with an offset.")]
    public static string MomentWithOffset(DateTimeOffset value) => value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    [ZiarnoTool("amount"), Description("An amount.")]
    public static string Amount(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    [ZiarnoTool("amounts"), Description("Amounts.")]
    public static string Amounts(decimal[] value) => string.Join("|", value.Select(v => v.ToString(CultureInfo.InvariantCulture)));

    [ZiarnoTool("number"), Description("A number.")]
    public static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    [ZiarnoTool("unsigned_number"), Description("An unsigned number.")]
    public static string UnsignedNumber(ulong value) => value.ToString(CultureInfo.InvariantCulture);

    [ZiarnoTool("direction"), Description("A direction.")]
    public static string Direction(CasedDirection value) => ((int)value).ToString(CultureInfo.InvariantCulture);

    [ZiarnoTool("mode"), Description("A mode.")]
    public static string Mode(ByteMode value) => ((int)value).ToString(CultureInfo.InvariantCulture);

    [ZiarnoTool("ratio"), Description("A ratio.")]
    public static string Ratio(float value) => value.ToString(CultureInfo.InvariantCulture);

    [ZiarnoTool("ratios"), Description("Ratios.")]
    public static string Ratios(float[] value) => string.Join("|", value.Select(v => v.ToString(CultureInfo.InvariantCulture)));

    [ZiarnoTool("price"), Description("Price.")]
    public static float? Price(float discount = 0.1f) => discount < 0 ? float.NaN : 19.99f;
}

/// <summary>
/// Notation of dates and amounts in tool arguments. A local notation (05.12.2026, 12,50) must not silently become another value (day and month
/// swapped, an amount 100 times larger): it is an error that the model corrects. Dates that start with the year and the decimal point are accepted.
/// </summary>
public sealed class GeneratedArgumentNotationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static GeneratedAIFunction Tool(string name) => ArgumentNotationTools.ZiarnoTools().Single(t => t.Name == name);

    private static AIFunctionArguments Value(string json) => GeneratedArgumentPreflightTests.Arguments("{\"value\":" + json + "}");

    private static async Task<string?> Invoke(string tool, string json) => (await Tool(tool).InvokeAsync(Value(json), Ct))?.ToString();

    /// <summary>Preserve the single-precision representation in both the result and the schema default.</summary>
    [Fact]
    public async Task Float_results_and_defaults_keep_single_precision_notation()
    {
        var tool = Tool("price");

        Assert.Equal("19.99", Assert.IsType<JsonElement>(await tool.InvokeAsync([], Ct)).GetRawText());
        Assert.Equal("NaN", (await tool.InvokeAsync(new AIFunctionArguments { ["discount"] = -1 }, Ct))?.ToString());
        Assert.Equal("0.1", tool.JsonSchema.GetProperty("properties").GetProperty("discount").GetProperty("default").GetRawText());
    }

    [Theory]
    [InlineData("day", "\"05.12.2026\"")]
    [InlineData("day", "\"05/12/2026\"")]
    [InlineData("day", "\"5.12.2026 10:00\"")]
    [InlineData("day", "\"10:30\"")]
    [InlineData("day", "\"2026-12\"")]
    [InlineData("moment", "\"05.12.2026\"")]
    [InlineData("moment", "\"5.12.2026 10:00\"")]
    [InlineData("moment", "\"10:30\"")]
    [InlineData("moment_with_offset", "\"05/12/2026 10:00\"")]
    [InlineData("moment_with_offset", "\"5.12.2026 10:00\"")]
    [InlineData("moment_with_offset", "\"10:30\"")]
    [InlineData("amount", "\"12,50\"")]
    [InlineData("amount", "\"1234,56\"")]
    [InlineData("amounts", "[1.5,\"12,50\"]")]
    public async Task Ambiguous_notation_is_an_argument_error_and_not_another_value(string tool, string json)
    {
        var function = Tool(tool);
        var arguments = Value(json);

        Assert.False(function.PreflightArguments(arguments));
        await Assert.ThrowsAsync<ArgumentException>(() => function.InvokeAsync(arguments, Ct).AsTask());
    }

    [Theory]
    [InlineData("day", "\"2026-12-05\"", "2026-12-05")]
    [InlineData("day", "\" 2026-12-05 \"", "2026-12-05")]
    [InlineData("day", "\"2026/12/05\"", "2026-12-05")]
    [InlineData("day", "\"2026-12-05T10:30:00\"", "2026-12-05")]
    [InlineData("day", "\"2026-12-05 10:30\"", "2026-12-05")]
    [InlineData("day", "\"0001-01-01T00:00:00\"", "0001-01-01")]
    [InlineData("moment", "\"2026-12-05\"", "2026-12-05 00:00")]
    [InlineData("moment", "\"2026-12-05T10:30:00\"", "2026-12-05 10:30")]
    [InlineData("moment", "\"2026-12-05 10:30\"", "2026-12-05 10:30")]
    [InlineData("moment_with_offset", "\"2026-12-05T10:30:00+01:00\"", "2026-12-05 10:30")]
    [InlineData("moment_with_offset", "\"2026-12-05 10:30 +01:00\"", "2026-12-05 10:30")]
    [InlineData("amount", "12.5", "12.5")]
    [InlineData("amount", "\"12.50\"", "12.50")]
    [InlineData("amount", "\"-1234.56\"", "-1234.56")]
    [InlineData("amounts", "[1.5,\"12.50\"]", "1.5|12.50")]
    public async Task Dates_that_start_with_the_year_and_the_decimal_point_are_accepted(string tool, string json, string expected) =>
        Assert.Equal(expected, await Invoke(tool, json));

    /// <summary>Extreme offsets: in every machine time zone a conversion to local time would change the day of at least one of them.</summary>
    [Theory]
    [InlineData("2026-12-22T00:00:00+01:00")]
    [InlineData("2026-12-22T00:30:00+14:00")]
    [InlineData("2026-12-22T23:30:00-12:00")]
    [InlineData("2026-12-22T23:30:00Z")]
    [InlineData("2026-12-22T00:30:00Z")]
    public async Task Day_from_a_timestamp_does_not_depend_on_the_time_zone_of_the_server(string text) =>
        Assert.Equal("2026-12-22", await Invoke("day", $"\"{text}\""));

    /// <summary>The notation ".0" or an exponent must not change the number: above 2^53 a double would give the neighboring value.</summary>
    [Theory]
    [InlineData("number", "9007199254740993.0", "9007199254740993")]
    [InlineData("number", "-9007199254740993.0", "-9007199254740993")]
    [InlineData("number", "9.007199254740993e15", "9007199254740993")]
    [InlineData("number", "5.0", "5")]
    [InlineData("number", "-9223372036854775808.0", "-9223372036854775808")]
    [InlineData("number", "1200e-2", "12")]
    [InlineData("number", "0e99999", "0")]
    [InlineData("unsigned_number", "9007199254740993.0", "9007199254740993")]
    [InlineData("unsigned_number", "18446744073709551615.0", "18446744073709551615")]
    [InlineData("unsigned_number", "-0.0", "0")]
    public async Task Large_integer_with_a_zero_after_the_point_keeps_its_value(string tool, string json, string expected) =>
        Assert.Equal(expected, await Invoke(tool, json));

    [Theory]
    [InlineData("number", "1.5")]
    [InlineData("number", "1e-40")]
    [InlineData("number", "1.0000000000000000000000000000000001")]
    [InlineData("number", "9223372036854775806.99999999999999")]
    [InlineData("number", "9223372036854775808")]
    [InlineData("number", "-9223372036854775809")]
    [InlineData("number", "1e99999999999999999999")]
    [InlineData("unsigned_number", "-1.0")]
    [InlineData("unsigned_number", "18446744073709551616.0")]
    public async Task Number_that_is_not_exactly_an_integer_in_range_is_an_argument_error(string tool, string json)
    {
        var function = Tool(tool);
        var arguments = Value(json);

        Assert.False(function.PreflightArguments(arguments));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => function.InvokeAsync(arguments, Ct).AsTask());
    }

    [Theory]
    [InlineData("direction", "\"UP\"", "2")]
    [InlineData("direction", "\"Up\"", "1")]
    [InlineData("direction", "\"down\"", "3")]
    [InlineData("mode", "\"on\"", "1")]
    [InlineData("mode", "1", "1")]
    [InlineData("mode", "1.0", "1")]
    [InlineData("mode", "\"ENABLED\"", "1")]
    public async Task Enum_name_selects_the_exact_member_first(string tool, string json, string expected) =>
        Assert.Equal(expected, await Invoke(tool, json));

    [Theory]
    [InlineData("direction", "\"up\"")]
    [InlineData("direction", "\"Up, Down\"")]
    [InlineData("mode", "257")]
    [InlineData("mode", "-255")]
    [InlineData("mode", "4294967297")]
    [InlineData("mode", "0.5")]
    [InlineData("mode", "\"1\"")]
    public async Task Enum_value_that_is_ambiguous_or_outside_the_members_is_an_argument_error(string tool, string json)
    {
        var function = Tool(tool);
        var arguments = Value(json);

        Assert.False(function.PreflightArguments(arguments));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => function.InvokeAsync(arguments, Ct).AsTask());
    }

    /// <summary>A number too large for a float is an error to correct, not infinity in the application method.</summary>
    [Theory]
    [InlineData("ratio", "1e39")]
    [InlineData("ratio", "-1e39")]
    [InlineData("ratio", "\"1e39\"")]
    [InlineData("ratios", "[1.5,1e39]")]
    public async Task Float_outside_the_range_is_an_argument_error(string tool, string json)
    {
        var function = Tool(tool);
        var arguments = Value(json);

        Assert.False(function.PreflightArguments(arguments));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => function.InvokeAsync(arguments, Ct).AsTask());
    }

    [Theory]
    [InlineData("ratio", "1.5", "1.5")]
    [InlineData("ratio", "\"-0.25\"", "-0.25")]
    [InlineData("ratios", "[1.5,2]", "1.5|2")]
    public async Task Float_inside_the_range_is_accepted(string tool, string json, string expected) =>
        Assert.Equal(expected, await Invoke(tool, json));
}
