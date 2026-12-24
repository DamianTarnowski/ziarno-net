using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.OpenAI;

namespace Ziarno.Tests;

/// <summary>
/// Formats of the compressed turn state: by default Brotli <c>ZTS1</c> on the server and Deflate <c>ZTS3</c> in the browser
/// (WebAssembly/WASI has neither Brotli nor Zstandard); Zstandard <c>ZTS2</c> only when chosen explicitly on <c>net11.0</c>. The browser
/// branch is checked on the server through an internal flag "platform without Brotli and Zstandard". Messages come from recordings of
/// three providers; no network.
/// </summary>
public sealed class ZiarnoTurnStateCompressionTests
{
    [Theory]
    [InlineData("openai")]
    [InlineData("google")]
    [InlineData("anthropic")]
    public void Default_server_state_is_Brotli_ZTS1_readable_on_both_TFMs(string provider)
    {
        var original = Recorded(provider);
        var frame = ZiarnoTurnState.CaptureCompressed(original)!;
        Assert.Equal("ZTS1", Magic(frame));

        var restored = new ChatMessage(original.Role, [.. original.Contents]);
        ZiarnoTurnState.RestoreCompressed(restored, frame);
        Assert.True(JsonNode.DeepEquals(Build(provider, original), Build(provider, restored)));
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("google")]
    [InlineData("anthropic")]
    public void Browser_state_is_Deflate_ZTS3_readable_on_the_server_and_in_the_browser(string provider)
    {
        var original = Recorded(provider);
        var browserFrame = ZiarnoTurnState.CaptureCompressed(original, ZiarnoTurnStateCompression.Auto, CompressionLevel.Fastest, restrictedPlatform: true)!;
        Assert.Equal("ZTS3", Magic(browserFrame));
        var rawBytes = Encoding.UTF8.GetByteCount(ZiarnoTurnState.Capture(original)!.Value.GetRawText());
        Assert.True(browserFrame.Length < rawBytes, $"Deflate should compress: {browserFrame.Length} B against {rawBytes} B.");

        // A frame from the browser read on the server…
        var onServer = new ChatMessage(original.Role, [.. original.Contents]);
        ZiarnoTurnState.RestoreCompressed(onServer, browserFrame);
        Assert.True(JsonNode.DeepEquals(Build(provider, original), Build(provider, onServer)));

        // …and back in the browser; explicit Deflate written on the server is readable in the browser too.
        var serverDeflate = ZiarnoTurnState.CaptureCompressed(original, ZiarnoTurnStateCompression.Deflate, CompressionLevel.SmallestSize)!;
        Assert.Equal("ZTS3", Magic(serverDeflate));
        var inBrowser = new ChatMessage(original.Role, [.. original.Contents]);
        ZiarnoTurnState.RestoreCompressed(inBrowser, serverDeflate, restrictedPlatform: true);
        Assert.True(JsonNode.DeepEquals(Build(provider, original), Build(provider, inBrowser)));
    }

    [Fact]
    public void Brotli_and_Zstandard_in_the_browser_end_with_a_clear_PlatformNotSupportedException_and_an_unchanged_message()
    {
        var original = Recorded("openai");
        var serverFrame = ZiarnoTurnState.CaptureCompressed(original)!;
        var target = new ChatMessage(ChatRole.Assistant, [.. original.Contents]) { AdditionalProperties = new() { ["app.keep"] = "tak" } };
        var before = target.AdditionalProperties;

        var readError = Assert.Throws<PlatformNotSupportedException>(() => ZiarnoTurnState.RestoreCompressed(target, serverFrame, restrictedPlatform: true));
        Assert.Contains("ZTS1", readError.Message, StringComparison.Ordinal);
        Assert.Contains("ZTS3", readError.Message, StringComparison.Ordinal);
        Assert.Same(before, target.AdditionalProperties);

        var brotliWrite = Assert.Throws<PlatformNotSupportedException>(() =>
            ZiarnoTurnState.CaptureCompressed(original, ZiarnoTurnStateCompression.Brotli, CompressionLevel.Fastest, restrictedPlatform: true));
        Assert.Contains("Deflate", brotliWrite.Message, StringComparison.Ordinal);
        Assert.Throws<PlatformNotSupportedException>(() =>
            ZiarnoTurnState.CaptureCompressed(original, ZiarnoTurnStateCompression.Zstandard, CompressionLevel.Fastest, restrictedPlatform: true));
        Assert.Throws<ArgumentOutOfRangeException>(() => ZiarnoTurnState.CaptureCompressed(original, (ZiarnoTurnStateCompression)42));

#if NET11_0_OR_GREATER
        // Zstandard only when chosen explicitly: readable on a net11.0 server; in the browser it throws an exception with instructions.
        var zstd = ZiarnoTurnState.CaptureCompressed(original, ZiarnoTurnStateCompression.Zstandard)!;
        Assert.Equal("ZTS2", Magic(zstd));
        var fromZstd = new ChatMessage(original.Role, [.. original.Contents]);
        ZiarnoTurnState.RestoreCompressed(fromZstd, zstd);
        Assert.True(JsonNode.DeepEquals(Build("openai", original), Build("openai", fromZstd)));
        var zstdInBrowser = Assert.Throws<PlatformNotSupportedException>(() => ZiarnoTurnState.RestoreCompressed(target, zstd, restrictedPlatform: true));
        Assert.Contains("ZTS2", zstdInBrowser.Message, StringComparison.Ordinal);
        Assert.Same(before, target.AdditionalProperties);
#else
        Assert.Throws<PlatformNotSupportedException>(() => ZiarnoTurnState.CaptureCompressed(original, ZiarnoTurnStateCompression.Zstandard));
#endif
    }

    [Fact]
    public void Deflate_frame_is_protected_against_a_bomb_and_corruption()
    {
        var message = Recorded("anthropic");
        var before = message.AdditionalProperties;

        byte[] bomb;
        using (var output = new MemoryStream())
        {
            output.Write("ZTS3"u8);
            using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                zlib.Write(new byte[ZiarnoTurnState.MaxStateBytes + 65_536]);
            }

            bomb = output.ToArray();
        }

        Assert.True(bomb.Length < 8192, $"The bomb should be small on the wire, but it has {bomb.Length} B.");
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.RestoreCompressed(message, bomb));
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.RestoreCompressed(message, "ZTS3uszkodzone_bajty"u8));

        // One corrupted byte in the middle of the frame: the ZLib Adler-32 checksum or the JSON parser rejects the state.
        var frame = ZiarnoTurnState.CaptureCompressed(message, ZiarnoTurnStateCompression.Deflate)!;
        frame[frame.Length / 2] ^= 0x5A;
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.RestoreCompressed(message, frame));
        Assert.Same(before, message.AdditionalProperties);
    }

    private static string Magic(byte[] frame) => Encoding.ASCII.GetString(frame.AsSpan(0, 4));

    private static ChatMessage Recorded(string provider)
    {
        var name = provider switch
        {
            "openai" => "responses-reasoning-function-call.json",
            "google" => "gemini-function-call.json",
            _ => "anthropic-thinking-tool.json",
        };
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)));
        var response = provider switch
        {
            "openai" => ResponsesParser.Parse(document.RootElement, "azure", "gpt-6.1-sol-eu"),
            "google" => GeminiParser.Parse(document.RootElement, "vertex", "gemini-3.8-flash"),
            _ => AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(document.RootElement)], "anthropic", "claude-haiku-5-5"),
        };
        return Assert.Single(response.Messages);
    }

    private static JsonNode Build(string provider, ChatMessage message) => provider switch
    {
        "openai" => ResponsesRequest.Build([message], new() { ModelId = "gpt-6.1-sol-eu" }, ResponsesRequestTests.Settings with { ProviderName = "azure" }, stream: false),
        "google" => GeminiRequest.Build([message], new() { ModelId = "gemini-3.8-flash" }, "vertex"),
        _ => AnthropicRequest.Build([message], new() { ModelId = "claude-haiku-5-5" }, new AnthropicSettings(
            "anthropic", new Uri("https://api.anthropic.com/"), "unused-parser-setting", "2023-06-01",
            true, true, true, 0, 0, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)), stream: false, useFallback: false),
    };
}
