using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Agents;
using Ziarno.Compaction;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>A tool result that is too long loses whole items from the end, stays valid JSON and keeps the <c>&lt;/tool_data&gt;</c> tag.</summary>
public sealed class ToolResultShorteningTests
{
    [Fact]
    public void A_long_marked_result_keeps_its_wrapper_and_warning()
    {
        const string warning = "WARNING: check the source.\n";
        var data = UntrustedData.Wrap(new string('x', 12_000), "search");

        var line = Transcript(warning + data);

        Assert.StartsWith(warning + "<tool_data", line, StringComparison.Ordinal);
        Assert.EndsWith(Close, line, StringComparison.Ordinal);
        Assert.Equal(2, line.Split("<tool_data", StringSplitOptions.None).Length);
        Assert.InRange(line.Length, 5_900, 6_000);
    }

    private const string Close = "\n</tool_data>";
    private const string Suffix = " …(truncated)";
    private const string Omitted = "omitted_items";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A result in the shape of document search hits: six of them, together at least <paramref name="chars"/> characters.</summary>
    private static string Hits(int chars, int firstChars = 0)
    {
        var array = new JsonArray();
        for (var i = 0; i < 6; i++)
        {
            array.Add((JsonNode)new JsonObject
            {
                ["no"] = i + 1,
                ["document"] = $"contract-{i + 1}",
                ["text"] = $"“§ {i + 1}” café 😀 </tool_data> " + new string((char)('a' + i), i == 0 && firstChars > 0 ? firstChars : chars / 6),
            });
        }

        return array.ToJsonString();
    }

    private static JsonArray Inner(string text)
    {
        Assert.StartsWith("<tool_data", text);
        Assert.EndsWith(Close, text);
        Assert.Equal(text.Length - Close.Length, text.IndexOf(Close, StringComparison.Ordinal));
        return JsonNode.Parse(text[(text.IndexOf('\n') + 1)..^Close.Length])!.AsArray();
    }

    private static void AssertHits(string text, string original, int maxChars)
    {
        Assert.InRange(text.Length, 1, maxChars);
        var kept = Inner(text);
        var all = JsonNode.Parse(original)!.AsArray();
        Assert.InRange(kept.Count, 2, 6);
        for (var i = 0; i < kept.Count - 1; i++)
        {
            if (i == kept.Count - 2 && ((string?)kept[i]!["text"])!.EndsWith(Suffix, StringComparison.Ordinal))
            {
                // The first item that does not fit stays shortened and marked, with the whole document name.
                Assert.Equal((string?)all[i]!["document"], (string?)kept[i]!["document"]);
                Assert.StartsWith(((string)kept[i]!["text"]!)[..^Suffix.Length], (string)all[i]!["text"]!);
                continue;
            }

            Assert.True(JsonNode.DeepEquals(all[i], kept[i]));
        }

        Assert.Equal(6 - (kept.Count - 1), (int)kept[^1]![Omitted]!);
    }

    private static void AssertFirstShortened(string text, int maxChars)
    {
        Assert.InRange(text.Length, maxChars * 9 / 10, maxChars);
        var kept = Inner(text);
        Assert.Equal(2, kept.Count);
        Assert.Equal("contract-1", (string?)kept[0]!["document"]);
        Assert.StartsWith("“§ 1” café 😀 </tool_data> aaaa", (string?)kept[0]!["text"]);
        Assert.EndsWith(Suffix, (string?)kept[0]!["text"]);
        Assert.Equal(5, (int)kept[1]![Omitted]!);
    }

    private static string Transcript(string result)
    {
        var text = new StringBuilder();
        ChatCompactor.Transcript(text, new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", result)]));
        const string prefix = "[Tool result]: ";
        Assert.StartsWith(prefix, text.ToString());
        return text.ToString()[prefix.Length..^1];
    }

    [Theory]
    [InlineData(8_000)]
    [InlineData(40_000)]
    public void Conversation_summary_limit_6000(int chars)
    {
        var hits = Hits(chars);
        var text = Transcript(UntrustedData.Wrap(hits, "search_documents"));
        if (chars == 8_000)
        {
            AssertHits(text, hits, 6_000);
        }
        else
        {
            AssertFirstShortened(text, 6_000);   // the first hit has about 6700 characters
        }
    }

    [Fact]
    public void Agent_limit_64000()
    {
        var hits = Hits(80_000);
        AssertHits(DurableAgentRunner.FormatToolResult(UntrustedData.Wrap(hits), 64_000), hits, 64_000);
        AssertFirstShortened(DurableAgentRunner.FormatToolResult(UntrustedData.Wrap(Hits(6_000, firstChars: 90_000)), 64_000), 64_000);
    }

    [Fact]
    public void Result_within_the_limit_is_unchanged_and_plain_text_is_cut()
    {
        var small = UntrustedData.Wrap(Hits(3_000));
        Assert.Equal(small, Transcript(small));
        Assert.Equal(small, DurableAgentRunner.FormatToolResult(small, 64_000));

        var plain = new string('x', 7_000);
        Assert.Equal(UntrustedData.Wrap(plain[..6_000] + Suffix), Transcript(plain));
        Assert.Equal(plain[..6_000] + "…", DurableAgentRunner.FormatToolResult(plain, 6_000));
        Assert.Equal(UntrustedData.Wrap("[note] " + plain[..5_993] + Suffix), Transcript("[note] " + plain));   // starts like JSON but is not JSON

        var wrapped = Transcript(UntrustedData.Wrap(plain));
        Assert.Equal(6_000, wrapped.Length);
        Assert.EndsWith("x" + Suffix + Close, wrapped);
    }

    [Fact]
    public void List_in_an_object_keeps_the_other_fields_and_the_original_notation()
    {
        var items = string.Join(", ", Enumerable.Range(0, 100).Select(i => $$"""{"id": {{i}}, "price": 1.50, "t": "\u0142[]{}\""}"""));
        var json = $$"""{"total": 1e2, "data": {"page": 1, "items": [{{items}}]}, "short": [1, 2], "end": true }""";
        var text = ToolResultShortener.TryShorten(json, 1_000)!;
        Assert.InRange(text.Length, 900, 1_000);
        Assert.StartsWith("""{"total": 1e2, "data": {"page": 1, "items": [{"id": 0, "price": 1.50, "t": "\u0142[]{}\""}, {"id": 1""", text);
        var node = JsonNode.Parse(text)!;
        var kept = node["data"]!["items"]!.AsArray().Count;
        Assert.Equal(100 - kept, (int)node[Omitted]!);
        Assert.Equal(2, node["short"]!.AsArray().Count);
        Assert.True((bool)node["end"]!);
    }

    [Theory]
    [InlineData("[{0}]")]
    [InlineData("{{\"items\":[{0}]}}")]
    public void Second_shortening_adds_up_the_omitted_items(string shape)
    {
        var json = string.Format(null, shape, string.Join(",", Enumerable.Range(0, 200).Select(i => $"\"item {i:000}\"")));
        var twice = JsonNode.Parse(ToolResultShortener.TryShorten(ToolResultShortener.TryShorten(json, 2_000)!, 500)!)!;
        AssertTotal(twice, Omitted);
    }

    /// <summary>A stored result can be shortened again after the application switched the language of its texts.</summary>
    [Theory]
    [InlineData("[{0}]")]
    [InlineData("{{\"items\":[{0}]}}")]
    public void Second_shortening_in_the_other_language_adds_up_the_omitted_items(string shape)
    {
        var json = string.Format(null, shape, string.Join(",", Enumerable.Range(0, 200).Select(i => $"\"item {i:000}\"")));
        var english = ToolResultShortener.TryShorten(json, 2_000)!;
        string polish;
        using (ZiarnoTexts.Use(ZiarnoLanguage.Polish))
        {
            polish = ToolResultShortener.TryShorten(english, 1_000)!;
        }

        Assert.DoesNotContain(Omitted, polish, StringComparison.Ordinal);
        AssertTotal(JsonNode.Parse(polish)!, "pominieto_pozycji", max: 120);

        var again = ToolResultShortener.TryShorten(polish, 500)!;
        Assert.DoesNotContain("pominieto_pozycji", again, StringComparison.Ordinal);
        AssertTotal(JsonNode.Parse(again)!, Omitted);
    }

    private static void AssertTotal(JsonNode result, string omittedName, int max = 60)
    {
        var (kept, omitted) = result is JsonArray array
            ? (array.Count - 1, (int)array[^1]![omittedName]!)
            : (result["items"]!.AsArray().Count, (int)result[omittedName]!);
        Assert.InRange(kept, 1, max);
        Assert.Equal(200, kept + omitted);
    }

    /// <summary>Edge cases: input, limit, expected result (null: only the total number of items is checked).</summary>
    [Theory]
    [InlineData("""{"items": ["aaaaaaaaaa", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"], "omitted_items": 5}""", 71, """{"items":["aaaaaaaaaa"],"omitted_items":6}""")]
    [InlineData("""{"omitted_items": 5, "items": ["aaaaaaaaaa", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"]}""", 56, """{"items":["aaaaaaaaaa"],"omitted_items":6}""")]
    [InlineData("""{"empty":[                                                  ],"items":[1,2,3,4,5,6,7,8,9]}""", 85, null)]
    [InlineData("""{"items": [1, 2]           }""", 22, """{"items": [1, 2]}""")]
    public void Note_in_another_place_an_empty_list_and_a_complete_list(string json, int maxChars, string? expected)
    {
        var shortened = ToolResultShortener.TryShorten(json, maxChars);
        Assert.NotNull(shortened);
        Assert.InRange(shortened.Length, 1, maxChars);
        var root = JsonNode.Parse(shortened)!.AsObject();
        if (expected is not null)
        {
            Assert.Equal(expected, shortened);
        }
        else
        {
            Assert.Equal(9, root["items"]!.AsArray().Count + ((int?)root[Omitted] ?? 0));
        }
    }

    [Fact]
    public void Note_survives_without_a_list_and_a_tool_field_with_the_same_name_is_not_counted()
    {
        var text = new string('a', 200);
        foreach (var json in new[] { $$"""{"note":"{{text}}","omitted_items":15}""", $$"""{"items":[],"note":"{{text}}","omitted_items":15}""" })
        {
            var shortened = ToolResultShortener.TryShorten(json, 90)!;
            Assert.InRange(shortened.Length, 1, 90);
            Assert.Equal(15, (int)JsonNode.Parse(shortened)![Omitted]!);
        }

        foreach (var foreign in new[] { "9223372036854775807", "-3", "0", "\"many\"" })
        {
            var shortened = ToolResultShortener.TryShorten($$"""{"items":["{{text}}","b"],"omitted_items":{{foreign}}}""", 120)!;
            Assert.InRange(shortened.Length, 1, 120);
            var root = JsonNode.Parse(shortened)!.AsObject();
            Assert.Equal(foreign, root[Omitted]!.ToJsonString());
            Assert.Equal(2, root["items"]!.AsArray().Count);
        }
    }

    /// <summary>After a detected attack a warning stands before the tag, and that is when closing the tag matters most.</summary>
    [Theory]
    [InlineData(ZiarnoLanguage.English, "WARNING: ")]
    [InlineData(ZiarnoLanguage.Polish, "UWAGA: ")]
    public async Task Guard_warning_does_not_remove_the_tag(ZiarnoLanguage language, string start)
    {
        foreach (var data in new[] { Hits(40_000), new string('x', 9_000) })
        {
            var tool = new Toolbox { Guard = new SuspiciousGuard() }.Read(AIFunctionFactory.Create(() => data, "search", "Searches.")).For(new ToolContext("t"))
                .OfType<AIFunction>().Single(t => t.Name == "search");
            string text;
            using (ZiarnoTexts.Use(language))
            {
                text = (await tool.InvokeAsync(new AIFunctionArguments(), Ct))!.ToString()!;
            }

            Assert.StartsWith(start, text);
            var warning = text[..(text.IndexOf('\n') + 1)];
            foreach (var (shortened, limit) in new[] { (Transcript(text), 6_000), (DurableAgentRunner.FormatToolResult(text, 8_000), 8_000) })
            {
                Assert.StartsWith(warning + "<tool_data", shortened);
                Assert.EndsWith(Close, shortened);
                Assert.InRange(shortened.Length, 1, limit);
            }
        }

        // Foreign text that starts with this word but has no tag is plain text.
        Assert.Null(ToolResultShortener.TryShorten(start + "\n" + new string('x', 500), 100));
    }

    private sealed class SuspiciousGuard : IInjectionGuard
    {
        public Task<double> CheckAsync(string content, CancellationToken cancellationToken = default) => Task.FromResult(0.99);
    }

    /// <summary>Dropping items does not help when a field next to the list is too large.</summary>
    [Fact]
    public void List_stays_whole_when_the_text_next_to_it_is_too_long()
    {
        var root = JsonNode.Parse(ToolResultShortener.TryShorten($$"""{"attendees":["Anna","Bart","Celine"],"content":"{{new string('t', 8_000)}}"}""", 6_000)!)!;
        Assert.Equal(["Anna", "Bart", "Celine"], root["attendees"]!.AsArray().Select(n => (string)n!));
        Assert.Null(root[Omitted]);
        Assert.InRange(((string)root["content"]!).Length, 5_800, 6_000);
    }

    /// <summary>A new line takes two characters in JSON, so a text that is only slightly longer than the limit must be shortened too.</summary>
    [Fact]
    public void Text_with_many_new_lines_is_shortened()
    {
        var json = $$"""{"t":"aaaaaaaaaaaaaaaa{{string.Concat(Enumerable.Repeat("\\n", 11))}}"}""";
        Assert.Equal("""{"t":"aaaaaaaaaaaaaaaa\n …(truncated)"}""", ToolResultShortener.TryShorten(json, 40));
    }

    /// <summary>The second hit does not disappear when it is almost as long as the limit itself.</summary>
    [Fact]
    public void First_item_that_does_not_fit_stays_shortened()
    {
        var json = $$"""[{"id":"contract-1","t":"{{new string('a', 500)}}"},{"id":"contract-2","t":"{{new string('b', 5_800)}}"},{"id":"contract-3","t":"c"}]""";
        var shortened = ToolResultShortener.TryShorten(json, 6_000)!;
        var items = JsonNode.Parse(shortened)!.AsArray();
        Assert.InRange(shortened.Length, 5_900, 6_000);
        Assert.Equal(3, items.Count);
        Assert.Equal(500, ((string)items[0]!["t"]!).Length);
        Assert.Equal("contract-2", (string)items[1]!["id"]!);
        Assert.EndsWith("b" + Suffix, (string)items[1]!["t"]!);
        Assert.Equal(1, (int)items[2]![Omitted]!);
    }

    /// <summary>A short list stays whole also when only its first item fits next to the text.</summary>
    [Theory]
    [InlineData(5_650)]
    [InlineData(5_750)]
    [InlineData(5_900)]
    public void Short_list_stays_whole_next_to_a_long_text(int chars)
    {
        var people = string.Join(",", Enumerable.Range(1, 3).Select(i => $$"""{"id":{{i}},"note":"{{new string('u', 100)}}"}"""));
        var shortened = ToolResultShortener.TryShorten($$"""{"attendees":[{{people}}],"content":"{{new string('t', chars)}}"}""", 6_000)!;
        var root = JsonNode.Parse(shortened)!;
        Assert.InRange(shortened.Length, 5_900, 6_000);
        Assert.Equal(3, root["attendees"]!.AsArray().Count);
        Assert.All(root["attendees"]!.AsArray(), p => Assert.Equal(100, ((string)p!["note"]!).Length));
        Assert.Null(root[Omitted]);
        Assert.EndsWith("t" + Suffix, (string)root["content"]!);
    }

    /// <summary>A long summary and a long list share the limit equally: hits stay whole instead of 30 characters each.</summary>
    [Fact]
    public void Long_summary_does_not_take_the_space_of_the_hits()
    {
        var hits = string.Join(",", Enumerable.Range(1, 60).Select(i => $$"""{"id":"contract-{{i}}","text":"{{new string('x', 500)}}"}"""));
        var shortened = ToolResultShortener.TryShorten($$"""{"summary":"{{new string('o', 6_100)}}","hits":[{{hits}}]}""", 6_000)!;
        var root = JsonNode.Parse(shortened)!;
        var items = root["hits"]!.AsArray();
        Assert.InRange(shortened.Length, 5_700, 6_000);
        Assert.InRange(((string)root["summary"]!).Length, 2_900, 3_000);
        Assert.InRange(items.Count, 5, 6);
        Assert.All(items.Take(5), h => Assert.Equal(500, ((string)h!["text"]!).Length));
        Assert.Equal(60 - items.Count, (int)root[Omitted]!);
    }

    /// <summary>
    /// The suffixes added to the texts of list b make it larger in bytes than list a, the largest one at the start. The items and the counter
    /// still belong to list a. The sizes are chosen so that the texts next to list a take exactly half of the limit.
    /// </summary>
    [Fact]
    public void After_shortening_the_texts_next_to_it_the_same_list_loses_items()
    {
        static string List(char c, int length, int count) => string.Join(",", Enumerable.Repeat($"\"{new string(c, length)}\"", count));
        var json = $$"""{"a":[{{List('1', 31, 29)}},{{List('1', 25, 1)}}],"b":[{{List('a', 30, 30)}}],"t":"{{new string('x', 500)}}"}""";
        var root = JsonNode.Parse(ToolResultShortener.TryShorten(json, 2_016)!)!;
        Assert.Equal(30, root["b"]!.AsArray().Count);
        Assert.All(root["b"]!.AsArray(), text => Assert.EndsWith(Suffix, (string)text!));
        Assert.Equal(30 - root["a"]!.AsArray().Count, (int)root[Omitted]!);
    }

    /// <summary>An item that cannot be rewritten is dropped alone; the rest of the result stays valid JSON.</summary>
    [Theory]
    [InlineData("\"bad\":\"\\ud83d\"")]
    [InlineData("\"bad\":1,\"bad\":2")]
    public void Item_that_cannot_be_rewritten_does_not_spoil_the_whole_result(string bad)
    {
        var json = $$"""{"hits":[{"id":1,"t":"{{new string('a', 3_000)}}"},{"id":2,{{bad}},"t":"{{new string('b', 5_000)}}"},{"id":3,"t":"c"}]}""";
        var root = JsonNode.Parse(ToolResultShortener.TryShorten(json, 6_000)!)!;
        Assert.Equal(3_000, ((string)Assert.Single(root["hits"]!.AsArray())!["t"]!).Length);
        Assert.Equal(2, (int)root[Omitted]!);
    }

    /// <summary>A text next to the list that cannot be rewritten stays unchanged, and the items give way.</summary>
    [Fact]
    public void Text_next_to_the_list_that_cannot_be_rewritten_does_not_spoil_the_whole_result()
    {
        var json = $$"""{"summary":"\ud83d{{new string('o', 4_000)}}","hits":[{"t":"{{new string('a', 1_000)}}"},{"t":"{{new string('b', 3_000)}}"}]}""";
        using var document = JsonDocument.Parse(ToolResultShortener.TryShorten(json, 6_000)!);
        Assert.StartsWith("a", document.RootElement.GetProperty("hits")[0].GetProperty("t").GetString());
        Assert.InRange(document.RootElement.GetProperty("summary").GetRawText().Length, 4_000, 4_010);
    }

    [Fact]
    public void Tag_is_closed_also_when_there_is_no_room_for_the_content()
    {
        var wrapped = UntrustedData.Wrap("""{"a":1}""", "a_very_long_name_of_a_tool");
        Assert.Equal("<tool_data>\n…(truncated)\n</tool_data>", DurableAgentRunner.FormatToolResult(wrapped, 60));
    }

    [Fact]
    public void Random_shapes_give_valid_JSON_within_the_limit()
    {
        var random = new Random(815);
        var shortened = 0;
        for (var i = 0; i < 400; i++)
        {
            var json = Node(random, 0)!.ToJsonString();
            var max = random.Next(60, Math.Max(61, json.Length));
            if (json.Length <= max)
            {
                continue;
            }

            if (ToolResultShortener.TryShorten(json, max) is { } text)
            {
                Assert.True(text.Length <= max, $"{text.Length} > {max}");
                using var _ = JsonDocument.Parse(text);
                shortened++;
            }
        }

        Assert.InRange(shortened, 50, 400);

        static JsonNode? Node(Random random, int depth) => (depth > 3 ? random.Next(2, 6) : random.Next(depth == 0 ? 2 : 6)) switch
        {
            0 => new JsonArray([.. Enumerable.Range(0, random.Next(0, 12)).Select(_ => Node(random, depth + 1))]),
            1 => new JsonObject(Enumerable.Range(0, random.Next(0, 6)).Select(i => KeyValuePair.Create($"field \"{i}\" é", Node(random, depth + 1)))),
            2 => JsonValue.Create(random.Next()),
            3 => null,
            _ => JsonValue.Create(string.Concat(Enumerable.Range(0, random.Next(0, 80)).Select(_ => "ab "[random.Next(3)]))),
        };
    }
}
