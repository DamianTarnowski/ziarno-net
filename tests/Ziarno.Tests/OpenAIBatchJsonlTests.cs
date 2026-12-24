using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Anthropic;
using Ziarno.Batch;
using Ziarno.OpenAI;
using Ziarno.Providers;

#pragma warning disable ZIARNO006

namespace Ziarno.Tests;

/// <summary>
/// JSONL file of an OpenAI batch with multi-line content (<c>\n</c>, <c>\r\n</c>, U+2028, U+2029): every request is exactly one line, and
/// the <c>net11.0</c> streaming path (<c>topLevelValues</c>) gives the same lines as the <c>net10.0</c> path. Reading the results as
/// a stream gives the same as reading them from text, also with CRLF line endings.
/// </summary>
public sealed class OpenAIBatchJsonlTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static readonly string[] Prompts =
    [
        "Pierwsza linia\nDruga linia\n\nCzwarta po pustej",
        "Windows:\r\nlinia 2\r\nlinia 3\r\n",
        "Separator wierszy\u2028i akapitów\u2029koniec — zażółć gęślą jaźń",
        "Cudzysłów \" i ukośnik \\ oraz tabulator\t i znak \u0001 sterujący",
        "",
    ];

    private static List<ProviderBatchRequest> Requests() =>
    [
        .. Prompts.Select((prompt, i) => new ProviderBatchRequest(
            $"r{i}",
            [new ChatMessage(ChatRole.System, "Instrukcje\nw dwóch liniach."), new ChatMessage(ChatRole.User, prompt.Length == 0 ? "pusto" : prompt)],
            new ChatOptions { ModelId = "gpt-6-luna", MaxOutputTokens = 64 })),
    ];

    [Fact]
    public async Task One_line_per_request_and_the_same_lines_on_both_paths()
    {
        var requests = Requests();
        using var lines = new MemoryStream();
        OpenAIBatchProvider.WriteJsonlLines(lines, requests, ResponsesRequestTests.Settings, null, Ct);
        using var written = new MemoryStream();
        await OpenAIBatchProvider.WriteJsonlAsync(written, requests, ResponsesRequestTests.Settings, null, Ct);

        foreach (var bytes in new[] { lines.ToArray(), written.ToArray() })
        {
            // No raw CR, U+2028 or U+2029: every line break in the content is written as a \n sequence in JSON.
            Assert.DoesNotContain((byte)'\r', bytes);
            var text = Encoding.UTF8.GetString(bytes);
            Assert.DoesNotContain('\u2028', text);
            Assert.DoesNotContain('\u2029', text);
            Assert.EndsWith("\n", text, StringComparison.Ordinal);

            var parsed = text[..^1].Split('\n').Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
            Assert.Equal(requests.Select(r => r.CustomId), parsed.Select(p => p["custom_id"]!.GetValue<string>()));
            for (var i = 0; i < requests.Count; i++)
            {
                Assert.Equal("POST", parsed[i]["method"]!.GetValue<string>());
                Assert.Equal("/v1/responses", parsed[i]["url"]!.GetValue<string>());
                var prompt = Prompts[i].Length == 0 ? "pusto" : Prompts[i];
                Assert.Equal(prompt, FindText(parsed[i]["body"]!, prompt));
            }
        }

        // Semantically the same lines (the bytes of the values may differ only in how characters are escaped).
        var expected = Encoding.UTF8.GetString(lines.ToArray()).TrimEnd('\n').Split('\n');
        var actual = Encoding.UTF8.GetString(written.ToArray()).TrimEnd('\n').Split('\n');
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected[i]), JsonNode.Parse(actual[i])), $"linia {i}");
        }

        // Both paths are byte-for-byte identical on net10.0 and net11.0 (measured in November 2026); this test keeps it that way.
        Assert.Equal(lines.ToArray(), written.ToArray());
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"JSONL: {lines.Length} B line by line, {written.Length} B through WriteJsonlAsync; byte for byte: {lines.ToArray().AsSpan().SequenceEqual(written.ToArray())}");
    }

    [Fact]
    public async Task Streaming_read_of_results_matches_reading_from_text_also_with_CRLF()
    {
        var jsonl = Fixture("batch-openai-output.jsonl");
        var crlf = jsonl.ReplaceLineEndings("\r\n");
        foreach (var variant in new[] { jsonl, crlf, crlf + "\r\n\r\n" })
        {
            var fromText = OpenAIBatchProvider.ParseResults(variant, "openai", "gpt-6-luna").ToList();
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(variant));
            var fromStream = await OpenAIBatchProvider.ParseResultsAsync(stream, "openai", "gpt-6-luna", Ct);

            Assert.Equal(fromText.Select(r => (r.CustomId, r.Outcome, r.Response?.Text)), fromStream.Select(r => (r.CustomId, r.Outcome, r.Response?.Text)));
            Assert.Equal(3, fromStream.Count);
        }
    }

    [Fact]
    public async Task Reading_batch_results_above_64_MiB_streams_on_both_TFMs()
    {
        // Batch result files larger than 64 MiB (the limit of the non-streaming ProviderHttp.ReadStringAsync) must be read as a stream,
        // without a limit on the whole HTTP response, on both .NET 10 and .NET 11.
        const long maxBufferedResponseBytes = 64L * 1024 * 1024;
        const long targetBytes = maxBufferedResponseBytes + (1024L * 1024);

        var openaiFixture = Fixture("batch-openai-output.jsonl");
        var openaiExpected = OpenAIBatchProvider.ParseResults(openaiFixture, "openai", "gpt-6-luna").ToList();
        using var openaiFactory = new StaticStreamHttpClientFactory(openaiFixture, targetBytes);
        var openaiProvider = new OpenAIBatchProvider(ResponsesRequestTests.Settings, openaiFactory, null!);
        var openaiBatch = new ProviderBatch("batch_big", BatchStatus.Completed, new BatchCounts(3, 3, 0, 0))
        {
            State = new OpenAIBatchProvider.BatchFiles("file_big_output", null),
        };
        var openaiResults = await openaiProvider.GetResultsAsync(openaiBatch, "gpt-6-luna", Ct);
        Assert.Equal(openaiExpected.Select(r => (r.CustomId, r.Outcome, r.Response?.Text)), openaiResults.Select(r => (r.CustomId, r.Outcome, r.Response?.Text)));
        Assert.True(openaiFactory.BytesStreamed > maxBufferedResponseBytes);

        var anthropicFixture = Fixture("batch-anthropic-results.jsonl");
        var anthropicExpected = AnthropicBatchProvider.ParseResults(anthropicFixture, "anthropic", "claude-haiku-5-5").ToList();
        using var anthropicFactory = new StaticStreamHttpClientFactory(anthropicFixture, targetBytes);
        var anthropicSettings = new AnthropicSettings(
            "anthropic", new Uri("https://api.anthropic.com/"), "test-key", "2023-06-01",
            PromptCaching: false, RefusalFallback: false, StrictTools: true, WebSearchMaxUses: 0, MaxPauseContinuations: 0,
            TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        var anthropicProvider = new AnthropicBatchProvider(anthropicSettings, anthropicFactory, null!);
        var anthropicBatch = new ProviderBatch("msgbatch_big", BatchStatus.Completed, new BatchCounts(anthropicExpected.Count, anthropicExpected.Count, 0, 0));
        var anthropicResults = await anthropicProvider.GetResultsAsync(anthropicBatch, "claude-haiku-5-5", Ct);
        Assert.Equal(anthropicExpected.Select(r => (r.CustomId, r.Outcome, r.Response?.Text)), anthropicResults.Select(r => (r.CustomId, r.Outcome, r.Response?.Text)));
        Assert.True(anthropicFactory.BytesStreamed > maxBufferedResponseBytes);
    }

    private sealed class StaticStreamHttpClientFactory(string jsonlFixture, long minTotalBytes) : IHttpClientFactory, IDisposable
    {
        private readonly Handler _handler = new(jsonlFixture, minTotalBytes);
        public long BytesStreamed => _handler.BytesStreamed;

        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);

        public void Dispose() => _handler.Dispose();

        private sealed class Handler(string jsonlFixture, long minTotalBytes) : HttpMessageHandler
        {
            private long _bytesStreamed;
            public long BytesStreamed => Volatile.Read(ref _bytesStreamed);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new PaddedJsonlStreamContent(jsonlFixture, minTotalBytes, written => Interlocked.Add(ref _bytesStreamed, written)),
                });
        }

        private sealed class PaddedJsonlStreamContent(string jsonlFixture, long minTotalBytes, Action<long> onWrite) : HttpContent
        {
            private readonly byte[] _fixtureBytes = Encoding.UTF8.GetBytes(jsonlFixture.EndsWith('\n') ? jsonlFixture : jsonlFixture + "\n");

            protected override Stream CreateContentReadStream(CancellationToken cancellationToken) =>
                new PaddedJsonlReadStream(_fixtureBytes, minTotalBytes, onWrite);

            protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
                Task.FromResult<Stream>(new PaddedJsonlReadStream(_fixtureBytes, minTotalBytes, onWrite));

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
            {
                await using var source = new PaddedJsonlReadStream(_fixtureBytes, minTotalBytes, onWrite);
                await source.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
            }

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
                SerializeToStreamAsync(stream, context, CancellationToken.None);

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
        }

        private sealed class PaddedJsonlReadStream(byte[] fixtureBytes, long minPaddingBytes, Action<long> onRead) : Stream
        {
            private long _paddingRemaining = minPaddingBytes;
            private int _fixtureOffset;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count) =>
                Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                if (_paddingRemaining > 0)
                {
                    var take = (int)Math.Min(buffer.Length, _paddingRemaining);
                    buffer[..take].Fill((byte)'\n');
                    _paddingRemaining -= take;
                    onRead(take);
                    return take;
                }

                var remaining = fixtureBytes.Length - _fixtureOffset;
                if (remaining <= 0)
                {
                    return 0;
                }

                var copy = Math.Min(buffer.Length, remaining);
                fixtureBytes.AsSpan(_fixtureOffset, copy).CopyTo(buffer);
                _fixtureOffset += copy;
                onRead(copy);
                return copy;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.FromResult(Read(buffer.Span));
            }
        }
    }

    private static string? FindText(JsonNode node, string expected) => node switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) && text == expected => text,
        JsonObject obj => obj.Select(p => p.Value is null ? null : FindText(p.Value, expected)).FirstOrDefault(t => t is not null),
        JsonArray array => array.Select(n => n is null ? null : FindText(n, expected)).FirstOrDefault(t => t is not null),
        _ => null,
    };
}
