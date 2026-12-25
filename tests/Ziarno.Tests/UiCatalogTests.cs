using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Ziarno.Extraction;
using Ziarno.Providers;
using Ziarno.Ui;
#if NET11_0_OR_GREATER
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
#endif

namespace Ziarno.Tests;

/// <summary>
/// The widget catalog <see cref="UiCatalog"/>: batch evaluation of widgets with moderation of all their texts.
/// </summary>
public sealed class UiCatalogTests
{
    [Theory]
    [InlineData("""{"values":null}""", true)]
    [InlineData("""{"values":{"values":{"values":null}}}""", true)]
    [InlineData("""{"values":{"values":23}}""", false)]
    [InlineData("""{"values":{}}""", false)]
    [InlineData("""{"values":"wrong"}""", false)]
    public async Task A_widget_can_reference_its_own_root(string payload, bool accepted)
    {
        var catalog = Tags("""{"anyOf":[{"type":"null"},{"$ref":"#"}]}""");

        var result = await catalog.ValidateWidgetAsync("tags", Parse(payload), Ct);

        Assert.Equal(accepted, result.Accepted);
        if (!accepted) Assert.NotEmpty(result.Issues);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EvaluateWidgetsAsync_moderates_all_widgets_once_and_returns_envelopes()
    {
        var moderationCalls = 0;
        var catalog = new UiCatalog(
            textModerator: (ctx, _) =>
            {
                Interlocked.Increment(ref moderationCalls);
                return ValueTask.FromResult(
                    ctx.CombinedText.Contains("ZABLOKUJ", StringComparison.Ordinal)
                        ? UiTextModerationDecision.Block("Blocked word.")
                        : UiTextModerationDecision.Allow);
            })
            .Register("hint_card", "Karta wskazówki.", UiCatalogTestJsonContext.Default.HintCardProps);

        using var okDoc = JsonDocument.Parse("""{"title":"Dobra wskazówka","hint":null}""");
        using var badDoc = JsonDocument.Parse("""{"title":"ZABLOKUJ to","hint":null}""");

        var eval = await catalog.EvaluateWidgetsAsync(
            [
                new UiWidgetCall("hint_card", okDoc.RootElement),
                new UiWidgetCall("hint_card", badDoc.RootElement),
            ],
            Ct,
            "steps");

        Assert.Equal(2, moderationCalls);
        Assert.False(eval.AllAccepted);
        Assert.Equal(2, eval.Envelopes.Count);
        Assert.True(eval.Envelopes[0].Accepted);
        Assert.False(eval.Envelopes[1].Accepted);
        Assert.Contains(eval.Issues, i => i.Field.StartsWith("steps[1]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dictionary_keys_go_to_moderation_and_limits()
    {
        UiTextModerationContext? last = null;
        var catalog = new UiCatalog(
            defaultLimits: new UiWidgetLimits { MaxStringLength = 40 },
            textModerator: (ctx, _) =>
            {
                last = ctx;
                return ValueTask.FromResult(ctx.CombinedText.Contains("ZABLOKUJ", StringComparison.Ordinal)
                    ? UiTextModerationDecision.Block("Blocked word.")
                    : UiTextModerationDecision.Allow);
            });
        catalog.Register("chart", "Bar chart with labeled series.", UiCatalogTestJsonContext.Default.ChartProps);

        // A key is text written by the model, so the moderator sees it.
        var blocked = await catalog.ValidateWidgetAsync("chart", Parse("""{"series":{"ZABLOKUJ to":5}}"""), Ct);
        Assert.False(blocked.Accepted);
        Assert.Contains("ZABLOKUJ to", last!.CombinedText, StringComparison.Ordinal);

        // A key longer than MaxStringLength.
        var tooLong = await catalog.ValidateWidgetAsync(
            "chart", Parse("{\"series\":{\"" + new string('a', 500) + "\":5}}"), Ct);
        Assert.False(tooLong.Accepted);

        // An ordinary label passes, and the name of a schema field ("series") is not treated as text of the model.
        var ok = await catalog.ValidateWidgetAsync("chart", Parse("""{"series":{"Poniedziałek":5}}"""), Ct);
        Assert.True(ok.Accepted);
        Assert.Equal("Poniedziałek", last.CombinedText);
    }

    [Fact]
    public async Task Repeated_table_keys_do_not_count_to_the_string_limit()
    {
        UiTextModerationContext? last = null;
        var catalog = new UiCatalog(textModerator: (ctx, _) =>
        {
            last = ctx;
            return ValueTask.FromResult(UiTextModerationDecision.Allow);
        });
        catalog.Register("table", "Table with named columns.", UiCatalogTestJsonContext.Default.TableProps);
        static string Rows(int rows, int columns) => "{\"rows\":[" + string.Join(',', Enumerable.Range(0, rows).Select(r =>
            "{" + string.Join(',', Enumerable.Range(0, columns).Select(c => $"\"column{c}\":\"w{r}k{c}\"")) + "}")) + "]}";

        // 120 cells and four column names; the moderator sees each name once.
        var table = await catalog.ValidateWidgetAsync("table", Parse(Rows(30, 4)), Ct);
        Assert.True(table.Accepted, string.Join("; ", table.Issues.Select(i => i.Message)));
        Assert.Equal(124, last!.Fields.Count);

        // The string limit still applies to the cells, and distinct keys have their own limit.
        Assert.False((await catalog.ValidateWidgetAsync("table", Parse(Rows(50, 5)), Ct)).Accepted);
        var strict = new UiCatalog(defaultLimits: new UiWidgetLimits { MaxTotalKeys = 3 });
        strict.Register("table", "Table with named columns.", UiCatalogTestJsonContext.Default.TableProps);
        Assert.False((await strict.ValidateWidgetAsync("table", Parse(Rows(1, 4)), Ct)).Accepted);
    }

    [Fact]
    public async Task Parameter_constructor_exception_is_an_issue_and_not_a_crash()
    {
        var catalog = new UiCatalog();
        catalog.Register("percent", "Progress bar in percent.", UiCatalogTestJsonContext.Default.PercentProps);

        // The ArgumentOutOfRangeException from the constructor does not leave the validation.
        var rejected = await catalog.ValidateWidgetAsync("percent", Parse("""{"percent":140}"""), Ct);
        Assert.False(rejected.Accepted);
        Assert.NotEmpty(rejected.Issues);

        // The path of the GenerateAsync<T> validator: an issue for the repair round instead of an interrupted generation.
        var issues = await catalog.ValidateWidgetsAsync([new UiWidgetCall("percent", Parse("""{"percent":140}"""))], Ct);
        Assert.Contains(issues, i => i.Field.StartsWith("widgets[0]", StringComparison.Ordinal));

        var ok = await catalog.ValidateWidgetAsync("percent", Parse("""{"percent":40}"""), Ct);
        Assert.True(ok.Accepted);
    }

    [Fact]
    public async Task SchemaOverride_enum_rejects_a_value_outside_the_list()
    {
        var schema = Parse("""
            {
              "type": "object",
              "properties": {
                "title": { "type": "string", "enum": ["info", "warning"] },
                "hint": { "type": ["string", "null"] }
              },
              "required": ["title", "hint"],
              "additionalProperties": false
            }
            """);
        var catalog = new UiCatalog();
        catalog.Register(
            "card",
            "Card with a hint of one of two kinds.",
            UiCatalogTestJsonContext.Default.HintCardProps,
            schemaOverride: schema);

        var rejected = await catalog.ValidateWidgetAsync("card", Parse("""{"title":"anything","hint":null}"""), Ct);
        Assert.False(rejected.Accepted);
        Assert.Contains(rejected.Issues, i => i.Field == "title");

        var ok = await catalog.ValidateWidgetAsync("card", Parse("""{"title":"info","hint":null}"""), Ct);
        Assert.True(ok.Accepted);
    }

    [Fact]
    public async Task String_limit_counts_blank_strings_and_keys_but_the_moderator_does_not_see_them()
    {
        UiTextModerationContext? last = null;
        UiCatalog Catalog(UiWidgetLimits limits)
        {
            var catalog = new UiCatalog(limits, (ctx, _) =>
            {
                last = ctx;
                return ValueTask.FromResult(UiTextModerationDecision.Allow);
            });
            return catalog.Register("table", "Table with named columns.", UiCatalogTestJsonContext.Default.TableProps);
        }

        var cells = Parse("""{"rows":[{"a":" ","b":" "},{"a":"x"}]}""");
        Assert.False((await Catalog(new UiWidgetLimits { MaxTotalStrings = 2 }).ValidateWidgetAsync("table", cells, Ct)).Accepted);
        Assert.True((await Catalog(new UiWidgetLimits { MaxTotalStrings = 3 }).ValidateWidgetAsync("table", cells, Ct)).Accepted);
        Assert.Equal(["x", "a", "b"], last!.Fields.Select(f => f.Text));

        var keys = Parse("""{"rows":[{" ":"x","  ":"y"}]}""");
        Assert.False((await Catalog(new UiWidgetLimits { MaxTotalKeys = 1 }).ValidateWidgetAsync("table", keys, Ct)).Accepted);
        Assert.True((await Catalog(new UiWidgetLimits { MaxTotalKeys = 2 }).ValidateWidgetAsync("table", keys, Ct)).Accepted);
        Assert.Equal(["x", "y"], last!.Fields.Select(f => f.Text));
    }

    [Fact]
    public async Task SchemaOverride_enum_applies_inside_arrays()
    {
        var catalog = new UiCatalog();
        catalog.Register("table", "Table.", UiCatalogTestJsonContext.Default.TableProps, schemaOverride: Parse("""
            {
              "type": "object",
              "properties": {
                "rows": { "type": "array", "items": { "type": "object", "additionalProperties": { "type": "string", "enum": ["yes"] } } }
              },
              "required": ["rows"],
              "additionalProperties": false
            }
            """));

        var rejected = await catalog.ValidateWidgetAsync("table", Parse("""{"rows":[{"a":"yes"},{"a":"no"}]}"""), Ct);
        Assert.Equal("rows[1].a", Assert.Single(rejected.Issues).Field);
        Assert.True((await catalog.ValidateWidgetAsync("table", Parse("""{"rows":[{"a":"yes"}]}"""), Ct)).Accepted);
    }

    private static UiCatalog Tags(string valuesSchema, UiWidgetLimits? limits = null, string more = "", UiTextModerator? moderator = null) =>
        new UiCatalog(limits, moderator).Register("tags", "Tags.", UiCatalogTestJsonContext.Default.TagsProps, schemaOverride: Parse(
            "{\"type\":\"object\",\"properties\":{\"values\":" + valuesSchema + "},\"required\":[\"values\"],\"additionalProperties\":false" + more + "}"));

    [Theory]
    [InlineData("""{"type":"array","items":{"anyOf":[{"type":"string"},{"type":"null"}],"enum":["yes"]}}""", """["yes"]""", """["no"]""", "values[0]")]
    [InlineData("""{"type":"array","items":{"type":"string","anyOf":[{"enum":["yes"]},{"type":"null"}]}}""", """["yes"]""", """[null]""", "values[0]")]
    [InlineData("""{"type":"array","items":{"type":"string","enum":["yes"]},"anyOf":[{"type":"array"},{"type":"null"}]}""", """["yes"]""", """["no"]""", "values[0]")]
    [InlineData("""{"type":"array","items":{"$ref":"#/$defs/text","enum":["yes"]}}""", """["yes"]""", """["no"]""", "values[0]")]
    public async Task Constraints_next_to_anyOf_and_a_reference_apply(string schema, string accepted, string rejected, string field)
    {
        var catalog = Tags(schema, more: ""","$defs":{"text":{"type":["string","null"]}}""");

        Assert.True((await catalog.ValidateWidgetAsync("tags", Parse($$"""{"values":{{accepted}}}"""), Ct)).Accepted);
        var result = await catalog.ValidateWidgetAsync("tags", Parse($$"""{"values":{{rejected}}}"""), Ct);
        Assert.Equal(field, Assert.Single(result.Issues).Field);
    }

    [Theory]
    [InlineData("""["yes","yes"]""", null)]
    [InlineData("""["no"]""", null)]
    [InlineData("""["yes","no"]""", "values[1]")]
    [InlineData("""["maybe"]""", "values[0]")]
    [InlineData("5", "values")]
    public async Task Alternative_matches_only_when_the_whole_value_fits_it(string values, string? field)
    {
        var catalog = Tags("""
            {"anyOf":[
              {"type":"array","items":{"type":"string","enum":["yes"]}},
              {"type":"array","items":{"type":"string","enum":["no"]}}
            ]}
            """);

        var result = await catalog.ValidateWidgetAsync("tags", Parse($$"""{"values":{{values}}}"""), Ct);

        Assert.Equal(field is null, result.Accepted);
        Assert.Equal(field, result.Issues.SingleOrDefault()?.Field);
    }

    /// <summary>The alternatives are objects with different fields and values nested in them; the messages concern the closest one.</summary>
    [Theory]
    [InlineData("""{"kind":"text","body":{"text":"a"}}""", null)]
    [InlineData("""{"kind":"photo","body":{"url":"u","size":3}}""", null)]
    [InlineData("""{"kind":"photo","body":{"url":"u","size":"3"}}""", "content.body.size")]
    [InlineData("""{"kind":"photo","body":{"size":3,"text":"a"}}""", "content.body.url,content.body.text")]
    [InlineData("""{"kind":"photo"}""", "content.body")]
    [InlineData("{}", "content.kind,content.body")]
    [InlineData("""{"kind":"video","body":{"text":"a"}}""", "content.kind")]
    [InlineData("true", "content")]
    [InlineData("null", null)]
    public async Task Rejected_object_reports_what_is_wrong_in_the_closest_alternative(string content, string? fields)
    {
        var catalog = new UiCatalog();
        catalog.Register("block", "Block.", UiCatalogTestJsonContext.Default.BlockProps, schemaOverride: Parse("""
            {"type":"object","additionalProperties":false,"required":["content"],"properties":{"content":{"anyOf":[
              {"type":"null"},
              {"type":"object","additionalProperties":false,"required":["kind","body"],"properties":{
                "kind":{"const":"text"},
                "body":{"type":"object","additionalProperties":false,"required":["text"],"properties":{"text":{"type":"string"}}}}},
              {"type":"object","additionalProperties":false,"required":["kind","body"],"properties":{
                "kind":{"const":"photo"},
                "body":{"type":"object","additionalProperties":false,"required":["url"],"properties":{"url":{"type":"string"},"size":{"type":"integer"}}}}}
            ]}}}
            """));

        var result = await catalog.ValidateWidgetAsync("block", Parse($$"""{"content":{{content}}}"""), Ct);

        Assert.Equal(fields is null, result.Accepted);
        Assert.Equal(fields ?? "", string.Join(",", result.Issues.Select(i => i.Field)));
    }

    /// <summary>What a schema forbids without a type or a list of properties, and constraints behind many references and alternatives.</summary>
    [Theory]
    [InlineData("""{"anyOf":[{"type":"array","items":false},{"type":"null"}]}""", "[]", """["no"]""", "values[0]")]
    [InlineData("""{"type":"array","items":false}""", "[]", "[null]", "values[0]")]
    [InlineData("""{"type":"object","properties":{"a":true,"b":false}}""", """{"a":1}""", """{"b":1}""", "values.b")]
    [InlineData("""{"type":"object","additionalProperties":false}""", "{}", """{"a":1}""", "values.a")]
    [InlineData("""{"type":"object","patternProperties":{"^x-":{"type":"string"}},"additionalProperties":false}""", """{"x-a":"yes"}""", """{"x-a":1}""", "values.x-a")]
    [InlineData("""{"type":"object","patternProperties":{"^x-":{"type":"string"}},"additionalProperties":false}""", "{}", """{"y":"yes"}""", "values.y")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"integer"}},"patternProperties":{"^x-":{}},"additionalProperties":false}""", """{"a":1,"x-a":"yes"}""", """{"a":1,"y":1}""", "values.y")]
    [InlineData("""{"type":"object","properties":{"x-a":{"type":"string"}},"patternProperties":{"^x-":{"enum":["yes"]}}}""", """{"x-a":"yes","y":1}""", """{"x-a":"no"}""", "values.x-a")]
    [InlineData("""{"type":"object","patternProperties":{"^x-":{"type":"string"},"-b$":{"enum":["yes"]}},"additionalProperties":{"type":"integer"}}""", """{"x-b":"yes","y":1}""", """{"x-b":"no"}""", "values.x-b")]
    [InlineData("""{"type":"object","patternProperties":{"^(a+)+$":{}}}""", """{"b":1}""", """{"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!":1}""", "props")]
    [InlineData("""{"$ref":"#/$defs/nothing"}""", null, "1", "values")]
    [InlineData("""{"anyOf":[{"anyOf":[{"anyOf":[{"anyOf":[{"anyOf":[{"anyOf":[{"anyOf":[{"anyOf":[{"anyOf":[{"enum":["yes"]}]}]}]}]}]}]}]}]}]}""", "\"yes\"", "\"no\"", "values")]
    [InlineData("""{"$ref":"#/$defs/loop"}""", null, "1", "props")]
    public async Task Forbidden_value_and_a_limit_of_the_check_are_issues(string schema, string? accepted, string rejected, string field)
    {
        var catalog = Tags(schema, more: ""","$defs":{"nothing":false,"loop":{"$ref":"#/$defs/loop"}}""");

        var result = await catalog.ValidateWidgetAsync("tags", Parse($$"""{"values":{{rejected}}}"""), Ct);

        Assert.False(result.Accepted);
        Assert.Equal(field, Assert.Single(result.Issues).Field);
        Assert.True(accepted is null || (await catalog.ValidateWidgetAsync("tags", Parse($$"""{"values":{{accepted}}}"""), Ct)).Accepted);
    }

    /// <summary>Every alternative checks the same child again, so without a common limit the work grows ten times with each level.</summary>
    [Fact]
    public async Task Alternatives_that_nothing_tells_apart_have_one_limit_of_work()
    {
        var alternatives = string.Join(",", "abcdefghij".Select(label =>
            """{"type":"object","required":["child"],"properties":{"child":{"$ref":"#/$defs/N"},"label":{"enum":["?"]}}}""".Replace('?', label)));
        var catalog = Tags("""{"$ref":"#/$defs/N"}""", more: ",\"$defs\":{\"N\":{\"anyOf\":[" + alternatives + "]}}");
        var value = string.Concat(Enumerable.Repeat("{\"child\":", 7)) + "{}" + new string('}', 7);

        var result = await Task.Run(() => catalog.ValidateWidgetAsync("tags", Parse($$"""{"values":{{value}}}"""), Ct).AsTask(), Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.False(result.Accepted);
        Assert.Contains(result.Issues, i => i.Message.Contains("too complex", StringComparison.Ordinal) || i.Message.Contains("zbyt złożone", StringComparison.Ordinal));
    }

    /// <summary>The largest table that the default limits allow, and a much larger one of an application with higher limits.</summary>
    [Theory]
    [InlineData(50, 64)]
    [InlineData(2000, 60)]
    public async Task Large_table_stays_far_from_the_limit_of_work(int rows, int columns)
    {
        var row = "{" + string.Join(",", Enumerable.Range(0, columns).Select(i => $"\"{i}\":1")) + "}";
        var catalog = Tags("""{"type":"array","items":{"$ref":"#/$defs/row"}}""", new UiWidgetLimits { MaxCollectionItems = rows, MaxObjectProperties = columns },
            more: ""","$defs":{"cell":{"anyOf":[{"type":"string"},{"type":"null"},{"type":"number"}]},"row":{"type":"object","additionalProperties":{"$ref":"#/$defs/cell"}}}""");

        var result = await catalog.ValidateWidgetAsync("tags", Parse("{\"values\":[" + string.Join(",", Enumerable.Repeat(row, rows)) + "]}"), Ct);

        Assert.True(result.Accepted, string.Join("; ", result.Issues.Select(i => i.Message)));
    }

    [Fact]
    public async Task Alternatives_that_do_not_match_use_no_limits_and_leave_no_texts()
    {
        UiTextModerationContext? last = null;
        const string schema = """
            {"anyOf":[
              {"type":"array","items":{"type":"string","enum":["a","b"]}},
              {"type":"array","items":{"type":"string","enum":["b","c"]}},
              {"type":"array","items":{"type":"string","enum":["a","b","c"]}}
            ]}
            """;
        var catalog = Tags(schema, new UiWidgetLimits { MaxTotalStrings = 3 }, moderator: (context, _) =>
        {
            last = context;
            return ValueTask.FromResult(UiTextModerationDecision.Allow);
        });

        var result = await catalog.ValidateWidgetAsync("tags", Parse("""{"values":["a","b","c"]}"""), Ct);

        Assert.True(result.Accepted, string.Join("; ", result.Issues.Select(i => i.Message)));
        Assert.Empty(result.Issues);
        Assert.Equal(["a", "b", "c"], last!.Fields.Select(f => f.Text));
        Assert.False((await catalog.ValidateWidgetAsync("tags", Parse("""{"values":["a","b","c","a"]}"""), Ct)).Accepted);
    }

    /// <summary>A name counts as text of the model unless the schema declares it in this place; a dotted key must not pass for a nested field.</summary>
    [Fact]
    public async Task Key_outside_the_matching_alternative_goes_to_moderation()
    {
        UiTextModerationContext? last = null;
        var catalog = new UiCatalog(textModerator: (context, _) =>
        {
            last = context;
            return ValueTask.FromResult(UiTextModerationDecision.Allow);
        });
        catalog.Register("block", "Block.", UiCatalogTestJsonContext.Default.BlockProps, schemaOverride: Parse("""
            {"type":"object","required":["content"],"properties":{"content":{"anyOf":[
              {"type":"object","required":["kind"],"properties":{"kind":{"const":"text"},"insult":{"type":"string"}}},
              {"type":"object","required":["kind"],"properties":{"kind":{"const":"photo"}}}
            ]}}}
            """));

        Assert.True((await catalog.ValidateWidgetAsync("block", Parse("""{"content":{"kind":"photo","insult":"x"},"content.kind":1}"""), Ct)).Accepted);
        Assert.Equal(["photo", "x", "insult", "content.kind"], last!.Fields.Select(f => f.Text));
    }

    [Fact]
    public async Task Polymorphic_parameters_are_accepted_and_checked()
    {
        var catalog = new UiCatalog();
        catalog.Register("shape", "Shape.", UiCatalogTestJsonContext.Default.ShapeProps);

        var ok = await catalog.ValidateWidgetAsync("shape", Parse("""{"$type":"circle","radius":2}"""), Ct);
        Assert.True(ok.Accepted, string.Join("; ", ok.Issues.Select(i => i.Message)));
        var last = await catalog.ValidateWidgetAsync("shape", Parse("""{"radius":2,"$type":"circle"}"""), Ct);
        Assert.True(last.Accepted, string.Join("; ", last.Issues.Select(i => i.Message)));
        var rejected = await catalog.ValidateWidgetAsync("shape", Parse("""{"$type":"circle","radius":"big"}"""), Ct);
        Assert.Equal("radius", Assert.Single(rejected.Issues).Field);
    }

    /// <summary>The application may change the metadata of one type; options created from its own do not know that change.</summary>
    [Fact]
    public async Task Changed_metadata_of_the_props_stays_the_contract_of_the_widget()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, TypeInfoResolver = UiCatalogTestJsonContext.Default };
        var info = (JsonTypeInfo<HintCardProps>)options.GetTypeInfo(typeof(HintCardProps));
        info.Properties.Single(p => p.Name == "title").Name = "heading";
        var catalog = new UiCatalog();
        catalog.Register("card", "Card.", info);

        var result = await catalog.ValidateWidgetAsync("card", Parse("""{"heading":"A","hint":null}"""), Ct);

        Assert.True(result.Accepted, string.Join("; ", result.Issues.Select(i => i.Message)));
        Assert.Equal("A", result.Envelope.Props!.Value.GetProperty("heading").GetString());
    }

    [Theory]
    [InlineData("card", "show_card")]
    [InlineData("show_card", "card")]
    public void Widget_name_equal_to_the_tool_name_of_another_widget_is_rejected(string first, string second)
    {
        var catalog = new UiCatalog(toolPrefix: "show_");
        catalog.Register(first, "First.", UiCatalogTestJsonContext.Default.HintCardProps);
        var error = Assert.Throws<InvalidOperationException>(() => catalog.Register(second, "Second.", UiCatalogTestJsonContext.Default.HintCardProps));
        Assert.Contains("clashes with widget", error.Message, StringComparison.Ordinal);
        Assert.Equal(first, Assert.Single(catalog.Widgets).Name);
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}

internal sealed record QuizOptionProps(string Label, string? MisconceptionId);

internal sealed record MiniQuizWidgetProps(string Question, QuizOptionProps[] Options, int CorrectIndex);

internal sealed record NumberLineProps(double Min, double Max, double Step);

internal sealed record HintCardProps(string Title, QuizOptionProps? Hint);

internal sealed record ChartProps(Dictionary<string, int> Series);

internal sealed record TableProps(List<Dictionary<string, string>> Rows);

internal sealed record TagsProps(JsonElement Values);

internal sealed record BlockProps(JsonElement Content);

[JsonPolymorphic]
[JsonDerivedType(typeof(CircleProps), "circle")]
[JsonDerivedType(typeof(SquareProps), "square")]
internal abstract record ShapeProps;

internal sealed record CircleProps(double Radius) : ShapeProps;

internal sealed record SquareProps(double Side) : ShapeProps;

internal sealed record PercentProps
{
    [JsonConstructor]
    public PercentProps(int percent)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(percent, 100);
        Percent = percent;
    }

    public int Percent { get; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ChartProps))]
[JsonSerializable(typeof(TableProps))]
[JsonSerializable(typeof(TagsProps))]
[JsonSerializable(typeof(BlockProps))]
[JsonSerializable(typeof(ShapeProps))]
[JsonSerializable(typeof(PercentProps))]
[JsonSerializable(typeof(QuizOptionProps))]
[JsonSerializable(typeof(MiniQuizWidgetProps))]
[JsonSerializable(typeof(NumberLineProps))]
[JsonSerializable(typeof(HintCardProps))]
internal sealed partial class UiCatalogTestJsonContext : JsonSerializerContext;
