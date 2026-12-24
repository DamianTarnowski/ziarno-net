#if NET11_0_OR_GREATER
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Ziarno.Providers;
using Ziarno.Tests.Unions;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// C# 15 unions in tools and structured output, without a model: the schema, reading arguments by the "case" field, writing the result,
/// the STJ classifier and the structured output plan.
/// </summary>
public sealed class UnionToolTests
{
    private static AIFunctionArguments Args(string json)
    {
        using var document = JsonDocument.Parse(json);
        return new AIFunctionArguments(document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone()));
    }

    /// <summary>Case names from <c>"case": {"enum": [...]}</c> in the whole schema subtree.</summary>
    private static IEnumerable<string> CaseNames(JsonElement schema)
    {
        if (schema.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in schema.EnumerateObject())
            {
                if (property.Name == "properties" && property.Value.ValueKind == JsonValueKind.Object
                    && property.Value.TryGetProperty("case", out var discriminator) && discriminator.TryGetProperty("enum", out var names))
                {
                    yield return names[0].GetString()!;
                }

                foreach (var name in CaseNames(property.Value))
                {
                    yield return name;
                }
            }
        }
        else if (schema.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in schema.EnumerateArray())
            {
                foreach (var name in CaseNames(item))
                {
                    yield return name;
                }
            }
        }
    }

    private static async Task<string?> Call(AIFunction tool, string json)
    {
        var result = await tool.InvokeAsync(Args(json), TestContext.Current.CancellationToken);
        return result switch
        {
            null => null,
            JsonElement element => element.GetRawText(),
            _ => result.ToString(),
        };
    }

    [Fact]
    public async Task Plain_STJ_and_AIFunctionFactory_do_not_recognize_the_case_of_a_union_with_several_object_cases()
    {
        // STJ with a source-generated context: written without a discriminator, ambiguous when read (the built-in classifier looks only at the token kind).
        var info = (JsonTypeInfo<ZrodloCeny>)UnieJson.Default.GetTypeInfo(typeof(ZrodloCeny))!;
        Assert.Equal(JsonTypeInfoKind.Union, info.Kind);
        Assert.Null(info.TypeClassifier);
        Assert.Equal("""{"nazwa":"Cennik A","wersja":"2026"}""", JsonSerializer.Serialize((ZrodloCeny)new Cennik("Cennik A", "2026"), info));
        var ambiguous = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"case":"Cennik","nazwa":"A","wersja":"1"}""", info));
        Assert.Contains("ambiguous", ambiguous.Message, StringComparison.Ordinal);

        // The reflection-based MEAI factory: an anyOf schema without a discriminator field, and the call fails on the same ambiguity.
        var function = AIFunctionFactory.Create((ZrodloCeny zrodlo) => NarzedziaZUniami.Nazwa(zrodlo), "wycen");
        var alternatives = function.JsonSchema.GetProperty("properties").GetProperty("zrodlo").GetProperty("anyOf");
        Assert.Equal(3, alternatives.GetArrayLength());
        Assert.All(alternatives.EnumerateArray(), a => Assert.False(a.GetProperty("properties").TryGetProperty("case", out _)));
        await Assert.ThrowsAnyAsync<Exception>(async () => await function.InvokeAsync(Args("""{"zrodlo":{"case":"Cennik","name":"A","version":"1"}}"""), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Schema_of_a_union_argument_has_cases_with_a_case_field_and_passes_OpenAI_and_Anthropic_strict()
    {
        var schema = NarzedziaZUniami.WycenTool().JsonSchema;
        var zrodlo = schema.GetProperty("properties").GetProperty("zrodlo");
        Assert.Equal("Źródło ceny pozycji", zrodlo.GetProperty("description").GetString());
        var alternatives = zrodlo.GetProperty("anyOf").EnumerateArray().ToList();
        Assert.Equal(["OfertaDostawcy", "Cennik", "Zalozenie"], alternatives.Select(a => a.GetProperty("properties").GetProperty("case").GetProperty("enum")[0].GetString()));
        Assert.All(alternatives, a => Assert.Equal("case", a.GetProperty("required")[0].GetString()));
        Assert.Equal("""{"type":"object","properties":{"case":{"type":"string","enum":["OfertaDostawcy"]},"dostawca":{"description":"Nazwa dostawcy","type":"string"},"cena":{"type":"number"},"wazneDo":{"type":"string","format":"date"}},"required":["case","dostawca","cena","wazneDo"]}""".Replace("wazneDo", "waznaDo", StringComparison.Ordinal),
            alternatives[0].GetRawText());

        var openAi = StrictSchema.TryCreate(schema, requireAll: true);
        Assert.NotNull(openAi);
        var branch = openAi["properties"]!["zrodlo"]!["anyOf"]![1]!;
        Assert.False(branch["additionalProperties"]!.GetValue<bool>());
        Assert.Equal(["case", "nazwa", "wersja"], branch["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.NotNull(StrictSchema.TryCreate(schema, requireAll: false, new HashSet<string> { "minimum" }, allowRecursion: false));

        // A record with a union in a field, a nullable union and a list of unions also work in strict mode.
        var pozycja = NarzedziaZUniami.DodajPozycjeTool().JsonSchema;
        Assert.NotNull(StrictSchema.TryCreate(pozycja, requireAll: true));
        Assert.NotNull(StrictSchema.TryCreate(pozycja, requireAll: false, null, allowRecursion: false));
        var alternatywa = pozycja.GetProperty("properties").GetProperty("pozycja").GetProperty("properties").GetProperty("alternatywa").GetProperty("anyOf");
        Assert.Equal("null", alternatywa[3].GetProperty("type").GetString());
        Assert.Equal(3, pozycja.GetProperty("properties").GetProperty("inne").GetProperty("items").GetProperty("anyOf").GetArrayLength());
    }

    [Fact]
    public async Task Union_argument_selects_the_case_by_the_case_field_and_the_result_starts_with_a_case_field()
    {
        var tool = NarzedziaZUniami.WycenTool();
        Assert.Equal("""{"case":"Kwota","wartosc":24.6,"waluta":"PLN"}""",
            await Call(tool, """{"zrodlo":{"case":"OfertaDostawcy","dostawca":"ACME","cena":12.3,"waznaDo":"2026-12-31"},"ilosc":2}"""));
        Assert.Equal("""{"case":"Kwota","wartosc":15,"waluta":"PLN"}""",
            await Call(tool, """{"zrodlo":{"Case":"zalozenie","opis":"bez oferty","minimum":10,"maksimum":20}}"""));

        // Odmowa has its own Case property; the result has a single "case" field, at the beginning.
        Assert.Equal("""{"case":"Odmowa","powody":["Cennik B 1 nie ma tej pozycji."]}""",
            await Call(tool, """{"zrodlo":{"case":"Cennik","nazwa":"B","wersja":"1"}}"""));

        // An object sent as JSON text (models sometimes do this) is accepted too.
        Assert.Equal("""{"case":"Odmowa","powody":["Cennik C 2 nie ma tej pozycji."]}""",
            await Call(tool, """{"zrodlo":"{\"case\":\"Cennik\",\"nazwa\":\"C\",\"wersja\":\"2\"}"}"""));
    }

    [Fact]
    public async Task Missing_case_field_with_several_cases_and_an_unknown_case_give_a_readable_argument_error()
    {
        var tool = NarzedziaZUniami.WycenTool();
        var missing = await Assert.ThrowsAsync<ArgumentException>(async () => await Call(tool, """{"zrodlo":{"nazwa":"B","wersja":"1"}}"""));
        Assert.Contains("the \"case\" field is missing", missing.Message, StringComparison.Ordinal);
        Assert.Contains("OfertaDostawcy, Cennik, Zalozenie", missing.Message, StringComparison.Ordinal);

        var unknown = await Assert.ThrowsAsync<ArgumentException>(async () => await Call(tool, """{"zrodlo":{"case":"Faktura","nazwa":"B"}}"""));
        Assert.Contains("the \"case\" field names none of the cases; allowed: OfertaDostawcy, Cennik, Zalozenie", unknown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Faktura", unknown.Message, StringComparison.Ordinal);   // a value of the model may be private

        var number = await Assert.ThrowsAsync<ArgumentException>(async () => await Call(tool, """{"zrodlo":5}"""));
        Assert.Contains("does not match any case", number.Message, StringComparison.Ordinal);

        await Assert.ThrowsAsync<ArgumentException>(async () => await Call(tool, """{"zrodlo":null}"""));
    }

    [Theory]
    [InlineData("wycen", """{"zrodlo":{"case":"Cennik","nazwa":"B"}}""", "wersja")]
    [InlineData("wycen", """{"zrodlo":{"case":"cennik","nazwa":null,"wersja":"1"}}""", "nazwa")]
    [InlineData("dodaj_pozycje", """{"pozycja":{"nazwa":"Kabel","ilosc":3,"zrodlo":{"case":"Cennik","nazwa":"A"}}}""", "wersja")]
    [InlineData("dodaj_pozycje", """{"pozycja":{"nazwa":"Kabel","ilosc":3}}""", "zrodlo")]
    public async Task Missing_or_null_field_of_a_case_is_an_argument_error_in_the_preflight_and_in_the_call(string name, string json, string field)
    {
        var tool = NarzedziaZUniami.ZiarnoTools().Single(t => t.Name == name);

        Assert.False(tool.PreflightArguments(Args(json)));
        var error = await Assert.ThrowsAsync<ArgumentException>(async () => await Call(tool, json));
        Assert.Contains(field, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_case_that_looks_like_JSON_passes_the_preflight() =>
        Assert.NotEqual(false, NarzedziaZUniami.OpiszTool().PreflightArguments(Args("""{"wartosc":"{\"a\":1}"}""")));

    [Fact]
    public async Task Union_of_simple_cases_is_resolved_by_value_kind_and_works_as_nullable()
    {
        var tool = NarzedziaZUniami.OpiszTool();
        Assert.Equal("14", await Call(tool, """{"wartosc":7}"""));
        Assert.Equal("ABC", await Call(tool, """{"wartosc":"abc"}"""));
        Assert.Equal("ABC+", await Call(tool, """{"wartosc":"abc","druga":3}"""));
        Assert.Equal("ABC", await Call(tool, """{"wartosc":"abc","druga":null}"""));
        // A union with a text case: a string that looks like JSON stays a string (no attempt to read an object from the text).
        Assert.Equal("{\"A\":1}", await Call(tool, """{"wartosc":"{\"a\":1}"}"""));
        var schema = tool.JsonSchema.GetProperty("properties");
        Assert.Equal("""{"anyOf":[{"type":"integer"},{"type":"string"}]}""", schema.GetProperty("wartosc").GetRawText());
        Assert.Equal("""{"anyOf":[{"type":"integer"},{"type":"string"},{"type":"null"}],"default":null}""", schema.GetProperty("druga").GetRawText());
    }

    [Fact]
    public async Task Union_with_a_union_as_a_case_is_flattened_in_both_directions()
    {
        var tool = NarzedziaZUniami.PowtorzTool();
        Assert.Equal(["OfertaDostawcy", "Cennik", "Zalozenie", "Odmowa"], tool.JsonSchema.GetProperty("properties").GetProperty("wartosc").GetProperty("anyOf")
            .EnumerateArray().Select(a => a.GetProperty("properties").GetProperty("case").GetProperty("enum")[0].GetString()));
        Assert.Equal("""{"case":"Cennik","nazwa":"A","wersja":"1"}""", await Call(tool, """{"wartosc":{"case":"Cennik","nazwa":"A","wersja":"1"}}"""));
        Assert.Equal("""{"case":"Odmowa","powody":["x"]}""", await Call(tool, """{"wartosc":{"case":"Odmowa","powody":["x"]}}"""));
    }

    [Fact]
    public async Task Union_with_an_array_an_enum_and_a_bool()
    {
        var tool = NarzedziaZUniami.PowtorzWartosciTool();
        Assert.Equal("[1,2]", await Call(tool, """{"wartosc":[1,2]}"""));
        Assert.Equal("Metr", await Call(tool, """{"wartosc":"metr"}"""));
        Assert.Equal("true", await Call(tool, """{"wartosc":true}"""));
        Assert.Equal("""{"anyOf":[{"type":"array","items":{"type":"integer"}},{"type":"string","enum":["Sztuka","Metr"]},{"type":"boolean"}]}""",
            tool.JsonSchema.GetProperty("properties").GetProperty("wartosc").GetRawText());
    }

    [Fact]
    public async Task Empty_union_and_missing_result_are_null()
    {
        Assert.Null(await Call(NarzedziaZUniami.PustaTool(), "{}"));
        Assert.Null(await Call(NarzedziaZUniami.MozeBezWynikuTool(), """{"jest":false}"""));
        Assert.Equal("""{"case":"Kwota","wartosc":1,"waluta":"EUR"}""", await Call(NarzedziaZUniami.MozeBezWynikuTool(), """{"jest":true}"""));
    }

    [Fact]
    public async Task Union_in_a_record_field_and_a_list_of_unions_are_read_by_the_Ziarno_classifier_without_an_application_attribute()
    {
        var tool = NarzedziaZUniami.DodajPozycjeTool();
        Assert.Equal("cennik/oferta/2", await Call(tool, """
            {"pozycja":{"nazwa":"Kabel","ilosc":3,"zrodlo":{"case":"Cennik","nazwa":"A","wersja":"1"},
              "alternatywa":{"case":"OfertaDostawcy","dostawca":"B","cena":2,"waznaDo":"2026-12-31"}},
             "inne":[{"case":"Zalozenie","opis":"x","minimum":1,"maksimum":2},{"case":"Cennik","nazwa":"C","wersja":"2"}]}
            """));
        Assert.Equal("zalozenie/-/0", await Call(tool, """{"pozycja":{"nazwa":"Kabel","ilosc":3,"zrodlo":{"case":"Zalozenie","opis":"x","minimum":1,"maksimum":2},"alternatywa":null}}"""));
        await Assert.ThrowsAsync<ArgumentException>(async () => await Call(tool, """{"pozycja":{"nazwa":"Kabel","ilosc":3,"zrodlo":{"nazwa":"A","wersja":"1"}}}"""));
    }

    [Fact]
    public async Task Union_with_an_application_classifier_keeps_it_and_UnionCaseClassifier_works_in_STJ_in_both_directions()
    {
        Assert.Equal("cennik", await Call(NarzedziaZUniami.PozycjaKlasyfikatorTool(), """{"pozycja":{"nazwa":"x","zrodlo":{"case":"Cennik","nazwa":"A","wersja":"1"}}}"""));

        var info = UnieJson.Default.ZrodloZKlasyfikatorem;
        Assert.NotNull(info.TypeClassifier);
        Assert.IsType<Cennik>(JsonSerializer.Deserialize("""{"wersja":"1","CASE":"cennik","nazwa":"A"}""", info).Value);
        Assert.IsType<OfertaDostawcy>(JsonSerializer.Deserialize("""{"case":"OfertaDostawcy","dostawca":"A","cena":1,"waznaDo":"2026-01-01"}""", info).Value);
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize("""{"nazwa":"A","wersja":"1"}""", info));      // two object cases, no "case" field
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize("""{"case":"Faktura"}""", info));
        Assert.Equal("""{"nazwa":"A","wersja":"1"}""", JsonSerializer.Serialize((ZrodloZKlasyfikatorem)new Cennik("A", "1"), info));   // STJ output is unchanged
    }

    [Fact]
    public async Task Result_with_a_union_in_a_record_field_is_written_by_STJ_without_additions()
    {
        // Odmowa has its own Case property, Kwota does not. In a record field the application's STJ does the writing (Ziarno adds "case" only
        // to a union at the top level of the result).
        Assert.Equal("""{"nazwa":"Kabel","cena":{"case":"Odmowa","powody":["brak ceny"]}}""", await Call(NarzedziaZUniami.WycenaTool(), """{"odmowa":true}"""));
        Assert.Equal("""{"nazwa":"Kabel","cena":{"wartosc":10,"waluta":"PLN"}}""", await Call(NarzedziaZUniami.WycenaTool(), """{"odmowa":false}"""));
    }

    [Fact]
    public void Structured_output_type_without_unions_uses_the_regular_MEAI_path()
    {
        Assert.Null(UnionJson.ForStructuredOutput<Kwota>(UnieJson.Default.Options));
        Assert.Null(UnionJson.ForStructuredOutput<OfertaDostawcy>(UnieJson.Default.Options));
    }

    [Fact]
    public void Structured_output_union_in_a_field_has_a_schema_with_a_case_field_passes_strict_and_reads_the_cases()
    {
        var plan = UnionJson.ForStructuredOutput<PozycjaKosztorysu>(UnieJson.Default.Options);
        Assert.NotNull(plan);
        Assert.Same(plan, UnionJson.ForStructuredOutput<PozycjaKosztorysu>(UnieJson.Default.Options));
        var schema = plan.Format.Schema!.Value;
        Assert.Equal(ChatResponseFormat.ForJsonSchema<PozycjaKosztorysu>(UnieJson.Default.Options).SchemaName, plan.Format.SchemaName);
        Assert.False(schema.GetRawText().Contains("x-ziarno-union", StringComparison.Ordinal));
        var zrodlo = schema.GetProperty("properties").GetProperty("zrodlo");
        Assert.False(zrodlo.TryGetProperty("type", out _));
        Assert.Equal(["OfertaDostawcy", "Cennik", "Zalozenie"], zrodlo.GetProperty("anyOf").EnumerateArray()
            .Select(a => a.GetProperty("properties").GetProperty("case").GetProperty("enum")[0].GetString()));
        Assert.All(zrodlo.GetProperty("anyOf").EnumerateArray(), a =>
        {
            Assert.Equal("object", a.GetProperty("type").GetString());
            Assert.Equal("case", a.GetProperty("required")[0].GetString());
        });

        // The "ZrodloCeny?" field: the schema of a union with a null case, also with the "case" field.
        var alternatywa = schema.GetProperty("properties").GetProperty("alternatywa");
        TestContext.Current.TestOutputHelper?.WriteLine(alternatywa.GetRawText());
        Assert.Equal(["Cennik", "OfertaDostawcy", "Zalozenie"], CaseNames(alternatywa).Order(StringComparer.Ordinal));
        Assert.Contains("\"null\"", alternatywa.GetRawText(), StringComparison.Ordinal);

        Assert.NotNull(StrictSchema.TryCreate(schema, requireAll: true));
        Assert.NotNull(StrictSchema.TryCreate(schema, requireAll: false, null, allowRecursion: false));

        var info = (JsonTypeInfo<PozycjaKosztorysu>)plan.SerializerOptions.GetTypeInfo(typeof(PozycjaKosztorysu));
        var read = JsonSerializer.Deserialize("""{"nazwa":"Kabel","ilosc":2,"zrodlo":{"case":"Zalozenie","opis":"x","minimum":1,"maksimum":3},"alternatywa":null}""", info)!;
        Assert.IsType<Zalozenie>(read.Zrodlo.Value);
        Assert.Null(read.Alternatywa);
        // The same application options without the plan still cannot read the union (the plan does not change the application's contract).
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"nazwa":"Kabel","ilosc":2,"zrodlo":{"case":"Zalozenie","opis":"x","minimum":1,"maksimum":3}}""", UnieJson.Default.PozycjaKosztorysu));
    }

    [Fact]
    public void Union_is_read_also_with_options_that_refuse_unknown_fields()
    {
        var strict = new JsonSerializerOptions(UnieJson.Default.Options) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
        var plan = UnionJson.ForStructuredOutput<PozycjaKosztorysu>(strict)!;
        var info = (JsonTypeInfo<PozycjaKosztorysu>)plan.SerializerOptions.GetTypeInfo(typeof(PozycjaKosztorysu));

        var read = JsonSerializer.Deserialize("""{"nazwa":"Kabel","ilosc":2,"zrodlo":{"case":"Zalozenie","opis":"x","minimum":1,"maksimum":3},"alternatywa":null}""", info)!;

        Assert.IsType<Zalozenie>(read.Zrodlo.Value);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"nazwa":"Kabel","ilosc":2,"zrodlo":{"case":"Zalozenie","opis":"x","minimum":1,"maksimum":3,"inne":1},"alternatywa":null}""", info));
        Assert.DoesNotContain("\"case\"", JsonSerializer.Serialize(new Zalozenie("x", 1, 3), plan.SerializerOptions.GetTypeInfo(typeof(Zalozenie))), StringComparison.Ordinal);
    }

    /// <summary>The classifier finds the case without regard to letter case, so the check of missing fields has to find it the same way.</summary>
    [Theory]
    [InlineData("case", "Zalozenie")]
    [InlineData("Case", "zalozenie")]
    public void Missing_field_of_a_union_case_is_named_whatever_the_letter_case_of_the_case_field(string field, string name)
    {
        var options = UnieJson.Default.Options;
        var plan = UnionJson.ForStructuredOutput<PozycjaKosztorysu>(options);
        string? Mismatch(string source) => Ziarno.Extraction.StructuredOutputs.Mismatch<PozycjaKosztorysu>(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, $$"""{"nazwa":"Kabel","ilosc":2,"zrodlo":{"{{field}}":"{{name}}",{{source}}},"alternatywa":null}""")), options, plan);

        Assert.Null(Mismatch("""
            "opis":"x","minimum":1,"maksimum":3
            """));
        Assert.Equal("zrodlo.maksimum is missing", Mismatch("""
            "opis":"x","minimum":1
            """));

        // Of two such fields the classifier takes the first one.
        Assert.Equal("zrodlo.maksimum is missing", Mismatch("""
            "opis":"x","minimum":1,"CASE":"Cennik"
            """));
    }

    [Fact]
    public void Structured_output_of_a_union_with_a_dictionary_or_under_a_list_throws_a_described_exception_before_the_model_call()
    {
        var error = Assert.Throws<NotSupportedException>(() => UnionJson.ForStructuredOutput<RekordZeSlownikiem>(UnieJson.Default.Options));
        Assert.Contains("dictionary", error.Message, StringComparison.Ordinal);
        Assert.Contains("DTO", error.Message, StringComparison.Ordinal);

        var discriminator = Assert.Throws<NotSupportedException>(() => UnionJson.ForStructuredOutput<ZPoleceniem>(UnieJson.Default.Options));
        Assert.Contains("discriminator", discriminator.Message, StringComparison.Ordinal);

        // A list as the root: MEAI wraps it in "data" in its own way, so a clear error replaces the silent regular path (no "case", exception on read).
        var list = Assert.Throws<NotSupportedException>(() => UnionJson.ForStructuredOutput<List<PozycjaKosztorysu>>(UnieJson.Default.Options));
        Assert.Contains("Wrap it in a record", list.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Enum_yields_to_the_numeric_case_in_the_classifier_and_the_plan()
    {
        var plan = UnionJson.ForStructuredOutput<ZJednostka>(UnieJson.Default.Options);
        Assert.NotNull(plan);
        var info = (JsonTypeInfo<ZJednostka>)plan.SerializerOptions.GetTypeInfo(typeof(ZJednostka));
        Assert.Equal(5, Assert.IsType<int>(JsonSerializer.Deserialize("""{"w":5}""", info)!.W.Value));
    }
}
#endif
