using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Extraction;
using Ziarno.Generation;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>A type outside the source generator context of the tests (<see cref="ExtractedDocumentJson"/> does not know it).</summary>
public sealed record TypeOutsideJsonContext(string Nazwa);

/// <summary>
/// JSON settings: <c>ExtractAsync</c> and <c>GenerateAsync</c> without metadata of the result type (options without
/// <c>TypeInfoResolver</c>, or a context without <c>[JsonSerializable(typeof(T))]</c>) fail with a clear <see cref="ArgumentException"/>
/// before a paid model call is made. The model is a local <see cref="FaultyProvider"/>; no request may reach it.
/// </summary>
public sealed class StructuredOutputTypeMetadataTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ChatMessage[] Document => [new(ChatRole.User, "Faktura FV/1/2026, do zapłaty 123,00 zł.")];

    private static ServiceProvider Host(FaultyProvider provider)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["lokalny"] = new() { Type = "OpenAI", Endpoint = provider.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Models["luna"] = new() { Provider = "lokalny", Model = "gpt-6-luna", MaxOutputTokens = 256 };
            o.Tasks["odczyt"] = new() { Model = "luna" };
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    public static TheoryData<string> Cases => ["bez-resolvera", "poza-kontekstem"];

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ExtractAsync_without_type_metadata_gives_a_clear_error_before_the_call(string variant)
    {
        await using var provider = new FaultyProvider(FaultyReply.ServerError());
        await using var host = Host(provider);
        var ai = host.GetRequiredService<IZiarno>();
        var options = new ExtractionOptions { Tasks = ["odczyt"] };

        var error = variant == "bez-resolvera"
            ? await Assert.ThrowsAsync<ArgumentException>(() => ai.ExtractAsync<ExtractedDocument>(Document, _ => [], new JsonSerializerOptions(), options, Ct))
            : await Assert.ThrowsAsync<ArgumentException>(() => ai.ExtractAsync<TypeOutsideJsonContext>(Document, _ => [], ExtractedDocumentJson.Default.Options, options, Ct));

        TestContext.Current.TestOutputHelper?.WriteLine($"{error.Message}\ncause: {error.InnerException?.GetType().Name}: {error.InnerException?.Message}");
        Assert.Equal("serializerOptions", error.ParamName);
        Assert.Contains("[JsonSerializable(typeof(", error.Message, StringComparison.Ordinal);
        Assert.Contains("TypeInfoResolver", error.Message, StringComparison.Ordinal);
        Assert.Contains("The model was not called", error.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<SystemException>(error.InnerException);
        Assert.Empty(provider.Requests);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task GenerateAsync_without_type_metadata_gives_a_clear_error_before_the_call(string variant)
    {
        await using var provider = new FaultyProvider(FaultyReply.ServerError());
        await using var host = Host(provider);
        var ai = host.GetRequiredService<IZiarno>();

#pragma warning disable ZIARNO018
        var error = variant == "bez-resolvera"
            ? await Assert.ThrowsAsync<ArgumentException>(() => ai.GenerateAsync(Document, new JsonSerializerOptions(),
                new GenerationOptions<ExtractedDocument> { Task = "odczyt" }, Ct))
            : await Assert.ThrowsAsync<ArgumentException>(() => ai.GenerateAsync(Document, ExtractedDocumentJson.Default.Options,
                new GenerationOptions<TypeOutsideJsonContext> { Task = "odczyt" }, Ct));
#pragma warning restore ZIARNO018

        Assert.Contains("GenerateAsync<", error.Message, StringComparison.Ordinal);
        Assert.Contains("[JsonSerializable(typeof(", error.Message, StringComparison.Ordinal);
        Assert.Empty(provider.Requests);
    }

    [Fact]
    public async Task Options_with_a_context_pass_the_check()
    {
        // The valid path still reaches the model (here: a local 500, so the result holds a failed attempt).
        await using var provider = new FaultyProvider(FaultyReply.ServerError());
        await using var host = Host(provider);

        var result = await host.GetRequiredService<IZiarno>().ExtractAsync<ExtractedDocument>(Document, _ => [], ExtractedDocumentJson.Default.Options,
            new ExtractionOptions { Tasks = ["odczyt"] }, Ct);

        var attempt = Assert.Single(result.Attempts);
        Assert.Equal(ExtractionFailure.ModelError, attempt.Failure);
        Assert.NotNull(attempt.ErrorKind);
        Assert.False(result.OutputTruncated);
        Assert.Single(provider.Requests);
    }
}
