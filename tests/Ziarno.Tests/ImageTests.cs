using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Images without models: image token pricing (numbers from live measurements), building requests (OpenAI JSON and multipart for edits,
/// Gemini with <c>imageConfig</c> and source images), parsing recordings of real responses (<c>Fixtures/images</c>, base64 truncated),
/// validation of configuration and data residency, and the Ziarno pipeline on <see cref="FaultyProvider"/>: failover, skipping models
/// without mask support, several images from a provider that returns one per request, budget, task timeout, missing credentials.
/// </summary>
public sealed class ImageTests
{
    [Theory]
    [InlineData("IMAGE_RECITATION", LlmErrorKind.ContentFiltered)]
    [InlineData("IMAGE_OTHER", LlmErrorKind.ServerError)]
    [InlineData("RECITATION", LlmErrorKind.ContentFiltered)]
    public void A_blocked_image_is_a_filter_outcome_in_both_parsers(string reason, LlmErrorKind expected)
    {
        var response = JsonNode.Parse(Fixture("gemini-generation-lite.json"))!;
        response["candidates"]![0]!["finishReason"] = reason;
        using var root = JsonDocument.Parse(response.ToJsonString());

        var failure = Assert.Throws<LlmException>(() => GeminiImageGenerator.Parse(root.RootElement, "vertex", "m"));

        Assert.Equal(expected, failure.Kind);
        Assert.Equal(reason, failure.ProviderCode);
        Assert.Equal(expected == LlmErrorKind.ContentFiltered,
            GeminiParser.FinishReason(reason, false, "vertex", "m", null) == ChatFinishReason.ContentFilter);
    }

    private static readonly ModelPricing GptImage2 = new()
    {
        InputPerMillion = 5.00m, CachedInputPerMillion = 1.25m, ImageInputPerMillion = 8.00m, CachedImageInputPerMillion = 2.00m,
        OutputPerMillion = 30.00m, ImageOutputPerMillion = 30.00m,
    };
    private static readonly ModelPricing GeminiLite = new() { InputPerMillion = 0.25m, OutputPerMillion = 1.50m, ImageOutputPerMillion = 30.00m };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "images", name));

    // ---------------------------------------------------------------- pricing

    [Fact]
    public void Image_token_pricing_equals_live_measurements()
    {
        // gpt-image-2 low 1024x1024: 24 text tokens, 196 image tokens → 0.006000 USD (measured in November 2026).
        var generation = OpenAIImageGenerator.Parse(Fixture("openai-generation-gpt-image-2.json"), "openai", "gpt-image-2").Usage!;
        Assert.Equal(0.006000m, GptImage2.Calculate(generation));

        // Edit: 22 text tokens + 1024 source image tokens at 8 USD, 196 output image tokens → 0.014182 USD.
        var edit = OpenAIImageGenerator.Parse(Fixture("openai-edit-gpt-image-2.json"), "openai", "gpt-image-2").Usage!;
        Assert.Equal(0.014182m, GptImage2.Calculate(edit));

        // Azure gpt-image-1.5-eu (Data Zone) low 1024x1024: output 414 = 272 image tokens at 35.20 + 142 text tokens at 11.00, input 24 at 5.50
        // → 0.0112684 USD (measured in November 2026; gpt-image-1.5 returns output text tokens, gpt-image-2 returns zero).
        var azure = OpenAIImageGenerator.Parse(Fixture("azure-generation-gpt-image-1.5-eu.json"), "azure", "gpt-image-1.5-eu").Usage!;
        Assert.Equal(272, azure.AdditionalCounts![ZiarnoKeys.ImageOutputTokens]);
        var dataZone = new ModelPricing
        {
            InputPerMillion = 5.50m, CachedInputPerMillion = 1.375m, ImageInputPerMillion = 8.80m, CachedImageInputPerMillion = 2.20m,
            OutputPerMillion = 11.00m, ImageOutputPerMillion = 35.20m,
        };
        Assert.Equal(0.0112684m, dataZone.Calculate(azure));

        // Gemini 3.1 Flash Lite Image 1K: 18 text tokens × 0.25 + 1120 image tokens × 30 → 0.0336045 USD.
        using var gemini = JsonDocument.Parse(Fixture("gemini-generation-lite.json"));
        Assert.Equal(0.0336045m, GeminiLite.Calculate(GeminiImageGenerator.Parse(gemini.RootElement, "vertex", "m").Usage));
    }

    [Fact]
    public void Pricing_of_image_cache_output_text_and_a_fixed_price_per_image()
    {
        var usage = new UsageDetails
        {
            InputTokenCount = 2_000, InputTextTokenCount = 1_000, CachedInputTokenCount = 600, OutputTokenCount = 1_100,
            AdditionalCounts = new()
            {
                [ZiarnoKeys.ImageInputTokens] = 1_000, [ZiarnoKeys.CachedImageInputTokens] = 500, [ZiarnoKeys.ImageOutputTokens] = 1_000,
            },
        };

        // Text: 1000 − 100 from cache at 5 + 100 at 1.25; image: 500 at 8 + 500 at 2; output: 1000 image at 30 + 100 text at 30.
        Assert.Equal(((900 * 5m) + (100 * 1.25m) + (500 * 8m) + (500 * 2m) + (1_000 * 30m) + (100 * 30m)) / 1_000_000m, GptImage2.Calculate(usage));

        var perImage = new ModelPricing { PerImage = 0.04m };
        Assert.Equal(0.08m, perImage.Calculate(new UsageDetails { AdditionalCounts = new() { [ZiarnoKeys.Images] = 2 } }));

        // Realtime without the image rates: cached image input at the cached text rate, output at the output rate.
        var realtime = new ModelPricing { InputPerMillion = 4m, CachedInputPerMillion = 0.4m, OutputPerMillion = 16m, AudioOutputPerMillion = 64m };
        var image = new UsageDetails
        {
            InputTokenCount = 100, CachedInputTokenCount = 50, OutputTokenCount = 10, OutputAudioTokenCount = 10,
            AdditionalCounts = new() { [ZiarnoKeys.ImageInputTokens] = 100, [ZiarnoKeys.CachedImageInputTokens] = 50 },
        };
        Assert.Equal(((50 * 4m) + (50 * 0.4m) + (10 * 64m)) / 1_000_000m, realtime.Calculate(image));
    }

    [Fact]
    public void Negative_image_rate_is_a_configuration_error()
    {
        var errors = new List<string>();
        new ModelPricing { ImageOutputPerMillion = -1 }.Validate("Models:x:Pricing", errors);
        Assert.Contains(errors, e => e.Contains("negative", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- parsers on recordings

    [Fact]
    public void OpenAI_response_image_and_usage_from_a_recording()
    {
        var flare = OpenAIImageGenerator.Parse(Fixture("openai-generation-flare.json"), "openai", "gpt-image-2.6-flare");
        var image = Assert.IsType<DataContent>(Assert.Single(flare.Contents));
        Assert.Equal("image/jpeg", image.MediaType);
        Assert.Equal(0xFF, image.Data.Span[0]);
        Assert.Equal(24, flare.Usage!.InputTokenCount);
        Assert.Equal(24, flare.Usage.InputTextTokenCount);
        Assert.Equal(824, flare.Usage.OutputTokenCount);
        Assert.Equal(824, flare.Usage.AdditionalCounts![ZiarnoKeys.ImageOutputTokens]);

        var edit = OpenAIImageGenerator.Parse(Fixture("openai-edit-gpt-image-2.json"), "openai", "gpt-image-2");
        Assert.Equal(1_024, edit.Usage!.AdditionalCounts![ZiarnoKeys.ImageInputTokens]);
        Assert.Equal(22, edit.Usage.InputTextTokenCount);
    }

    [Fact]
    public void OpenAI_response_without_an_image_or_malformed_is_a_transient_server_error()
    {
        Assert.Equal(LlmErrorKind.ServerError, Assert.Throws<LlmException>(() => OpenAIImageGenerator.Parse("""{"data":[]}""", "openai", "m")).Kind);
        Assert.Equal(LlmErrorKind.ServerError, Assert.Throws<LlmException>(() => OpenAIImageGenerator.Parse("""{"data":[{"b64_json":"%%%"}]}""", "openai", "m")).Kind);
        Assert.Equal(LlmErrorKind.ServerError, Assert.Throws<LlmException>(() => OpenAIImageGenerator.Parse("<html>", "openai", "m")).Kind);
    }

    [Fact]
    public void OpenAI_image_filter_refusal_is_ContentFiltered()
    {
        var error = OpenAIErrors.FromHttp(400, (TimeSpan?)null,
            """{"error":{"message":"Your request was rejected by the safety system.","type":"image_generation_user_error","code":"moderation_blocked"}}""", "openai", "gpt-image-2");
        Assert.Equal(LlmErrorKind.ContentFiltered, error.Kind);
    }

    [Fact]
    public void Gemini_response_image_and_usage_from_an_edit_recording()
    {
        using var document = JsonDocument.Parse(Fixture("gemini-edit-lite.json"));
        var response = GeminiImageGenerator.Parse(document.RootElement, "vertex", "gemini-3.1-flash-lite-image");
        var image = Assert.IsType<DataContent>(Assert.Single(response.Contents));
        Assert.Equal("image/jpeg", image.MediaType);
        Assert.Equal(1_133, response.Usage!.InputTokenCount);
        Assert.Equal(13, response.Usage.InputTextTokenCount);
        Assert.Equal(1_120, response.Usage.AdditionalCounts![ZiarnoKeys.ImageInputTokens]);
        Assert.Equal(1_120, response.Usage.AdditionalCounts[ZiarnoKeys.ImageOutputTokens]);
    }

    [Fact]
    public void Gemini_missing_image_is_a_filter_refusal_or_a_server_error()
    {
        using var safety = JsonDocument.Parse("""{"candidates":[{"content":{"parts":[{"text":"I can't"}]},"finishReason":"IMAGE_SAFETY"}]}""");
        Assert.Equal(LlmErrorKind.ContentFiltered, Assert.Throws<LlmException>(() => GeminiImageGenerator.Parse(safety.RootElement, "vertex", "m")).Kind);
        using var other = JsonDocument.Parse("""{"candidates":[{"content":{"parts":[{"text":"Here is"}]},"finishReason":"STOP"}]}""");
        var error = Assert.Throws<LlmException>(() => GeminiImageGenerator.Parse(other.RootElement, "vertex", "m"));
        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.DoesNotContain("Here is", error.Message, StringComparison.Ordinal);   // the model's text stays out of exceptions
    }

    // ---------------------------------------------------------------- building requests

    [Fact]
    public void OpenAI_generation_request_fields_and_size_from_aspect_ratio()
    {
        var body = JsonNode.Parse(OpenAIImageGenerator.GenerationBody("liść", "gpt-image-2", new ZiarnoImageGenerationOptions
        {
            Count = 2, AspectRatio = "3:2", Quality = "low", Background = "transparent", MediaType = "image/webp", Compression = 150, Moderation = "low",
        }))!;
        Assert.Equal("gpt-image-2", (string?)body["model"]);
        Assert.Equal(2, (int?)body["n"]);
        Assert.Equal("1536x1024", (string?)body["size"]);
        Assert.Equal("low", (string?)body["quality"]);
        Assert.Equal("transparent", (string?)body["background"]);
        Assert.Equal("webp", (string?)body["output_format"]);
        Assert.Equal(100, (int?)body["output_compression"]);
        Assert.Equal("low", (string?)body["moderation"]);
        Assert.Null(body["input_fidelity"]);   // edit only

        Assert.Equal("1024x1536", OpenAIImageGenerator.Size(new ZiarnoImageGenerationOptions { AspectRatio = "9:16" }));
        Assert.Equal("1024x1024", OpenAIImageGenerator.Size(new ZiarnoImageGenerationOptions { AspectRatio = "1:1" }));
        Assert.Equal("2048x1152", OpenAIImageGenerator.Size(new ZiarnoImageGenerationOptions { ImageSize = new Size(2048, 1152), AspectRatio = "1:1" }));
        Assert.Null(OpenAIImageGenerator.Size(new ZiarnoImageGenerationOptions()));
    }

    [Fact]
    public async Task OpenAI_multipart_edit_with_one_image_several_images_and_a_mask()
    {
        var png = new DataContent(Png(), "image/png");
        var jpeg = new DataContent(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 }, "application/octet-stream");
        using var single = OpenAIImageGenerator.EditForm("dodaj biedronkę", "gpt-image-1.5", new ZiarnoImageGenerationOptions { InputFidelity = "high", Count = 1 }, [png]);
        var parts = await Parts(single);
        Assert.Equal(["model", "prompt", "n", "input_fidelity", "image"], parts.Select(p => p.Name));
        Assert.Equal("image/png", parts[^1].ContentType);
        Assert.Equal("image1.png", parts[^1].FileName);

        using var many = OpenAIImageGenerator.EditForm("połącz", "gpt-image-2", new ZiarnoImageGenerationOptions { Mask = png }, [png, jpeg]);
        var manyParts = await Parts(many);
        Assert.Equal(["model", "prompt", "image[]", "image[]", "mask"], manyParts.Select(p => p.Name));
        Assert.Equal("image/jpeg", manyParts[3].ContentType);   // type from the file header, not from the declaration
        Assert.Equal("image2.jpg", manyParts[3].FileName);
    }

    [Fact]
    public void Gemini_request_source_images_before_the_description_aspect_ratio_resolution_format()
    {
        var body = JsonNode.Parse(GeminiImageGenerator.Body("zmień kolor", new ZiarnoImageGenerationOptions
        {
            ImageSize = new Size(1536, 1024), Resolution = "2k", MediaType = "image/jpeg", Compression = 80,
        }, [new DataContent(Png(), "image/png")]))!;
        var parts = body["contents"]![0]!["parts"]!.AsArray();
        Assert.Equal("image/png", (string?)parts[0]!["inlineData"]!["mimeType"]);
        Assert.Equal("zmień kolor", (string?)parts[1]!["text"]);
        var config = body["generationConfig"]!;
        Assert.Equal("IMAGE", (string?)config["responseModalities"]![0]);
        Assert.Equal("3:2", (string?)config["imageConfig"]!["aspectRatio"]);
        Assert.Equal("2K", (string?)config["imageConfig"]!["imageSize"]);
        Assert.Equal("image/jpeg", (string?)config["imageConfig"]!["imageOutputOptions"]!["mimeType"]);
        Assert.Equal(80, (int?)config["imageConfig"]!["imageOutputOptions"]!["compressionQuality"]);

        Assert.Equal("16:9", GeminiImageGenerator.AspectRatio(new ZiarnoImageGenerationOptions { AspectRatio = "16:9" }));
        Assert.Equal("16:9", GeminiImageGenerator.AspectRatio(new ZiarnoImageGenerationOptions { AspectRatio = "1.85:1" }));
        Assert.Null(GeminiImageGenerator.AspectRatio(new ZiarnoImageGenerationOptions()));
        Assert.Null(JsonNode.Parse(GeminiImageGenerator.Body("x", new ZiarnoImageGenerationOptions(), []))!["generationConfig"]!["imageConfig"]);
    }

    [Fact]
    public void Sizes_and_aspect_ratios()
    {
        Assert.Equal(new Size(1536, 1024), ImageSizes.ForAspectRatio("3:2"));
        Assert.Equal(new Size(1536, 1024), ImageSizes.ForAspectRatio("16:9"));
        Assert.Equal(new Size(1024, 1536), ImageSizes.ForAspectRatio("2:3"));
        Assert.Throws<ArgumentException>(() => ImageSizes.ForAspectRatio("3x2"));
        Assert.True(ImageSizes.TryParseSize("1536X1024", out var size));
        Assert.Equal(new Size(1536, 1024), size);
        Assert.False(ImageSizes.TryParseSize("auto", out _));
        Assert.False(ImageSizes.TryParseSize("-1x5", out _));
        Assert.Equal("3:4", ImageSizes.NearestGeminiAspectRatio(1024.0 / 1365));
        Assert.Equal("image/png", ImageSizes.SniffMediaType(Png()));
        Assert.Equal("jpeg", ImageSizes.NormalizeFormat("image/jpg"));
    }

    // ---------------------------------------------------------------- validation

    [Fact]
    public void Validation_stops_startup_on_an_invalid_task_configuration()
    {
        var error = Assert.Throws<OptionsValidationException>(() =>
        {
            using var host = Host(o =>
            {
                Providers(o, "http://127.0.0.1:1/");
                o.Images.Tasks["a"] = new() { Model = "gpt-image", Quality = "ultra", Size = "duzy", AspectRatio = "szeroki", Count = 11, Compression = 101, OutputFormat = "bmp" };
                o.Images.Tasks["b"] = new() { Model = "gpt-image", Background = "transparent", OutputFormat = "jpeg" };
                o.Images.Tasks["c"] = new() { Model = "gpt-image", Fallback = ["gemini-image"], Background = "transparent" };
                o.Images.Tasks["d"] = new() { Model = "nie-ma" };
                o.Images.Tasks["e"] = new() { Model = "gemma" };
                o.Images.Tasks["f"] = new() { Model = "gemini-image", OutputFormat = "webp", TimeoutSeconds = 0 };
            });
            _ = host.GetRequiredService<IOptions<ZiarnoOptions>>().Value;
        });
        var message = string.Join("\n", error.Failures);
        Assert.Contains("Images:Tasks:a:Quality 'ultra'", message, StringComparison.Ordinal);
        Assert.Contains("Images:Tasks:a:Size 'duzy'", message, StringComparison.Ordinal);
        Assert.Contains("Images:Tasks:a:AspectRatio", message, StringComparison.Ordinal);
        Assert.Contains("Images:Tasks:a:Count", message, StringComparison.Ordinal);
        Assert.Contains("Images:Tasks:a:Compression", message, StringComparison.Ordinal);
        Assert.Contains("Images:Tasks:a:OutputFormat 'bmp'", message, StringComparison.Ordinal);
        Assert.Contains("Images:Tasks:b: a transparent background requires the png or webp format", message, StringComparison.Ordinal);
        Assert.Contains("Images:Tasks:c: model 'gemini-image' (provider 'gemini-api') does not support a transparent background", message, StringComparison.Ordinal);
        Assert.Contains("Images:Tasks:d: model 'nie-ma' does not exist in Models", message, StringComparison.Ordinal);
        Assert.Contains("Images:Tasks:e: model 'gemma': provider 'ollama' does not support images", message, StringComparison.Ordinal);
        Assert.Contains("Images:Tasks:f: model 'gemini-image' does not produce the 'webp' format", message, StringComparison.Ordinal);
        Assert.Contains("Images:Tasks:f:TimeoutSeconds", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Data_residency_of_an_image_task_covers_the_fallback_model()
    {
        var error = Assert.Throws<OptionsValidationException>(() =>
        {
            using var host = Host(o =>
            {
                Providers(o, "http://127.0.0.1:1/");
                o.Compliance.Mode = ComplianceMode.Strict;
                o.Models["gpt-image"].Residency = "eu";
                o.Images.Tasks["miks"] = new() { Model = "gpt-image", Fallback = ["gemini-image"], Residency = "eu" };
            });
            _ = host.GetRequiredService<IOptions<ZiarnoOptions>>().Value;
        });
        var failure = Assert.Single(error.Failures);
        Assert.Contains("Images:Tasks:miks: data residency 'eu' is required, but model 'gemini-image'", failure, StringComparison.Ordinal);

        // The "any" exception to the global requirement.
        using var ok = Host(o =>
        {
            Providers(o, "http://127.0.0.1:1/");
            o.Compliance.Mode = ComplianceMode.Strict;
            o.Compliance.Residency = "eu";
            o.Images.Tasks["okladka"] = new() { Model = "gemini-image", Residency = "any" };
        });
        Assert.Empty(ok.GetRequiredService<IZiarno>().Compliance.Violations);
    }

    // ---------------------------------------------------------------- pipeline

    [Fact]
    public async Task Failover_after_500_to_the_fallback_with_records_cost_and_model_state()
    {
        await using var broken = new FaultyProvider(FaultyReply.ServerError(500));
        await using var gemini = new FaultyProvider(FaultyReply.Body(Fixture("gemini-generation-lite.json")));
        using var host = Host(o =>
        {
            Providers(o, gemini.Url);
            o.Providers["broken"] = new() { Type = "OpenAI", Endpoint = broken.Url + "v1", ApiKey = "k" };
            o.Models["broken-image"] = new() { Provider = "broken", Model = "gpt-image-2", Pricing = GptImage2 };
            o.Images.Tasks["t"] = new() { Model = "broken-image", Fallback = ["gemini-image"], AspectRatio = "3:2", Quality = "low", Instructions = "Styl: płaska ilustracja." };
        });
        var ai = host.GetRequiredService<IZiarno>();
        using var usage = UsageScope.Begin();
        var response = await ai.Images("t").GenerateImagesAsync("liść", cancellationToken: Ct);
        Assert.Equal("gemini-image", response.GetModelAlias());
        var image = Assert.Single(response.GetImages());
        Assert.Equal("gemini-image", image.AdditionalProperties![ZiarnoKeys.Model]);
        Assert.Equal(1, broken.Connections);

        var openaiBody = JsonNode.Parse(broken.Requests[0].Body)!;
        Assert.Equal("1536x1024", (string?)openaiBody["size"]);
        Assert.Equal("low", (string?)openaiBody["quality"]);
        Assert.Equal("Styl: płaska ilustracja.\n\nliść", (string?)openaiBody["prompt"]);
        var geminiRequest = Assert.Single(gemini.Requests);
        Assert.Equal("/v1beta/models/gemini-3.1-flash-lite-image:generateContent", geminiRequest.Path);
        var geminiBody = JsonNode.Parse(geminiRequest.Body)!;
        Assert.Equal("3:2", (string?)geminiBody["generationConfig"]!["imageConfig"]!["aspectRatio"]);
        Assert.Null(geminiBody["generationConfig"]!["imageConfig"]!["quality"]);   // Gemini does not receive quality

        Assert.Collection(
            usage.Records,
            failed => { Assert.Equal("broken-image", failed.Model); Assert.False(failed.Success); Assert.Equal(LlmErrorKind.ServerError, failed.Error); Assert.Null(failed.Cost); },
            ok =>
            {
                Assert.Equal("gemini-image", ok.Model);
                Assert.Equal("image-generation", ok.Operation);
                Assert.Equal(1, ok.Images);
                Assert.Equal(0.0336045m, ok.Cost);
            });
        Assert.Equal(0.0336045m, response.GetCost());
        Assert.Contains(ai.ModelStatuses(), s => s.Model == "broken-image" && s.State == ModelState.Failing);
    }

    [Fact]
    public async Task Edit_with_a_mask_skips_Gemini_and_several_images_in_Gemini_are_several_requests()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture("gemini-edit-lite.json")));
        await using var openai = new FaultyProvider(FaultyReply.Body(Fixture("openai-edit-gpt-image-2.json")));
        using var host = Host(o =>
        {
            Providers(o, server.Url);
            o.Providers["openai"].Endpoint = openai.Url + "v1";
            o.Images.Tasks["miks"] = new() { Model = "gemini-image", Fallback = ["gpt-image"], InputFidelity = "high" };
        });
        var ai = host.GetRequiredService<IZiarno>();
        var source = new DataContent(Png(), "image/png");

        // Mask: Gemini does not accept it, so OpenAI is used right away without calling Gemini.
        using (var usage = UsageScope.Begin())
        {
            var edited = await ai.Images("miks").EditImageAsync(source, "dodaj biedronkę",
                new ZiarnoImageGenerationOptions { Mask = new DataContent(Png(), "image/png") }, Ct);
            Assert.Equal("gpt-image", edited.GetModelAlias());
            Assert.Empty(server.Requests);
            var request = Assert.Single(openai.Requests);
            Assert.Equal("/v1/images/edits", request.Path);
            Assert.Contains("name=mask", request.Body, StringComparison.Ordinal);
            Assert.Contains("name=input_fidelity", request.Body, StringComparison.Ordinal);
            var record = Assert.Single(usage.Records);
            Assert.Equal("image-edit", record.Operation);
            Assert.Equal(0.014182m, record.Cost);
        }

        // Three images from a provider with one image per request: three requests, summed usage, one record.
        using (var usage = UsageScope.Begin())
        {
            var three = await ai.Images("miks").EditImageAsync(source, "pomaluj na pomarańczowo", new ImageGenerationOptions { Count = 3 }, Ct);
            Assert.Equal(3, three.GetImages().Count);
            Assert.Equal(3, server.Requests.Count);
            Assert.All(server.Requests, r => Assert.Equal("image/png", (string?)JsonNode.Parse(r.Body)!["contents"]![0]!["parts"]![0]!["inlineData"]!["mimeType"]));
            var record = Assert.Single(usage.Records);
            Assert.Equal(3, record.Images);
            Assert.Equal(3 * 1_133, record.InputTokens);
            Assert.Equal(GeminiLite.Calculate(three.Usage), record.Cost);
            Assert.Equal(3 * 0.03388325m, record.Cost);   // 1133 × 0.25 + 1120 × 30 per million, three times
        }
    }

    [Fact]
    public async Task Unsatisfiable_task_image_by_address_and_missing_description()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture("gemini-generation-lite.json")));
        using var host = Host(o =>
        {
            Providers(o, server.Url);
            o.Images.Tasks["g"] = new() { Model = "gemini-image" };
        });
        var images = host.GetRequiredService<IZiarno>().Images("g");
        var mask = await Assert.ThrowsAsync<NotSupportedException>(() => images.EditImageAsync(new DataContent(Png(), "image/png"), "x",
            new ZiarnoImageGenerationOptions { Mask = new DataContent(Png(), "image/png") }, Ct));
        Assert.Contains("does not accept a mask", mask.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<NotSupportedException>(() => images.GenerateImagesAsync("x", new ZiarnoImageGenerationOptions { Background = "transparent" }, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => images.GenerateAsync(
            new ImageGenerationRequest("x", [new UriContent("https://example.com/kot.png", "image/png")]), cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => images.GenerateImagesAsync(" ", cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => images.GenerateImagesAsync("x", new ZiarnoImageGenerationOptions { Background = "red" }, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => images.GenerateImagesAsync("x", new ZiarnoImageGenerationOptions { Compression = 101 }, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => images.GenerateImagesAsync("x", new ImageGenerationOptions { MediaType = "image/bmp" }, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => images.GenerateImagesAsync("x", new ImageGenerationOptions { Count = 11 }, Ct));
        Assert.Throws<InvalidOperationException>(() => host.GetRequiredService<IZiarno>().Images("nie-ma"));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Budget_over_the_limit_stops_before_sending()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture("openai-generation-gpt-image-2.json")));
        using var host = Host(o =>
        {
            Providers(o, server.Url);
            o.Images.Tasks["t"] = new() { Model = "gpt-image", Quality = "low" };
        }, s => s.AddSingleton<ILlmBudget>(new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.001m))));
        using var payer = LlmBudget.For(new BudgetSubject("firma-a"));
        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Images("t").GenerateImagesAsync("liść", cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
        Assert.Empty(server.Requests);
    }

    /// <summary>Task timeout with a fallback: the provider is silent, and after about 1 s the fallback is used right away without retries.</summary>
    [Fact]
    public async Task Task_timeout_on_a_silent_provider_goes_straight_to_the_fallback()
    {
        await using var silent = new FaultyProvider(FaultyReply.Silent());
        await using var gemini = new FaultyProvider(FaultyReply.Body(Fixture("gemini-generation-lite.json")));
        using var host = Host(o =>
        {
            Providers(o, gemini.Url);
            o.Retry.MaxRetries = 3;
            o.Providers["openai"].Endpoint = silent.Url + "v1";
            o.Images.Tasks["t"] = new() { Model = "gpt-image", Fallback = ["gemini-image"], TimeoutSeconds = 1 };
        });
        var watch = Stopwatch.StartNew();
        var response = await host.GetRequiredService<IZiarno>().Images("t").GenerateImagesAsync("liść", cancellationToken: Ct);
        Assert.Equal("gemini-image", response.GetModelAlias());
        Assert.Equal(1, silent.Connections);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.8, 5);
    }

    [Fact]
    public async Task Missing_credentials_of_the_first_provider_go_straight_to_the_fallback()
    {
        await using var gemini = new FaultyProvider(FaultyReply.Body(Fixture("gemini-generation-lite.json")));
        using var host = Host(o =>
        {
            Providers(o, gemini.Url);
            o.FailOnMissingCredentials = false;
            o.Providers["openai"].ApiKey = null;
            o.Images.Tasks["t"] = new() { Model = "gpt-image", Fallback = ["gemini-image"] };
        });
        using var usage = UsageScope.Begin();
        var response = await host.GetRequiredService<IZiarno>().Images("t").GenerateImagesAsync("liść", cancellationToken: Ct);
        Assert.Equal("gemini-image", response.GetModelAlias());
        Assert.Equal("gemini-image", Assert.Single(usage.Records).Model);
    }

    [Fact]
    public void Task_route_for_diagnostics()
    {
        using var host = Host(o =>
        {
            Providers(o, "http://127.0.0.1:1/");
            o.Images.Tasks["plakat"] = new() { Model = "gpt-image", Fallback = ["gemini-image"], AspectRatio = "3:2" };
        });
        var route = host.GetRequiredService<IZiarno>().ImagesRoute("plakat");
        Assert.Equal(["gpt-image", "gemini-image"], route.Candidates.Select(c => c.ModelAlias));
        Assert.Equal("gpt-image-2", route.Primary.ModelId);
        Assert.Equal("3:2", route.Settings.AspectRatio);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>The smallest valid PNG header (signature + IHDR 1x1): for the file type, not for viewing.</summary>
    private static byte[] Png() =>
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0];

    private static async Task<List<(string Name, string? FileName, string? ContentType)>> Parts(MultipartFormDataContent form)
    {
        var parts = new List<(string, string?, string?)>();
        foreach (var part in form)
        {
            await part.ReadAsByteArrayAsync(Ct);
            parts.Add((part.Headers.ContentDisposition!.Name!.Trim('"'), part.Headers.ContentDisposition.FileName?.Trim('"'), part.Headers.ContentType?.MediaType));
        }

        return parts;
    }

    /// <summary>OpenAI and the Gemini API at the address of a local server, image models, and a chat model without images (Ollama).</summary>
    private static void Providers(ZiarnoOptions o, string url)
    {
        o.Retry.MaxRetries = 0;
        o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = url + "v1", ApiKey = "k", TimeoutSeconds = 5 };
        o.Providers["gemini-api"] = new() { Type = "GeminiApi", Endpoint = url + "v1beta", ApiKey = "k", TimeoutSeconds = 5 };
        o.Providers["ollama"] = new() { Type = "Ollama", Endpoint = url };
        o.Models["gpt-image"] = new() { Provider = "openai", Model = "gpt-image-2", Pricing = GptImage2 };
        o.Models["gemini-image"] = new() { Provider = "gemini-api", Model = "gemini-3.1-flash-lite-image", Pricing = GeminiLite };
        o.Models["gemma"] = new() { Provider = "ollama", Model = "gemma4:26b" };
    }

    private static ServiceProvider Host(Action<ZiarnoOptions> configure, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection();
        configureServices?.Invoke(services);
        services.AddZiarno(configure).AddOpenAI().AddGoogle().AddOllama();
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("gemini-image", "low", "4K", "gemini-generation-lite.json")]            // Gemini does not receive the quality, it receives 4K
    [InlineData("gpt-image", null, "1K", "openai-generation-gpt-image-2.json")]        // OpenAI does not receive the resolution
    public async Task Budget_estimate_counts_the_settings_the_provider_really_receives(string model, string? quality, string resolution, string fixture)
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture(fixture)));
        using var host = Host(o =>
        {
            Providers(o, server.Url);
            o.Images.Tasks["t"] = new() { Model = model, Quality = quality, Resolution = resolution };
        }, s => s.AddSingleton<ILlmBudget>(new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.06m))));
        using var payer = LlmBudget.For(new BudgetSubject("firma-a"));

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().Images("t").GenerateImagesAsync("liść", cancellationToken: Ct));

        Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
        Assert.Empty(server.Requests);
    }

    /// <summary>The task's "low" quality at Gemini without a resolution still counts as 1K, so a tight limit does not refuse.</summary>
    [Fact]
    public async Task Gemini_estimate_without_a_resolution_does_not_grow_to_the_default_quality()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture("gemini-generation-lite.json")));
        using var host = Host(o =>
        {
            Providers(o, server.Url);
            o.Images.Tasks["t"] = new() { Model = "gemini-image", Quality = "low" };
        }, s => s.AddSingleton<ILlmBudget>(new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.06m))));
        using var payer = LlmBudget.For(new BudgetSubject("firma-a"));

        var response = await host.GetRequiredService<IZiarno>().Images("t").GenerateImagesAsync("liść", cancellationToken: Ct);

        Assert.Equal("gemini-image", response.GetModelAlias());
    }

    [Theory]
    [InlineData("3:2", true)]
    [InlineData("1.5:1", true)]
    [InlineData("1:Infinity", false)]
    [InlineData("Infinity:1", false)]
    [InlineData("Infinity:Infinity", false)]
    [InlineData("NaN:1", false)]
    [InlineData("1e-300:1e300", false)]
    [InlineData("0:1", false)]
    public void Aspect_ratio_is_a_positive_finite_number(string text, bool valid)
    {
        Assert.Equal(valid, ImageSizes.TryParseAspectRatio(text, out var ratio));
        Assert.Equal(valid, ratio > 0);
    }
}
