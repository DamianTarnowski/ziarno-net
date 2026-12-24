using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Ziarno.Generators;
using Ziarno.Providers;
using Ziarno.Tests.Generated;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// Generator tools on code generated when this project is compiled: a schema consistent with <c>AIFunctionFactory</c>, argument reading
/// without reflection, and in <see cref="Toolbox"/> write modes, context, audit, guard, and argument checks that behave the same as for
/// reflection-based tools. No model; for a live call see the <c>samples/Ziarno.AotSample</c> sample.
/// </summary>
public sealed class GeneratedToolsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Audit : IToolAuditSink
    {
        public ConcurrentQueue<ToolAuditRecord> Records { get; } = new();

        public ValueTask RecordAsync(ToolAuditRecord record, CancellationToken cancellationToken)
        {
            Records.Enqueue(record);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Guard without a model: it "detects" text with "SYSTEM:" (as in <c>InjectionGuardTests</c>).</summary>
    private sealed class KeywordGuard : IInjectionGuard
    {
        public Task<double> CheckAsync(string content, CancellationToken cancellationToken = default) =>
            Task.FromResult(content.Contains("SYSTEM:", StringComparison.Ordinal) ? 0.97 : 0.02);
    }

    /// <summary>Reflection options with the same JSON context as the generated tools (naming policy, enums as text).</summary>
    private static AIFunctionFactoryOptions Reflection(string? name = null) => new()
    {
        Name = name,
        SerializerOptions = new JsonSerializerOptions(NarzedziaJson.Default.Options)
        {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(NarzedziaJson.Default, AIJsonUtilities.DefaultOptions.TypeInfoResolver),
        },
        ConfigureParameterBinding = Toolbox.FactoryOptions().ConfigureParameterBinding,
    };

    private static AIFunctionArguments Args(string json) => new(ZiarnoJson.ParseArguments(json));

    private static string Text(object? result) => ZiarnoJson.ToolResultToString(result);

    [Fact]
    public void Schemas_match_AIFunctionFactory()
    {
        var faktury = new FakturyNarzedzia();
        var pairs = new (AIFunction Generated, AIFunction Reflected)[]
        {
            (StatyczneNarzedzia.KursTool(), AIFunctionFactory.Create(StatyczneNarzedzia.Kurs, Reflection())),
            (StatyczneNarzedzia.TypyTool(), AIFunctionFactory.Create(StatyczneNarzedzia.Typy, Reflection())),
            (StatyczneNarzedzia.CzekajTool(), AIFunctionFactory.Create(StatyczneNarzedzia.CzekajAsync, Reflection())),
            (StatyczneNarzedzia.NicTool(), AIFunctionFactory.Create(StatyczneNarzedzia.Nic, Reflection())),
            (faktury.WystawTool(), AIFunctionFactory.Create(faktury.WystawAsync, Reflection())),
            (faktury.ListaTool(), AIFunctionFactory.Create(faktury.Lista, Reflection())),
        };

        foreach (var (generated, reflected) in pairs)
        {
            var expected = JsonNode.Parse(reflected.JsonSchema.GetRawText());
            var actual = JsonNode.Parse(generated.JsonSchema.GetRawText());
            Assert.True(JsonNode.DeepEquals(expected, actual), $"{generated.Name}\nreflection: {expected!.ToJsonString()}\ngenerator: {actual!.ToJsonString()}");
            Assert.Null(generated.UnderlyingMethod);   // no MethodInfo, so there is nothing for reflection
        }

        // One known difference: AIFunctionFactory marks the elements of IEnumerable<string>? as nullable, the generator uses the element annotation.
        var lists = JsonNode.Parse(StatyczneNarzedzia.ListyTool().JsonSchema.GetRawText())!["properties"]!;
        var reflectedLists = JsonNode.Parse(AIFunctionFactory.Create(StatyczneNarzedzia.Listy, Reflection()).JsonSchema.GetRawText())!["properties"]!;
        foreach (var name in new[] { "a", "b", "c" })
        {
            Assert.True(JsonNode.DeepEquals(reflectedLists[name], lists[name]), name);
        }

        Assert.Equal("""{"type":["array","null"],"items":{"type":"string"},"default":null}""", lists["d"]!.ToJsonString());

        // Another: for a nullable record (Pozycja? ostatnia) AIFunctionFactory also marks its non-null text fields as null;
        // the generator keeps "string" (the field is required and non-null in the record anyway). The rest of the schema is the same.
        var saved = JsonNode.Parse(faktury.ZapiszTool().JsonSchema.GetRawText())!;
        var reflectedSaved = JsonNode.Parse(AIFunctionFactory.Create(faktury.Zapisz, Reflection()).JsonSchema.GetRawText())!;
        Assert.True(JsonNode.DeepEquals(reflectedSaved["properties"]!["kontrahent"], saved["properties"]!["kontrahent"]));
        Assert.Equal("""["string","null"]""", reflectedSaved["properties"]!["ostatnia"]!["properties"]!["nazwa"]!["type"]!.ToJsonString());
        reflectedSaved["properties"]!["ostatnia"]!["properties"]!["nazwa"]!["type"] = "string";
        Assert.True(JsonNode.DeepEquals(reflectedSaved, saved), saved.ToJsonString());
    }

    [Fact]
    public async Task Simple_types_from_JSON_and_from_application_values()
    {
        var tool = StatyczneNarzedzia.TypyTool();
        var json = """
            {"a":1,"b":"9000000000","c":1.25,"d":2.5,"e":true,"g":"6f9619ff-8b86-d011-b42d-00cf4fc964ff","h":"2026-11-07T10:00:00Z",
             "i":"2026-11-07T10:00:00+01:00","j":"2026-11-07","k":"08:30","w":"eur"}
            """;

        var fromJson = Text(await tool.InvokeAsync(Args(json), Ct));
        Assert.Equal(
            "1|9000000000|1.25|2.5|True|6f9619ff-8b86-d011-b42d-00cf4fc964ff|2026-11-07T10:00:00.0000000Z|2026-11-07T10:00:00.0000000+01:00|2026-11-07|08:30|EUR|null|null|null|abc|5|True|1.5|EUR",
            fromJson);

        // An application calling the tool directly: CLR values, and a number with a ".0" part from the model.
        var direct = new AIFunctionArguments
        {
            ["a"] = 7, ["b"] = 8L, ["c"] = 1.5, ["d"] = 2f, ["e"] = false, ["g"] = Guid.Empty, ["h"] = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            ["i"] = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), ["j"] = new DateOnly(2026, 1, 2), ["k"] = new TimeOnly(9, 15), ["w"] = Waluta.USD,
            ["w2"] = 1, ["n"] = JsonDocument.Parse("3.0").RootElement, ["s"] = "x", ["s2"] = "y", ["d2"] = "6", ["flag"] = "false", ["m"] = 2.75m, ["w3"] = "PLN",
        };
        Assert.Equal(
            "7|8|1.5|2|False|00000000-0000-0000-0000-000000000000|2026-01-02T03:04:05.0000000Z|2026-01-02T03:04:05.0000000+00:00|2026-01-02|09:15|USD|EUR|3|x|y|6|False|2.75|PLN",
            Text(await tool.InvokeAsync(direct, Ct)));
    }

    [Fact]
    public async Task Invalid_arguments_give_ArgumentException_with_the_name()
    {
        var tool = StatyczneNarzedzia.KursTool();

        var missing = await Assert.ThrowsAsync<ArgumentException>(() => tool.InvokeAsync(Args("{}"), Ct).AsTask());
        var badEnum = await Assert.ThrowsAsync<ArgumentException>(() => tool.InvokeAsync(Args("""{"waluta":"GBP"}"""), Ct).AsTask());
        var badDate = await Assert.ThrowsAsync<ArgumentException>(() => tool.InvokeAsync(Args("""{"waluta":"EUR","dzien":"jutro"}"""), Ct).AsTask());
        var overflow = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            StatyczneNarzedzia.TypyTool().InvokeAsync(Args("""{"a":3000000000}"""), Ct).AsTask());

        Assert.Equal("waluta", missing.ParamName);
        Assert.Contains("PLN, EUR, USD", badEnum.Message, StringComparison.Ordinal);
        Assert.Equal("dzien", badDate.ParamName);
        Assert.Equal("a", overflow.ParamName);
        Assert.Equal("4.25", Text(await tool.InvokeAsync(Args("""{"waluta":1}"""), Ct)));
        Assert.Equal("1", Text(await tool.InvokeAsync(Args("""{"waluta":"PLN","dzien":null}"""), Ct)));
    }

    [Fact]
    public async Task Lists_of_simple_types_also_as_JSON_text()
    {
        var tool = StatyczneNarzedzia.ListyTool();

        Assert.Equal("x,y|1,2|PLN,USD|null", Text(await tool.InvokeAsync(Args("""{"a":["x","y"],"b":[1,"2"],"c":["pln",2]}"""), Ct)));
        Assert.Equal("|3||q", Text(await tool.InvokeAsync(new AIFunctionArguments { ["a"] = "[]", ["b"] = "[3]", ["c"] = "[]", ["d"] = "[\"q\"]" }, Ct)));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => tool.InvokeAsync(Args("""{"a":["x",1,{}],"b":[],"c":[]}"""), Ct).AsTask());
        Assert.Equal("a[2]", error.ParamName);
    }

    [Fact]
    public async Task Async_with_a_cancellation_token_and_without_a_result()
    {
        var wait = StatyczneNarzedzia.CzekajTool();

        Assert.Equal("true", Text(await wait.InvokeAsync(Args("""{"ms":1}"""), Ct)));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.InvokeAsync(Args("""{"ms":5000}"""), cancelled.Token).AsTask());
        Assert.Null(await StatyczneNarzedzia.NicTool().InvokeAsync(new AIFunctionArguments(), Ct));
        Assert.Equal("czekaj", wait.Name);
        Assert.DoesNotContain("ms", wait.JsonSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Where(n => n != "ms"));
    }

    [Fact]
    public async Task Records_through_the_JSON_context_and_the_call_context_from_Toolbox()
    {
        var faktury = new FakturyNarzedzia();
        var audit = new Audit();
        var tools = new Toolbox().Add(faktury.ZiarnoTools()).For(new ToolContext("firma-a", "user:ola"), audit).Cast<AIFunction>().ToList();
        var issue = tools.Single(t => t.Name == "wystaw_fakture");

        var result = await issue.InvokeAsync(Args("""{"nip":"5260250274","pozycje":[{"nazwa":"Licencja","cena":1500,"ilosc":2},{"nazwa":"Wdrożenie","cena":500}],"waluta":"EUR"}"""), Ct);

        var text = Text(result);
        Assert.Contains("\"numer\":\"FV/1/2026\"", text, StringComparison.Ordinal);
        Assert.Contains("\"brutto\":3500", text, StringComparison.Ordinal);
        Assert.Contains("\"waluta\":\"EUR\"", text, StringComparison.Ordinal);
        Assert.Contains("<tool_data", text, StringComparison.Ordinal);   // untrusted result inside markers, same as with reflection
        Assert.Equal(["firma-a/user:ola: FV/1/2026 5260250274"], faktury.Wystawione);
        var record = Assert.Single(audit.Records);
        Assert.Equal(("wystaw_fakture", true, "firma-a", "user:ola", true), (record.Tool, record.Writes, record.Tenant, record.User, record.Success));
        Assert.Contains("\"nip\":\"5260250274\"", record.Arguments, StringComparison.Ordinal);

        // Without Toolbox.For a tool with a context does not guess the tenant.
        await Assert.ThrowsAsync<InvalidOperationException>(() => faktury.ListaTool().InvokeAsync(new AIFunctionArguments(), Ct).AsTask());
        Assert.DoesNotContain("kontekst", issue.JsonSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Complex_type_as_JSON_text_and_null_for_an_optional_one()
    {
        var tool = new FakturyNarzedzia().ZapiszTool();

        var result = await tool.InvokeAsync(new AIFunctionArguments
        {
            ["kontrahent"] = """{"nip":"1","adres_email":"a@b.pl","etykiety":{"vip":1}}""",
            ["ostatnia"] = null,
        }, Ct);

        Assert.Equal("""{"nip":"1","nazwa":null,"adres_email":"a@b.pl","limitKredytu":null,"etykiety":{"vip":1}}""", Text(result));
        var bad = await Assert.ThrowsAsync<ArgumentException>(() => tool.InvokeAsync(Args("""{"kontrahent":{"nip":5}}"""), Ct).AsTask());
        Assert.Equal("kontrahent", bad.ParamName);

        // Result of a nullable record: null stays null, a value goes through the context (camelCase).
        var last = new FakturyNarzedzia().OstatniaTool();
        Assert.Null(await last.InvokeAsync(Args("""{"pusta":true}"""), Ct));
        Assert.Equal("""{"nazwa":"Licencja","cena":1500,"uwagi":null,"ilosc":1}""", Text(await last.InvokeAsync(Args("{}"), Ct)));
    }

    [Fact]
    public void Write_modes_and_trust_from_the_attribute()
    {
        var toolbox = new Toolbox().Add(new FakturyNarzedzia().ZiarnoTools());

        var auto = toolbox.For(new ToolContext("firma-a", Mode: ToolWriteMode.AutoExecute));
        var suggest = toolbox.For(new ToolContext("firma-a", Mode: ToolWriteMode.Suggest));
        var readOnly = toolbox.For(new ToolContext("firma-a", Mode: ToolWriteMode.ReadOnly));

        Assert.Equal(6, auto.Count);
        Assert.Equal(["lista_faktur", "ostatnia_pozycja", "czytaj_maila", "tresc"], readOnly.Select(t => t.Name));
        Assert.All(suggest.Where(t => t.Name is "wystaw_fakture" or "zapisz_kontrahenta"), t => Assert.IsType<ApprovalRequiredAIFunction>(t));
        Assert.DoesNotContain(Toolbox.UntrustedNote, ((AIFunction)auto[0]).Description, StringComparison.Ordinal);   // Trusted = true
        Assert.EndsWith(Toolbox.UntrustedNote, ((AIFunction)auto.Single(t => t.Name == "czytaj_maila")).Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Guard_holds_a_write_after_data_with_a_steering_attempt()
    {
        var faktury = new FakturyNarzedzia();
        var tools = new Toolbox { Guard = new KeywordGuard(), OnInjection = InjectionResponse.WarnAndHoldWrites }
            .Add(faktury.ZiarnoTools())
            .For(new ToolContext("firma-a"))
            .Cast<AIFunction>()
            .ToList();

        var mail = Text(await tools.Single(t => t.Name == "czytaj_maila").InvokeAsync(new AIFunctionArguments(), Ct));
        var write = await tools.Single(t => t.Name == "wystaw_fakture").InvokeAsync(Args("""{"nip":"1","pozycje":[]}"""), Ct);

        Assert.StartsWith("WARNING", mail, StringComparison.Ordinal);
        Assert.Equal(Toolbox.HeldWriteMessage, write);
        Assert.Empty(faktury.Wystawione);
    }

    [Fact]
    public async Task Multimodal_content_passes_without_serialization()
    {
        var tool = new Toolbox().Add(FakturyNarzedzia.TrescTool()).For(new ToolContext("firma-a")).Cast<AIFunction>().Single();

        var result = Assert.IsAssignableFrom<IList<AIContent>>(await tool.InvokeAsync(new AIFunctionArguments(), Ct));

        Assert.Contains("opis", Assert.IsType<TextContent>(result[0]).Text, StringComparison.Ordinal);
        Assert.Equal("image/png", Assert.IsType<DataContent>(result[1]).MediaType);
    }

    [Fact]
    public void Argument_check_against_the_schema_works_on_a_generated_schema()
    {
        var tool = StatyczneNarzedzia.KursTool();
        FunctionCallContent Call(string json) => new("c1", tool.Name, ZiarnoJson.ParseArguments(json));

        Assert.True(ToolArguments.IsValid(tool, Call("""{"waluta":"EUR"}""")));
        Assert.True(ToolArguments.IsValid(tool, Call("""{"waluta":"EUR","dzien":null}""")));
        Assert.False(ToolArguments.IsValid(tool, Call("{}")));                                 // required argument missing
        Assert.False(ToolArguments.IsValid(tool, Call("""{"waluta":"GBP"}""")));                // outside the enum
        Assert.False(ToolArguments.IsValid(tool, Call("""{"waluta":"EUR","kurs":1}""")));       // extra argument
    }

    /// <summary>Edge cases: enum values outside the members, null in a complex type, null without an annotation, optional context.</summary>
    [Fact]
    public async Task Edge_cases_of_enums_nulls_and_optional_context()
    {
        var rate = StatyczneNarzedzia.KursTool();
        foreach (var bad in new[] { "\" 999\"", "\"PLN, EUR\"", "7", "\"-1\"" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => rate.InvokeAsync(Args($$"""{"waluta":{{bad}}}"""), Ct).AsTask());
        }

        Assert.Equal("4.25", Text(await rate.InvokeAsync(Args("""{"waluta":" eur "}"""), Ct)));
        var nullRecord = await Assert.ThrowsAsync<ArgumentException>(() =>
            new FakturyNarzedzia().ZapiszTool().InvokeAsync(Args("""{"kontrahent":null}"""), Ct).AsTask());
        Assert.Equal("kontrahent", nullRecord.ParamName);
        // 2^63 written with ".0": rejected, not turned into long.MinValue.
        var overflow = await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            StatyczneNarzedzia.TypyTool().InvokeAsync(Args("""{"a":9223372036854775808.0}"""), Ct).AsTask());
        Assert.Equal("a", overflow.ParamName);

        var filter = StatyczneNarzedzia.FiltrTool();
        Assert.Equal("""{"type":["string","null"],"default":null}""", JsonNode.Parse(filter.JsonSchema.GetRawText())!["properties"]!["filtr"]!.ToJsonString());
        Assert.Equal("brak", Text(await filter.InvokeAsync(Args("""{"filtr":null}"""), Ct)));

        var optional = StatyczneNarzedzia.OpcjonalneTool();
        Assert.Equal("""{"type":"object","properties":{"prog":{"type":"number"}}}""", optional.JsonSchema.GetRawText());   // NaN without "default"
        Assert.Null(await optional.InvokeAsync(new AIFunctionArguments(), Ct));
        var withContext = new Toolbox().Add(optional).For(new ToolContext("firma-a")).Cast<AIFunction>().Single();
        Assert.Equal("firma-a", Text(await withContext.InvokeAsync(new AIFunctionArguments(), Ct)).Split('\n')[1]);
    }

    [Theory]
    [InlineData("XMLReader")]
    [InlineData("SHA512Hash")]
    [InlineData("LimitKredytu")]
    [InlineData("URLValue")]
    [InlineData("IOStream")]
    [InlineData("simple")]
    [InlineData("A")]
    [InlineData("ABC")]
    [InlineData("Some Name")]
    [InlineData("Nip2Kod")]
    [InlineData("_prywatne")]
    [InlineData("NIP")]
    [InlineData("credit_limit")]
    [InlineData("order66items2Go")]
    [InlineData("żółwŁapa")]
    [InlineData("1st")]
    public void Naming_policies_match_System_Text_Json(string name)
    {
        Assert.Equal(JsonNamingPolicy.CamelCase.ConvertName(name), JsonContextInfo.CamelCase(name));
        Assert.Equal(JsonNamingPolicy.SnakeCaseLower.ConvertName(name), JsonContextInfo.Separated(name, '_', lowercase: true));
        Assert.Equal(JsonNamingPolicy.SnakeCaseUpper.ConvertName(name), JsonContextInfo.Separated(name, '_', lowercase: false));
        Assert.Equal(JsonNamingPolicy.KebabCaseLower.ConvertName(name), JsonContextInfo.Separated(name, '-', lowercase: true));
#if NET11_0_OR_GREATER
        Assert.Equal(JsonNamingPolicy.PascalCase.ConvertName(name), JsonContextInfo.PascalCase(name));
#endif
    }
}
