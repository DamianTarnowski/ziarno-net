using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Tests.Generated;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>The opt-in preflight compared with the real binder of the generator; no model and no model responses.</summary>
public sealed class GeneratedArgumentPreflightTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static AIFunctionArguments Arguments(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
        var arguments = new AIFunctionArguments(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject()) arguments.Add(property.Name, property.Value.Clone());
        return arguments;
    }

    [Theory]
    [InlineData("int", "[1,\"2\"]")]
    [InlineData("bool", "[\"true\",false]")]
    [InlineData("string", "[7,true]")]
    [InlineData("enum", "[\"ready\",1]")]
    [InlineData("nested", "[[1,\"2\"],[3]]")]
    public async Task Own_readers_keep_the_existing_binder_conversions(string kind, string json)
    {
        var domain = new ShapeTools();
        var function = kind switch
        {
            "bool" => domain.WriteBoolsTool(), "string" => domain.WriteStringsTool(),
            "enum" => domain.WriteColorsTool(), "nested" => domain.WriteNestedTool(), _ => domain.WriteArrayTool(),
        };
        var arguments = Arguments("{\"values\":" + json + "}");

        Assert.True(function.PreflightArguments(arguments));
        Assert.True(ToolArguments.IsValid(function, new("probe", function.Name, arguments)));
        await function.InvokeAsync(arguments, Ct);

        Assert.Equal(1, domain.Entries);
        switch (kind)
        {
            case "bool": Assert.Equal([true, false], Assert.IsType<bool[]>(domain.Last)); break;
            case "string": Assert.Equal(["7", "true"], Assert.IsType<string[]>(domain.Last)); break;
            case "enum": Assert.Equal([ShapeColor.Ready, ShapeColor.Done], Assert.IsType<ShapeColor[]>(domain.Last)); break;
            case "nested": Assert.Equal([1, 2], Assert.IsType<int[][]>(domain.Last)[0]); break;
            default: Assert.Equal([1, 2], Assert.IsType<int[]>(domain.Last)); break;
        }
    }

    [Fact]
    public async Task Parser_of_an_array_from_text_is_shared_with_the_binder()
    {
        var domain = new ShapeTools();
        var function = domain.WriteArrayTool();
        var arguments = new AIFunctionArguments { ["values"] = "[1,\"2\"]" };

        Assert.True(function.PreflightArguments(arguments));
        await function.InvokeAsync(arguments, Ct);
        Assert.Equal([1, 2], Assert.IsType<int[]>(domain.Last));
    }

    [Fact]
    public async Task Bool_does_not_become_a_number_and_no_reader_enters_the_domain()
    {
        var domain = new ShapeTools();
        var function = domain.WriteArrayTool();
        var arguments = Arguments("{\"values\":[true]}");

        Assert.False(function.PreflightArguments(arguments));
        Assert.False(ToolArguments.IsValid(new Transparent(function), new("probe", function.Name, arguments)));
        await Assert.ThrowsAsync<ArgumentException>(() => function.InvokeAsync(arguments, Ct).AsTask());
        Assert.Equal(0, domain.Entries);
    }

    [Fact]
    public async Task STJ_web_bytearray_dictionary_and_enum_stay_opaque()
    {
        var domain = new ShapeTools();
        var function = domain.WritePayloadTool();
        var arguments = Arguments("""{"payload":{"item":{"count":"7","color":"ready"},"items":[],"map":{},"blob":"AQID","index":{"7":"seven"}}} """);

        Assert.Null(function.PreflightArguments(arguments));
        Assert.True(ToolArguments.IsValid(function, new("probe", function.Name, arguments)));
        await function.InvokeAsync(arguments, Ct);
        Assert.Equal(1, domain.Entries);
    }

    [Fact]
    public async Task Own_array_envelope_does_not_run_STJ_on_elements_before_claim()
    {
        var domain = new ShapeTools();
        var function = domain.WriteEnvelopeTool();
        var arguments = Arguments("{\"values\":[{\"count\":\"7\",\"color\":\"ready\"}]}");

        Assert.True(function.PreflightArguments(arguments));
        await function.InvokeAsync(arguments, Ct);
        Assert.Equal(7, Assert.IsType<ShapeItem[]>(domain.Last)[0].Count);
        var badElement = Arguments("{\"values\":[true]}");
        Assert.True(function.PreflightArguments(badElement)); // The own envelope is valid; the STJ part is deliberately left unassessed.
        await Assert.ThrowsAsync<ArgumentException>(() => function.InvokeAsync(badElement, Ct).AsTask());
        Assert.Equal(1, domain.Entries);
    }

    [Fact]
    public async Task STJ_converter_is_not_run_by_preflight()
    {
        var domain = new ShapeTools();
        var function = domain.WriteConvertedTool();
        var arguments = Arguments("{\"value\":\"7\"}");
        ConvertedShapeConverter.Reads = 0;

        Assert.Null(function.PreflightArguments(arguments));
        Assert.Equal(0, ConvertedShapeConverter.Reads);
        await function.InvokeAsync(arguments, Ct);
        Assert.Equal(1, ConvertedShapeConverter.Reads);
        Assert.Equal(new ConvertedShape(7), domain.Last);
    }

    [Fact]
    public async Task CLR_Guid_DateOnly_Enum_and_JsonDocument_use_the_binder_normalization()
    {
        var domain = new ShapeTools();
        var function = domain.WriteScalarsTool();
        var id = Guid.Parse("1d6dca65-27e1-4e22-bd74-0a42435aed0f");
        var day = new DateOnly(2026, 11, 8);
        using var document = JsonDocument.Parse("\"" + id + "\"");
        var arguments = new AIFunctionArguments { ["id"] = document, ["day"] = day, ["color"] = ShapeColor.Done };

        Assert.True(function.PreflightArguments(arguments));
        await function.InvokeAsync(arguments, Ct);
        Assert.Equal((id, day, ShapeColor.Done), Assert.IsType<(Guid, DateOnly, ShapeColor)>(domain.Last));
    }

    [Fact]
    public async Task JsonNode_uses_the_legacy_fallback_without_new_reflection_serialization_in_preflight()
    {
        var domain = new ShapeTools();
        var function = domain.WriteArrayTool();
        var arguments = new AIFunctionArguments { ["values"] = JsonNode.Parse("[1,\"2\"]") };

        Assert.Null(function.PreflightArguments(arguments));
        await function.InvokeAsync(arguments, Ct);
        Assert.Equal([1, 2], Assert.IsType<int[]>(domain.Last));
    }

    [Theory]
    [InlineData(32, true)]
    [InlineData(33, false)]
    public async Task Depth_of_own_arrays_is_limited_before_materialization(int depth, bool expected)
    {
        var domain = new ShapeTools();
        var function = depth == 32 ? domain.WriteDeep32Tool() : domain.WriteDeep33Tool();
        var arguments = Arguments("{\"values\":" + new string('[', depth) + "0" + new string(']', depth) + "}");

        Assert.Equal(expected, function.PreflightArguments(arguments));
        if (expected) await function.InvokeAsync(arguments, Ct);
        Assert.Equal(expected ? 1 : 0, domain.Entries);
    }

    /// <summary>The reader accepts 64 levels of JSON text, so an array over the budget of the check in advance is not a wrong value.</summary>
    [Fact]
    public async Task Array_given_as_text_deeper_than_the_check_goes_waits_for_the_call()
    {
        var domain = new ShapeTools();
        var function = domain.WriteDeep33Tool();
        var arguments = new AIFunctionArguments { ["values"] = new string('[', 33) + "0" + new string(']', 33) };

        Assert.Null(ToolArguments.ApprovalRefusal(new ApprovalRequiredAIFunction(function), new("c1", function.Name, arguments)));
        await function.InvokeAsync(arguments, Ct);
        Assert.Equal(1, domain.Entries);
    }

    [Theory]
    [InlineData(65535, true)]
    [InlineData(65536, false)]
    public void Budget_also_covers_an_array_reparsed_from_text(int count, bool expected)
    {
        var arguments = new AIFunctionArguments { ["values"] = "[" + string.Join(',', Enumerable.Repeat("0", count)) + "]" };
        Assert.Equal(expected, new ShapeTools().WriteArrayTool().PreflightArguments(arguments));
    }

    [Theory]
    [InlineData(262132, true)]
    [InlineData(262133, false)]
    public void UTF8_budget_of_checked_arguments_is_256_KiB(int length, bool expected)
    {
        Assert.Equal(expected, new ShapeTools().WriteTextTool().PreflightArguments(new() { ["value"] = new string('x', length) }));
    }

    [Fact]
    public async Task Older_generated_class_without_opt_in_keeps_null_and_the_existing_binder()
    {
        var function = new LegacyGenerated();
        var arguments = Arguments("{\"values\":[1,\"2\"]}");

        Assert.Null(function.PreflightArguments(arguments));
        await function.InvokeAsync(arguments, Ct);
        Assert.NotNull(function.Last);
        Assert.Equal([1, 2], function.Last);
    }

    [Fact]
    public async Task Factory_with_ref_anyOf_keeps_the_existing_contract()
    {
        var count = 0;
        var function = new ForeignSchema(AIFunctionFactory.Create((JsonElement value) => { count++; return "ok"; }, "custom", "Synthetic tool."));
        var arguments = Arguments("{\"value\":[true]}");

        Assert.True(ToolArguments.IsValid(function, new("probe", function.Name, arguments)));
        await function.InvokeAsync(arguments, Ct);
        Assert.Equal(1, count);
    }

    private sealed class Transparent(AIFunction inner) : DelegatingAIFunction(inner);

    private sealed class LegacyGenerated : GeneratedAIFunction
    {
        public int[]? Last;
        public LegacyGenerated() : base("legacy", "Old generated reader.", ParseSchema("""{"type":"object","properties":{"values":{"type":"array","items":{"type":"integer"}}},"required":["values"]}"""), true, true) { }
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            if (!TryGetArgument(arguments, "values", out var value)) throw MissingArgument(Name, "values");
            Last = ReadArray<int>(value, "values", static (item, name) => (int)ReadInt64(item, name, int.MinValue, int.MaxValue));
            return ValueTask.FromResult<object?>("ok");
        }
    }

    private sealed class ForeignSchema(AIFunction inner) : DelegatingAIFunction(inner)
    {
        private static readonly JsonElement Schema = ParseSchema();
        public override JsonElement JsonSchema => Schema;
        private static JsonElement ParseSchema()
        {
            using var document = JsonDocument.Parse("""{"type":"object","properties":{"value":{"type":"array","items":{"type":"integer"}}},"required":["value"],"$ref":"https://example.invalid/schema","anyOf":[{}]}""");
            return document.RootElement.Clone();
        }
    }

    [Fact]
    public async Task Schema_of_types_read_by_System_Text_Json_has_the_shape_it_accepts()
    {
        var domain = new ShapeTools();
        var write = domain.WritePayloadTool();
        var fields = JsonNode.Parse(write.JsonSchema.GetRawText())!["properties"]!["payload"]!["properties"]!;

        Assert.Equal("""["string","null"]""", fields["blob"]!["type"]!.ToJsonString());    // not an array
        Assert.Equal("""["object","null"]""", fields["index"]!["type"]!.ToJsonString());   // not an array
        Assert.Equal("string", fields["index"]!["additionalProperties"]!["type"]!.GetValue<string>());

        // System.Text.Json really accepts the shape from this schema.
        await write.InvokeAsync(
            Arguments("""{"payload":{"item":{"count":1,"color":"Ready"},"items":[],"map":{},"blob":"AQI=","index":{"1":"a"}}}"""), Ct);
        Assert.Equal(1, domain.Entries);

        // A type with a custom converter: the schema does not impose a shape, so text passes the preflight.
        var converted = domain.WriteConvertedTool();
        Assert.False(JsonNode.Parse(converted.JsonSchema.GetRawText())!["properties"]!["value"]!.AsObject().ContainsKey("type"));
        Assert.True(ToolArguments.IsValid(converted, new("probe", converted.Name, Arguments("""{"value":"7"}"""))));
    }
}
