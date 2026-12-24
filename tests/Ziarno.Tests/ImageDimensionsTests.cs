using System.Buffers.Binary;
using System.Drawing;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Actual image sizes: read from PNG/JPEG/WebP/GIF headers without an image library, on file headers recorded from real responses
/// (<c>Fixtures/images/headers</c>: gpt-image-2 jpeg 1536x1024 with 23 kB of C2PA metadata before the SOF marker, gpt-image-2 webp
/// 1024x1024 VP8, Gemini 3.1 Flash Image png 1264x848 for a requested 1536x1024) and on headers built from the format specifications
/// (VP8L, VP8X, GIF); also the sizes in the Ziarno response, the requested size, and the startup warning for an exact <c>Size</c> on
/// a Gemini model.
/// </summary>
public sealed class ImageDimensionsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] Header(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "images", "headers", name));

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "images", name));

    [Theory]
    [InlineData("plakat-openai.jpeg.head", 1536, 1024)]
    [InlineData("webp-openai.webp.head", 1024, 1024)]
    [InlineData("plakat-gemini.png.head", 1264, 848)]
    public void Size_from_the_header_of_a_recorded_file(string file, int width, int height)
    {
        Assert.True(ImageSizes.TryReadDimensions(Header(file), out var size));
        Assert.Equal(new Size(width, height), size);
    }

    [Fact]
    public void Size_from_lossless_and_extended_WebP_and_GIF_headers()
    {
        // VP8L: "RIFF" size "WEBP" "VP8L" size, byte 0x2F, then 14 bits (width − 1) and 14 bits (height − 1).
        var lossless = new byte[30];
        "RIFF"u8.CopyTo(lossless);
        "WEBPVP8L"u8.CopyTo(lossless.AsSpan(8));
        lossless[20] = 0x2F;
        BinaryPrimitives.WriteUInt32LittleEndian(lossless.AsSpan(21), (uint)((300 - 1) | ((200 - 1) << 14)));
        Assert.True(ImageSizes.TryReadDimensions(lossless, out var vp8l));
        Assert.Equal(new Size(300, 200), vp8l);

        // VP8X: flags (4 B), then 24-bit (width − 1) and (height − 1).
        var extended = new byte[30];
        "RIFF"u8.CopyTo(extended);
        "WEBPVP8X"u8.CopyTo(extended.AsSpan(8));
        extended[24] = (2000 - 1) & 0xFF;
        extended[25] = (2000 - 1) >> 8;
        extended[27] = (1500 - 1) & 0xFF;
        extended[28] = (1500 - 1) >> 8;
        Assert.True(ImageSizes.TryReadDimensions(extended, out var vp8x));
        Assert.Equal(new Size(2000, 1500), vp8x);

        byte[] gif = [.. "GIF89a"u8, 10, 0, 20, 0, 0, 0, 0];
        Assert.True(ImageSizes.TryReadDimensions(gif, out var gifSize));
        Assert.Equal(new Size(10, 20), gifSize);
    }

    [Fact]
    public void Truncated_or_unknown_header_gives_no_size()
    {
        var jpeg = Header("plakat-openai.jpeg.head");
        Assert.False(ImageSizes.TryReadDimensions(jpeg.AsSpan(0, 1000), out _));      // truncated in the metadata before SOF
        Assert.False(ImageSizes.TryReadDimensions(Header("plakat-gemini.png.head").AsSpan(0, 20), out _));
        Assert.False(ImageSizes.TryReadDimensions("not an image"u8, out _));
        Assert.False(ImageSizes.TryReadDimensions([], out _));
        Assert.Null(ImageSizes.GetDimensions(new DataContent(new byte[] { 1, 2, 3 }, "image/png")));
    }

    /// <summary>
    /// Provider responses from recordings (JSON envelope unchanged), the image is a recorded file header: Gemini returns 1264x848 for a
    /// requested 1536x1024 (the size is in the result and in the image, with the requested size next to it), OpenAI returns exactly the
    /// requested size.
    /// </summary>
    [Fact]
    public async Task Sizes_in_the_Ziarno_response_and_the_requested_size()
    {
        var gemini = JsonNode.Parse(Fixture("gemini-generation-lite.json"))!;
        gemini["candidates"]![0]!["content"]!["parts"]![0]!["inlineData"]!["data"] = Convert.ToBase64String(Header("plakat-gemini.png.head"));
        gemini["candidates"]![0]!["content"]!["parts"]![0]!["inlineData"]!["mimeType"] = "image/png";
        var openai = JsonNode.Parse(Fixture("openai-generation-gpt-image-2.json"))!;
        openai["data"]![0]!["b64_json"] = Convert.ToBase64String(Header("plakat-openai.jpeg.head"));
        await using var geminiServer = new FaultyProvider(FaultyReply.Body(gemini.ToJsonString()));
        await using var openaiServer = new FaultyProvider(FaultyReply.Body(openai.ToJsonString()));
        using var host = Host(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["gemini-api"] = new() { Type = GoogleProvider.GeminiApiType, Endpoint = geminiServer.Url + "v1beta", ApiKey = "k" };
            o.Providers["openai"] = new() { Type = OpenAIProvider.OpenAIType, Endpoint = openaiServer.Url + "v1", ApiKey = "k" };
            o.Models["gemini-image"] = new() { Provider = "gemini-api", Model = "gemini-3.1-flash-image" };
            o.Models["gpt-image"] = new() { Provider = "openai", Model = "gpt-image-2" };
            o.Images.Tasks["plakat-gemini"] = new() { Model = "gemini-image", Size = "1536x1024" };
            o.Images.Tasks["plakat-openai"] = new() { Model = "gpt-image", Size = "1536x1024", Quality = "low" };
            o.Images.Tasks["proporcje"] = new() { Model = "gemini-image", AspectRatio = "3:2" };
        });
        var ai = host.GetRequiredService<IZiarno>();

        var fromGemini = await ai.Images("plakat-gemini").GenerateImagesAsync("plakat", cancellationToken: Ct);
        var result = Assert.IsType<ZiarnoImageResult>(fromGemini.RawRepresentation);
        Assert.Equal([new Size(1264, 848)], result.Dimensions);
        Assert.Equal(new Size(1536, 1024), result.RequestedSize);
        Assert.Equal([new Size(1264, 848)], fromGemini.GetDimensions());
        var image = Assert.Single(fromGemini.GetImages());
        Assert.Equal((1264, 848), ((int)image.AdditionalProperties![ZiarnoKeys.ImageWidth]!, (int)image.AdditionalProperties[ZiarnoKeys.ImageHeight]!));
        Assert.Equal("3:2", (string?)JsonNode.Parse(geminiServer.Requests[0].Body)!["generationConfig"]!["imageConfig"]!["aspectRatio"]);

        var fromOpenAI = await ai.Images("plakat-openai").GenerateImagesAsync("plakat", cancellationToken: Ct);
        Assert.Equal([new Size(1536, 1024)], fromOpenAI.GetDimensions());

        var byAspect = await ai.Images("proporcje").GenerateImagesAsync("plakat", cancellationToken: Ct);
        Assert.Null(((ZiarnoImageResult)byAspect.RawRepresentation!).RequestedSize);   // aspect ratio: no requested size
    }

    [Fact]
    public void Warning_for_an_exact_size_on_a_Gemini_model()
    {
        using var host = Host(o =>
        {
            o.Providers["gemini-api"] = new() { Type = GoogleProvider.GeminiApiType, ApiKey = "k" };
            o.Providers["openai"] = new() { Type = OpenAIProvider.OpenAIType, ApiKey = "k" };
            o.Models["gemini-image"] = new() { Provider = "gemini-api", Model = "gemini-3.1-flash-image" };
            o.Models["gpt-image"] = new() { Provider = "openai", Model = "gpt-image-2" };
            o.Images.Tasks["plakat"] = new() { Model = "gpt-image", Fallback = ["gemini-image"], Size = "1536x1024" };
            o.Images.Tasks["proporcje"] = new() { Model = "gemini-image", AspectRatio = "3:2" };
            o.Images.Tasks["auto"] = new() { Model = "gemini-image", Size = "auto" };
        });
        var options = host.GetRequiredService<Microsoft.Extensions.Options.IOptions<ZiarnoOptions>>().Value;
        var providers = host.GetServices<Providers.IZiarnoProvider>().ToList();

        var warnings = ImageCatalog.Warnings(options, provider =>
            providers.First(p => p.Types.Contains(options.Providers[provider].Type, StringComparer.OrdinalIgnoreCase)).ImageCapabilities(options.Providers[provider]));

        var warning = Assert.Single(warnings);
        Assert.StartsWith("Images:Tasks:plakat:Size 1536x1024: model 'gemini-image' does not honor a size in pixels (it receives the aspect ratio 3:2", warning, StringComparison.Ordinal);
    }

    private static ServiceProvider Host(Action<ZiarnoOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddZiarno(configure).AddOpenAI().AddGoogle();
        return services.BuildServiceProvider();
    }
}
