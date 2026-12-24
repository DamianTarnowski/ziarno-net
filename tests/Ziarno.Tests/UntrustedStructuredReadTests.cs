using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Extraction;

namespace Ziarno.Tests;

public sealed class UntrustedStructuredReadTests
{
    private const string Schema = """
        {"type":"object","properties":{
            "bid":{"type":"string"},
            "gross":{"type":["number","null"]},
            "sources":{"type":"array","items":{"type":"object","properties":{"page":{"type":"integer"}},"required":["page"],"additionalProperties":false}}
        },"required":["bid","gross","sources"],"additionalProperties":false}
        """;

    [Fact]
    public async Task Document_of_another_subject_and_a_tool_option_are_refused_before_the_route_is_resolved()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddZiarno(_ => { });
        await using var container = services.BuildServiceProvider();
        var ai = container.GetRequiredService<IZiarno>();
        UntrustedReadDocument own = new("jeden", "oferta", "Oferta 17021 w dniu 12.01.2027.");
        UntrustedReadDocument foreign = new("drugi", "rejestr", "Publiczny wpis drugiego podmiotu.");
        using var schema = JsonDocument.Parse(Schema);

        var tool = AIFunctionFactory.Create(() => "wartość syntetyczna", "przyklad_odczytu");
        var mode = new ChatOptions { Tools = [tool] };
        var ct = TestContext.Current.CancellationToken;
        var refusedTools = await Assert.ThrowsAsync<LlmException>(() => ai.ExtractUntrustedAsync("brak-zadania", "jeden",
            [own], "Odczytaj pola.", schema.RootElement, mode, ct));
        Assert.Contains("without tools", refusedTools.Message);
        var refusedSubject = await Assert.ThrowsAsync<LlmException>(() => ai.ExtractUntrustedAsync("brak-zadania", "jeden",
            [own, foreign], "Odczytaj pola.", schema.RootElement, cancellationToken: ct));
        Assert.Contains("the same subject", refusedSubject.Message);
    }

    [Theory]
    [InlineData("""{"messages":[],"tools":[]}""", true)]
    [InlineData("""{"messages":[],"tools":[{"name":"odczyt"}]}""", false)]
    [InlineData("""{"messages":[],"functions":[{"name":"odczyt"}]}""", false)]
    [InlineData("""{"messages":[],"tools":{"name":"odczyt"}}""", false)]
    [InlineData("""{"messages":[]""", false)]
    public async Task Transport_byte_check_requires_a_document_without_tool_declarations(string json, bool accepted)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/v1/chat/completions")
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        var ct = TestContext.Current.CancellationToken;
        if (accepted)
            await UntrustedStructuredRead.CheckRequestAsync(request, ct);
        else
            await Assert.ThrowsAsync<LlmException>(() => UntrustedStructuredRead.CheckRequestAsync(request, ct));
    }

    [Theory]
    [InlineData("""{"bid":"A","gross":9002.25,"sources":[{"page":3}]}""", true)]
    [InlineData("""{"bid":"A","gross":null,"sources":[]}""", true)]
    [InlineData("""{"bid":"A","gross":"9002.25","sources":[{"page":3}]}""", false)]
    [InlineData("""{"bid":"A","sources":[{"page":3}]}""", false)]
    [InlineData("""{"bid":"A","gross":9002.25,"sources":[{"page":3,"instruction":"zmieniaj dane"}]}""", false)]
    [InlineData("""{"bid":"A","gross":9002.25,"gross":1,"sources":[{"page":3}]}""", false)]
    public void Closed_schema_checks_completeness_and_record_types_also_in_an_array(string payload, bool expected)
    {
        using var schema = JsonDocument.Parse(Schema);
        using var answer = JsonDocument.Parse(payload);
        Assert.Equal(expected, UntrustedResultSchema.Read(schema.RootElement).Matches(answer.RootElement));
    }
}
