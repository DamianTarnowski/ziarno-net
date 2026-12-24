using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>Creation, sharing and disposal of provider clients. The provider here is plumbing: it answers with its own name and timeout.</summary>
public sealed class ProviderClientLifetimeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Provider_names_and_timeouts_do_not_mix_up_clients()
    {
        var provider = new CountingProvider();
        await using var host = Host(provider, o =>
        {
            // The name of the second provider looks like the first one with a timeout.
            o.Providers["a"] = new() { Type = "Counting" };
            o.Providers["a|7|"] = new() { Type = "Counting" };
            o.Models["a"] = new() { Provider = "a", Model = "m" };
            o.Models["b"] = new() { Provider = "a|7|", Model = "m" };
            o.Tasks["default"] = new() { Model = "b" };
            o.Tasks["timed"] = new() { Model = "a", TimeoutSeconds = 7 };
        });
        var ai = host.GetRequiredService<IZiarno>();

        Assert.Equal("a|7|", (await ai.Chat().GetResponseAsync("x", cancellationToken: Ct)).Text);
        Assert.Equal("a", (await ai.Chat("timed").GetResponseAsync("x", cancellationToken: Ct)).Text);
    }

    [Fact]
    public async Task Clients_are_disposed_once_with_the_container()
    {
        var provider = new CountingProvider();
        await using (var host = Host(provider, o =>
        {
            o.Providers["a"] = new() { Type = "Counting" };
            o.Models["a"] = new() { Provider = "a", Model = "m" };
            o.Tasks["default"] = new() { Model = "a" };
            o.Tasks["second"] = new() { Model = "a" };
            o.Tasks["timed"] = new() { Model = "a", TimeoutSeconds = 7 };
            o.Embeddings["default"] = new() { Provider = "a", Model = "e", Dimensions = 1 };
        }))
        {
            var ai = host.GetRequiredService<IZiarno>();
            foreach (var task in new[] { "default", "second", "timed" })
            {
                await ai.Chat(task).GetResponseAsync("x", cancellationToken: Ct);
            }

            await ai.Embeddings().GenerateAsync(["x"], cancellationToken: Ct);
            Assert.Equal(3, provider.Created.Count);   // chat, chat with its own timeout, embeddings
            Assert.All(provider.Created, c => Assert.Equal(0, c.Disposals));
        }

        Assert.All(provider.Created, c => Assert.Equal(1, c.Disposals));
    }

    /// <summary>The container disposes the pipelines it handed out as well; the provider's client below them still has one owner.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clients_behind_injected_interfaces_are_disposed_once(bool telemetry)
    {
        var provider = new CountingProvider();
        await using (var host = Host(provider, o =>
        {
            o.Telemetry = telemetry;
            o.Providers["a"] = new() { Type = "Counting" };
            o.Models["a"] = new() { Provider = "a", Model = "m" };
            o.Tasks["default"] = new() { Model = "a" };
            o.Embeddings["default"] = new() { Provider = "a", Model = "e", Dimensions = 1 };
        }))
        {
            await host.GetRequiredService<IChatClient>().GetResponseAsync("x", cancellationToken: Ct);
            await host.GetRequiredKeyedService<IChatClient>("default").GetResponseAsync("x", cancellationToken: Ct);
            await host.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>().GenerateAsync(["x"], cancellationToken: Ct);
            await host.GetRequiredKeyedService<IEmbeddingGenerator<string, Embedding<float>>>("default").GenerateAsync(["x"], cancellationToken: Ct);
        }

        Assert.Equal(2, provider.Created.Count);
        Assert.All(provider.Created, c => Assert.Equal(1, c.Disposals));
    }

    /// <summary>Every telemetry client registers its own trace source in the process, so a disposed container must not leave it there.</summary>
    [Fact]
    public async Task Trace_sources_end_with_the_container()
    {
        var provider = new CountingProvider();
        ActivitySource chat, embeddings;
        await using (var host = Host(provider, o =>
        {
            o.Providers["a"] = new() { Type = "Counting" };
            o.Models["a"] = new() { Provider = "a", Model = "m" };
            o.Tasks["default"] = new() { Model = "a" };
            o.Embeddings["default"] = new() { Provider = "a", Model = "e", Dimensions = 1 };
        }))
        {
            var ai = host.GetRequiredService<IZiarno>();
            chat = Assert.IsType<ActivitySource>(ai.Chat().GetService(typeof(ActivitySource)));
            embeddings = Assert.IsType<ActivitySource>(ai.Embeddings().GetService(typeof(ActivitySource)));
            await ai.Chat().GetResponseAsync("x", cancellationToken: Ct);
            await ai.Embeddings().GenerateAsync(["x"], cancellationToken: Ct);
            // The clients are shared, so disposing one in the application does not turn off the traces of the others.
            ai.Chat().Dispose();
            ai.Embeddings().Dispose();
            using var during = Listener();
            Assert.True(chat.HasListeners());
            Assert.True(embeddings.HasListeners());
            Assert.All(provider.Created, c => Assert.Equal(0, c.Disposals));
        }

        using var after = Listener();
        Assert.False(chat.HasListeners());
        Assert.False(embeddings.HasListeners());
        Assert.All(provider.Created, c => Assert.Equal(1, c.Disposals));

        static ActivityListener Listener()
        {
            var listener = new ActivityListener { ShouldListenTo = source => source.Name == ZiarnoTelemetry.SourceName };
            ActivitySource.AddActivityListener(listener);
            return listener;
        }
    }

    /// <summary>A pipeline built while the container is being disposed must not leave its trace source in the process.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pipeline_built_during_the_disposal_is_refused(bool embeddings)
    {
        var provider = new CountingProvider();
        await using var host = Host(provider, o =>
        {
            o.Providers["a"] = new() { Type = "Counting" };
            o.Models["a"] = new() { Provider = "a", Model = "m" };
            o.Tasks["default"] = new() { Model = "a" };
            o.Embeddings["default"] = new() { Provider = "a", Model = "e", Dimensions = 1 };
        });
        var ai = host.GetRequiredService<IZiarno>();
        provider.OnCreate = ((IDisposable)ai).Dispose;

        Assert.Throws<ObjectDisposedException>(() => embeddings ? (object)ai.Embeddings() : ai.Chat());
    }

    [Fact]
    public async Task Parallel_first_uses_create_one_client_and_a_failed_creation_is_repeated()
    {
        using var cache = new ProviderClientCache();
        var created = 0;
        var clients = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => cache.Get("p", () =>
        {
            Interlocked.Increment(ref created);
            Thread.Sleep(20);
            return new object();
        }), Ct)));

        Assert.Equal(1, created);
        Assert.Single(clients.Distinct());
        Assert.Same(clients[0], cache.Get("P", () => new object()));

        Assert.Throws<InvalidOperationException>(() => cache.Get<object>("q", () => throw new InvalidOperationException("no key yet")));
        Assert.NotNull(cache.Get("q", () => new object()));
    }

    private static ServiceProvider Host(CountingProvider provider, Action<ZiarnoOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddZiarno(configure);
        services.AddSingleton<IZiarnoProvider>(provider);
        return services.BuildServiceProvider();
    }

    private sealed class CountingProvider : IZiarnoProvider
    {
        public List<Client> Created { get; } = [];
        public Action? OnCreate { get; set; }
        public IReadOnlyCollection<string> Types => ["Counting"];

        public IChatClient CreateChatClient(ProviderContext context) => Add(new Client(context.Name));

        public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ProviderContext context, EmbeddingRoute route) => Add(new Client(context.Name));

        private Client Add(Client client)
        {
            Created.Add(client);
            OnCreate?.Invoke();
            return client;
        }
    }

    private sealed class Client(string name) : IChatClient, IEmbeddingGenerator<string, Embedding<float>>
    {
        private int _disposals;

        public int Disposals => _disposals;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, name)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(_ => new Embedding<float>(new float[] { 1f }))));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() => Interlocked.Increment(ref _disposals);
    }
}
