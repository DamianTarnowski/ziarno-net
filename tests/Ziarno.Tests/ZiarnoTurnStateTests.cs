using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.OpenAI;

namespace Ziarno.Tests;

/// <summary>Metadata codec on unmodified recordings of three providers; no LLM client or mock and no network.</summary>
public sealed class ZiarnoTurnStateTests
{
    [Theory]
    [InlineData("openai")]
    [InlineData("google")]
    [InlineData("anthropic")]
    public void Capture_and_restore_preserve_the_native_turn_from_an_authentic_recording(string provider)
    {
        var original = Recorded(provider);
        var state = ZiarnoTurnState.Capture(original);
        Assert.True(state.HasValue);
        var originalProperties = original.AdditionalProperties!;
        JsonElement saved;
        using (var database = JsonDocument.Parse(state.Value.GetRawText())) saved = database.RootElement.Clone();
        var restored = new ChatMessage(original.Role, [.. original.Contents]);
        ZiarnoTurnState.Restore(restored, saved);
        originalProperties.Remove(ZiarnoKeys.ReasoningTokens);   // a number for the compaction threshold, not a part of the turn for the provider
        Assert.Equal(originalProperties.Count, restored.AdditionalProperties!.Count);
        foreach (var property in originalProperties)
            Assert.Equal(property.Value, restored.AdditionalProperties[property.Key]);
        Assert.True(JsonNode.DeepEquals(Build(provider, original), Build(provider, restored)));
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("google")]
    [InlineData("anthropic")]
    public void State_does_not_serialize_other_properties_and_restore_does_not_change_them(string provider)
    {
        var message = Recorded(provider);
        var opaque = new object();
        message.AdditionalProperties!["app.object"] = opaque;
        message.AdditionalProperties["ziarno.unrecognized.private"] = "nie zapisuj";
        var state = ZiarnoTurnState.Capture(message)!.Value;
        Assert.DoesNotContain("app.object", state.GetRawText());
        Assert.DoesNotContain("nie zapisuj", state.GetRawText());
        var restored = new ChatMessage(ChatRole.Assistant, [.. message.Contents])
        {
            AdditionalProperties = new() { ["app.object"] = opaque, ["app.marker"] = "keep" },
        };
        ZiarnoTurnState.Restore(restored, state);
        Assert.Same(opaque, restored.AdditionalProperties!["app.object"]);
        Assert.Equal("keep", restored.AdditionalProperties["app.marker"]);
    }

    [Fact]
    public void Missing_metadata_gives_null_and_does_not_touch_the_map()
    {
        var message = new ChatMessage(ChatRole.User, "Pytanie") { AdditionalProperties = new() { ["app"] = 42 } };
        var before = message.AdditionalProperties;
        Assert.Null(ZiarnoTurnState.Capture(message));
        Assert.Same(before, message.AdditionalProperties);
        Assert.Equal(42, before["app"]);
    }

    [Fact]
    public void Restore_null_removes_the_old_replay_and_keeps_the_application_map()
    {
        var message = Recorded("openai");
        message.AdditionalProperties!["app"] = "keep";
        message.AdditionalProperties["ZIARNO.GOOGLE.CONTENT"] = "stary alias";
        ZiarnoTurnState.Restore(message, null);
        Assert.Single(message.AdditionalProperties!);
        Assert.Equal("keep", message.AdditionalProperties!["app"]);
        using var jsonNull = JsonDocument.Parse("null");
        ZiarnoTurnState.Restore(message, jsonNull.RootElement);
        Assert.Single(message.AdditionalProperties!);
    }

    [Fact]
    public void Restore_also_replaces_an_earlier_different_provider()
    {
        var target = Recorded("openai");
        var source = Recorded("google");
        var contents = target.Contents;
        target.AdditionalProperties!["ZIARNO.ANTHROPIC.CONTENT"] = "stary alias";
        ZiarnoTurnState.Restore(target, ZiarnoTurnState.Capture(source));
        Assert.Same(contents, target.Contents);
        Assert.False(target.AdditionalProperties!.ContainsKey(ResponsesRequest.OutputKey));
        Assert.DoesNotContain(target.AdditionalProperties.Keys, key => key.Equals("ziarno.anthropic.content", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(source.AdditionalProperties![GeminiRequest.ContentKey], target.AdditionalProperties[GeminiRequest.ContentKey]);
    }

    [Fact]
    public void Data_from_a_json_element_string_is_supported_after_MEAI_history()
    {
        var original = Recorded("google");
        var json = JsonSerializer.Serialize(original, AIJsonUtilities.DefaultOptions);
        var fromDatabase = JsonSerializer.Deserialize<ChatMessage>(json, AIJsonUtilities.DefaultOptions)!;
        Assert.IsType<JsonElement>(fromDatabase.AdditionalProperties![GeminiRequest.ContentKey]);
        var target = new ChatMessage(fromDatabase.Role, [.. fromDatabase.Contents]);
        ZiarnoTurnState.Restore(target, ZiarnoTurnState.Capture(fromDatabase));
        Assert.True(JsonNode.DeepEquals(Build("google", original), Build("google", target)));
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("google")]
    [InlineData("anthropic")]
    public void Editing_the_visible_message_still_rejects_the_old_replay_at_the_provider(string provider)
    {
        var original = Recorded(provider);
        var edited = new ChatMessage(ChatRole.Assistant, "Treść świadomie zredagowana przez aplikację.");
        ZiarnoTurnState.Restore(edited, ZiarnoTurnState.Capture(original));
        var plain = new ChatMessage(edited.Role, [.. edited.Contents]);
        Assert.True(JsonNode.DeepEquals(Build(provider, plain), Build(provider, edited)));
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("google")]
    [InlineData("anthropic")]
    public void Binding_to_another_resource_still_degrades_the_replay_instead_of_sending_opaque_data(string provider)
    {
        var original = Recorded(provider);
        var restored = new ChatMessage(original.Role, [.. original.Contents]);
        ZiarnoTurnState.Restore(restored, ZiarnoTurnState.Capture(original));
        Assert.True(JsonNode.DeepEquals(Build(provider, new ChatMessage(original.Role, [.. original.Contents]), otherProvider: true),
            Build(provider, restored, otherProvider: true)));
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("google")]
    public void Binding_to_another_model_still_degrades_the_replay(string provider)
    {
        var original = Recorded(provider);
        var restored = new ChatMessage(original.Role, [.. original.Contents]);
        ZiarnoTurnState.Restore(restored, ZiarnoTurnState.Capture(original));
        Assert.True(JsonNode.DeepEquals(Build(provider, new ChatMessage(original.Role, [.. original.Contents]), otherModel: true),
            Build(provider, restored, otherModel: true)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Unsupported_version_is_refused_atomically(int version)
    {
        var message = Recorded("openai");
        var node = JsonNode.Parse(ZiarnoTurnState.Capture(message)!.Value.GetRawText())!;
        node["version"] = version;
        RefuseUnchanged(message, node.ToJsonString());
    }

    [Fact]
    public void Unknown_keys_and_a_partial_provider_are_refused_atomically()
    {
        var message = Recorded("google");
        var state = ZiarnoTurnState.Capture(message)!.Value.GetRawText();
        var unknown = JsonNode.Parse(state)!;
        unknown["properties"]!["ziarno.tool.context"] = "nieufny opis";
        RefuseUnchanged(message, unknown.ToJsonString());
        var partial = JsonNode.Parse(state)!;
        partial["properties"]!.AsObject().Remove(GeminiRequest.ContentProviderKey);
        RefuseUnchanged(message, partial.ToJsonString());
        RefuseUnchanged(message, "{\"version\":1,\"properties\":{}}");
        message.AdditionalProperties!.Remove(GeminiRequest.ContentProviderKey);
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.Capture(message));
    }

    [Fact]
    public void Duplicate_fields_are_refused_before_the_message_changes()
    {
        var message = Recorded("google");
        var state = ZiarnoTurnState.Capture(message)!.Value;
        var properties = state.GetProperty("properties").GetRawText();
        RefuseUnchanged(message, "{\"version\":1,\"version\":1,\"properties\":" + properties + "}");
        var first = state.GetProperty("properties").EnumerateObject().First();
        var duplicate = properties[..^1] + ",\"" + first.Name + "\":" + first.Value.GetRawText() + "}";
        RefuseUnchanged(message, "{\"version\":1,\"properties\":" + duplicate + "}");
    }

    [Fact]
    public void Limits_types_role_and_UTF16_do_not_change_the_state()
    {
        var message = Recorded("openai");
        var state = ZiarnoTurnState.Capture(message)!.Value.GetRawText();
        RefuseUnchanged(message, "{" + new string(' ', ZiarnoTurnState.MaxStateBytes) + state[1..]);
        var invalidType = JsonNode.Parse(state)!;
        invalidType["properties"]![ResponsesRequest.OutputKey] = 123;
        RefuseUnchanged(message, invalidType.ToJsonString());
        var notAssistant = new ChatMessage(ChatRole.User, "Nie jest turą asystenta.");
        using var valid = JsonDocument.Parse(state);
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.Restore(notAssistant, valid.RootElement));
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.Restore(message, default(JsonElement)));
        message.AdditionalProperties![ResponsesRequest.OutputKey] = "\ud800";
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.Capture(message));
        message.AdditionalProperties[ResponsesRequest.OutputKey] = new string('ą', ZiarnoTurnState.MaxStateBytes);
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.Capture(message));
    }

    [Fact]
    public void Limit_includes_character_expansion_by_JSON_serialization()
    {
        var message = Recorded("google");
        // This is a binding metadata error, not an invented model response. The native content still comes from the recording.
        message.AdditionalProperties![GeminiRequest.ContentProviderKey] = new string('<', ZiarnoTurnState.MaxStateBytes / 4);
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.Capture(message));
    }

    [Fact]
    public void Invalid_native_json_is_refused_and_the_original_stays_intact()
    {
        var message = Recorded("google");
        var state = JsonNode.Parse(ZiarnoTurnState.Capture(message)!.Value.GetRawText())!;
        state["properties"]![GeminiRequest.ContentKey] = "{}";
        RefuseUnchanged(message, state.ToJsonString());
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("google")]
    [InlineData("anthropic")]
    public void Compressed_capture_and_restore_preserve_the_native_turn_from_an_authentic_recording(string provider)
    {
        var original = Recorded(provider);
        var rawBytes = System.Text.Encoding.UTF8.GetByteCount(ZiarnoTurnState.Capture(original)!.Value.GetRawText());
        var compressed = ZiarnoTurnState.CaptureCompressed(original);
        Assert.NotNull(compressed);
        // The default state on the server is Brotli ZTS1 on both TFMs (readable on net10.0); Zstandard ZTS2 only when chosen explicitly.
        Assert.Equal("ZTS1", System.Text.Encoding.ASCII.GetString(compressed!.AsSpan(0, 4)));
        Assert.True(compressed.Length < rawBytes, $"Expected compression below {rawBytes} B, got {compressed.Length} B.");

        var restored = new ChatMessage(original.Role, [.. original.Contents])
        {
            AdditionalProperties = new() { ["app.local"] = "zachowaj" },
        };
        ZiarnoTurnState.RestoreCompressed(restored, compressed);
        Assert.Equal("zachowaj", restored.AdditionalProperties["app.local"]);
        Assert.True(JsonNode.DeepEquals(Build(provider, original), Build(provider, restored)));

        var smallest = ZiarnoTurnState.CaptureCompressed(original, System.IO.Compression.CompressionLevel.SmallestSize);
        var restoredSmallest = new ChatMessage(original.Role, [.. original.Contents]);
        ZiarnoTurnState.RestoreCompressed(restoredSmallest, smallest);
        Assert.True(JsonNode.DeepEquals(Build(provider, original), Build(provider, restoredSmallest)));

#if NET11_0_OR_GREATER
        // Explicit Zstandard (ZTS2) on net11.0 also round-trips unchanged.
        var explicitZstd = ZiarnoTurnState.CaptureCompressed(original, ZiarnoTurnStateCompression.Zstandard)!;
        Assert.Equal("ZTS2", System.Text.Encoding.ASCII.GetString(explicitZstd.AsSpan(0, 4)));
        var restoredZstd = new ChatMessage(original.Role, [.. original.Contents]);
        ZiarnoTurnState.RestoreCompressed(restoredZstd, explicitZstd.AsSpan());
        Assert.True(JsonNode.DeepEquals(Build(provider, original), Build(provider, restoredZstd)));
#endif
    }

    [Fact]
    public void Compressed_state_is_protected_against_a_decompression_bomb_and_corruption_atomically()
    {
        var noReplay = new ChatMessage(ChatRole.User, "Pytanie");
        Assert.Null(ZiarnoTurnState.CaptureCompressed(noReplay));

        var message = Recorded("openai");
        message.AdditionalProperties!["app.keep"] = "tak";
        var originalOutput = message.AdditionalProperties[ResponsesRequest.OutputKey];

        // A decompression bomb (> MaxStateBytes when unpacked, a fraction of a kilobyte on the wire) is refused without unbounded allocation
        // and without changes to the message.
        byte[] bombFrame;
        using (var bombOut = new MemoryStream())
        {
#if NET11_0_OR_GREATER
            bombOut.Write("ZTS2"u8);
            using (var zstd = new System.IO.Compression.ZstandardStream(bombOut, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
            {
                zstd.Write(new byte[ZiarnoTurnState.MaxStateBytes + 65_536]);
            }
#else
            bombOut.Write("ZTS1"u8);
            using (var brotli = new System.IO.Compression.BrotliStream(bombOut, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
            {
                brotli.Write(new byte[ZiarnoTurnState.MaxStateBytes + 65_536]);
            }
#endif
            bombFrame = bombOut.ToArray();
        }

        Assert.True(bombFrame.Length < 4096);
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.RestoreCompressed(message, bombFrame));
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.RestoreCompressed(message, ReadOnlySpan<byte>.Empty));
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.RestoreCompressed(message, "ZTS9nieznany"u8));
#if NET11_0_OR_GREATER
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.RestoreCompressed(message, "ZTS2uszkodzone_bajty"u8));
#else
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.RestoreCompressed(message, "ZTS2wymaga_net11"u8));
#endif
        Assert.Equal(originalOutput, message.AdditionalProperties[ResponsesRequest.OutputKey]);
        Assert.Equal("tak", message.AdditionalProperties["app.keep"]);

        // A null value clears the replay metadata and keeps the application properties.
        ZiarnoTurnState.RestoreCompressed(message, (byte[]?)null);
        Assert.Single(message.AdditionalProperties);
        Assert.Equal("tak", message.AdditionalProperties["app.keep"]);
    }

    private static void RefuseUnchanged(ChatMessage message, string raw)
    {
        var map = message.AdditionalProperties;
        var contents = message.Contents;
        using var state = JsonDocument.Parse(raw);
        Assert.Throws<ArgumentException>(() => ZiarnoTurnState.Restore(message, state.RootElement));
        Assert.Same(map, message.AdditionalProperties);
        Assert.Same(contents, message.Contents);
    }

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

    private static JsonNode Build(string provider, ChatMessage message, bool otherProvider = false, bool otherModel = false) => provider switch
    {
        "openai" => ResponsesRequest.Build([message], new() { ModelId = otherModel ? "other-model" : "gpt-6.1-sol-eu" },
            ResponsesRequestTests.Settings with { ProviderName = otherProvider ? "other-resource" : "azure" }, stream: false),
        "google" => GeminiRequest.Build([message], new() { ModelId = otherModel ? "other-model" : "gemini-3.8-flash" }, otherProvider ? "other-resource" : "vertex"),
        _ => AnthropicRequest.Build([message], new() { ModelId = "claude-haiku-5-5" }, new AnthropicSettings(
            otherProvider ? "other-resource" : "anthropic", new Uri("https://api.anthropic.com/"), "unused-parser-setting", "2023-06-01",
            true, true, true, 0, 0, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)), stream: false, useFallback: false),
    };

    [Fact]
    public void Turn_record_of_a_pinned_Responses_route_returns_to_the_same_route_and_null_removes_its_marker()
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "responses-reasoning-function-call.json")));
        var settings = ResponsesRequestTests.Settings with { ResponsesScope = "revision-1" };
        var options = new ChatOptions { ModelId = "gpt-6.1-sol-eu" };
        var original = Assert.Single(ResponsesParser.Parse(document.RootElement, settings.ProviderName, "gpt-6.1-sol-eu", "revision-1").Messages);
        var before = ResponsesRequest.Build([original], options, settings, stream: false);

        var restored = new ChatMessage(original.Role, [.. original.Contents]);
        ZiarnoTurnState.Restore(restored, ZiarnoTurnState.Capture(original));

        // The scope is a part of the record; without it the request would be refused as a turn from another route.
        var after = ResponsesRequest.Build([restored], options, settings, stream: false);
        Assert.True(JsonNode.DeepEquals(before, after));

        // Another revision still stops the send.
        var other = settings with { ResponsesScope = "revision-2" };
        Assert.Throws<LlmException>(() => ResponsesRequest.Build([restored], options, other, stream: false));

        ZiarnoTurnState.Restore(original, null);
        Assert.False(original.AdditionalProperties?.ContainsKey(ResponsesRouteBinding.HistoryKey) == true);
    }
}
