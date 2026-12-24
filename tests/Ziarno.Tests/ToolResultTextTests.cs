using System.Text.Json;
using System.Text.Json.Nodes;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>Tool results for the model without \uXXXX escapes for Polish letters.</summary>
public sealed class ToolResultTextTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Result_serialized_with_Web_options_comes_back_with_literal_Polish_letters()
    {
        // Like AIFunctionFactory with application options: JsonSerializerDefaults.Web escapes non-ASCII letters.
        var element = JsonSerializer.SerializeToElement(new { uczen = "Zażółć gęślą jaźń", ocena = 5 }, Web);
        Assert.Contains("\\u017C", element.GetRawText(), StringComparison.Ordinal);   // input with an escape (ż)

        var text = ZiarnoJson.ToolResultToString(element);

        Assert.Equal("{\"uczen\":\"Zażółć gęślą jaźń\",\"ocena\":5}", text);
    }

    [Fact]
    public void Quotes_and_control_characters_still_give_valid_JSON()
    {
        var element = JsonSerializer.SerializeToElement(new { tekst = "Powiedział \"tak\"\nłódź <b>&</b>" }, Web);

        var text = ZiarnoJson.ToolResultToString(element);

        Assert.Equal("Powiedział \"tak\"\nłódź <b>&</b>", JsonDocument.Parse(text).RootElement.GetProperty("tekst").GetString());
        Assert.Contains("łódź", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u0", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Node_and_object_are_also_without_escapes()
    {
        var node = JsonNode.Parse("{\"miasto\":\"\\u0141\\u00F3d\\u017A\"}")!;

        Assert.Equal("{\"miasto\":\"Łódź\"}", ZiarnoJson.ToolResultToString(node));
        Assert.Contains("Kraków", ZiarnoJson.ToolResultToString(new Dictionary<string, string> { ["miasto"] = "Kraków" }), StringComparison.Ordinal);
    }

    /// <summary>
    /// The default options of Microsoft.Extensions.AI indent, with the line ending of the system: the same call would be a different text on
    /// Windows and on Linux, also in the keys of stored summaries.
    /// </summary>
    [Fact]
    public void Arguments_given_as_objects_are_written_without_indentation()
    {
        var json = Ziarno.Providers.ZiarnoJson.SerializeArguments(new Dictionary<string, object?>
        {
            ["ids"] = new[] { 1, 2 },
            ["filter"] = new Dictionary<string, object?> { ["city"] = "Kraków", ["open"] = true },
        });

        Assert.DoesNotContain('\n', json);
        Assert.DoesNotContain(' ', json);
        Assert.StartsWith("{\"ids\":[1,2],\"filter\":{", json, StringComparison.Ordinal);
    }
}
