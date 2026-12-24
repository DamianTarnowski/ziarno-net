using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Ollama;
using Ziarno.OpenAI;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// Tool preselection without a model: narrowing the list (selected + already used + required + provider tools), the conversation context
/// for the decision model, and enabling the layer in the pipeline. Selection accuracy is not covered here.
/// </summary>
public sealed class ToolPreselectionTests
{
    private static readonly JsonElement EmptySchema = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();

    private static AIFunctionDeclaration Tool(string name) => AIFunctionFactory.CreateDeclaration(name, $"Opis {name}.", EmptySchema);

    [Fact]
    public void Model_gets_selected_used_and_required_tools_in_catalog_order()
    {
        List<AITool> catalog = [.. Enumerable.Range(0, 30).Select(i => Tool($"n{i}")), new HostedWebSearchTool()];
        var options = new ChatOptions { Tools = catalog, ToolMode = ChatToolMode.RequireSpecific("n29") };
        List<ChatMessage> messages =
        [
            new(ChatRole.User, "Wystaw fakturę dla Bukietu."),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "n7")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "FV/1/2026")]),
            new(ChatRole.User, "A teraz wyślij ją mailem."),
        ];

        var narrowed = ToolPreselectionChatClient.Narrow(messages, options, ["n12", "n3"]);

        Assert.Equal(["n3", "n7", "n12", "n29", new HostedWebSearchTool().Name], narrowed.Tools!.Select(t => t.Name));
        Assert.Equal(31, options.Tools.Count); // the options of the caller (and of the tool loop) are unchanged
    }

    [Fact]
    public void Selector_in_DI_enables_preselection_in_all_tasks_except_disabled_ones()
    {
        var options = CatalogTests.Config();
        options.Tasks["ocr"].ToolPreselection = false;
        using var services = new ServiceCollection()
            .AddZiarno(o => CatalogTests.Copy(options, o))
            .AddOpenAI()
            .AddOllama()
            .Services.AddSingleton<IToolSelector, FirstTools>()
            .BuildServiceProvider();

        var ai = services.GetRequiredService<IZiarno>();

        Assert.NotNull(ai.Chat("default").GetService<ToolPreselectionChatClient>());
        Assert.Null(ai.Chat("ocr").GetService<ToolPreselectionChatClient>());
    }

    [Fact]
    public void Without_a_selector_in_DI_the_pipeline_is_unchanged()
    {
        using var services = new ServiceCollection()
            .AddZiarno(o => CatalogTests.Copy(CatalogTests.Config(), o))
            .AddOpenAI()
            .AddOllama()
            .Services.BuildServiceProvider();

        Assert.Null(services.GetRequiredService<IZiarno>().Chat("default").GetService<ToolPreselectionChatClient>());
    }

    [Fact]
    public void Forced_call_without_any_selected_function_keeps_the_full_list()
    {
        var options = new ChatOptions { Tools = [Tool("a"), Tool("b")], ToolMode = ChatToolMode.RequireAny };

        Assert.Same(options, ToolPreselectionChatClient.Narrow([new(ChatRole.User, "x")], options, []));
    }

    [Fact]
    public async Task Selection_runs_once_per_turn_again_after_a_catalog_change_and_after_an_error_the_full_catalog_stays_until_the_turn_ends()
    {
        var selector = new CountingSelector();
        var client = new ToolPreselectionChatClient(new NoModel(), selector, preselectAbove: 20);
        var turn = new ChatMessage(ChatRole.User, "Wystaw fakturę.");
        List<ChatMessage> first = [turn];
        List<ChatMessage> second = [turn, new(ChatRole.Assistant, [new FunctionCallContent("c1", "n0")]), new(ChatRole.Tool, [new FunctionResultContent("c1", "ok")])];
        var catalog = new ChatOptions { Tools = [.. Enumerable.Range(0, 25).Select(i => Tool($"n{i}"))] };
        var bigger = new ChatOptions { Tools = [.. Enumerable.Range(0, 26).Select(i => Tool($"n{i}"))] };

        var round1 = await client.NarrowAsync(first, catalog, TestContext.Current.CancellationToken);
        var round2 = await client.NarrowAsync(second, catalog, TestContext.Current.CancellationToken);
        Assert.Equal(1, selector.Calls); // second round of the same turn: the selection comes from memory
        Assert.Equal(["n0", "n1", "n2"], round1!.Tools!.Select(t => t.Name));
        Assert.Equal(["n0", "n1", "n2"], round2!.Tools!.Select(t => t.Name));

        await client.NarrowAsync(first, bigger, TestContext.Current.CancellationToken);
        Assert.Equal(2, selector.Calls); // a different catalog: a new selection

        // The same message instance at a different position (another conversation): a new selection.
        await client.NarrowAsync([new(ChatRole.Assistant, "Dzień dobry."), turn], bigger, TestContext.Current.CancellationToken);
        Assert.Equal(3, selector.Calls);

        // A shared question at the same position after another context: a new selection as well, but one per turn.
        await client.NarrowAsync([new(ChatRole.Assistant, "Good evening."), turn], bigger, TestContext.Current.CancellationToken);
        Assert.Equal(4, selector.Calls);
        var instructed = bigger.Clone();
        instructed.Instructions = "Billing";
        await client.NarrowAsync([new(ChatRole.Assistant, "Good evening."), turn], instructed, TestContext.Current.CancellationToken);
        await client.NarrowAsync([new(ChatRole.Assistant, "Good evening."), turn, new(ChatRole.Assistant, "…")], instructed, TestContext.Current.CancellationToken);
        Assert.Equal(5, selector.Calls);

        // The application reuses the message object for another question, or changes an attachment before it.
        turn.Contents = [new TextContent("Read my mail.")];
        await client.NarrowAsync([new(ChatRole.Assistant, "Good evening."), turn], instructed, TestContext.Current.CancellationToken);
        Assert.Equal(6, selector.Calls);
        foreach (var type in new[] { "application/pdf", "image/png", "image/png" })
        {
            var attached = new ChatMessage(ChatRole.User, [new DataContent(new byte[] { 1, 2, 3 }, type)]);
            await client.NarrowAsync([attached, new(ChatRole.Assistant, "Thank you."), turn], instructed, TestContext.Current.CancellationToken);
        }

        Assert.Equal(8, selector.Calls);

        selector.Fail = true;
        var failing = new ChatMessage(ChatRole.User, "Zrób przelew.");
        var failed1 = await client.NarrowAsync([failing], catalog, TestContext.Current.CancellationToken);
        var failed2 = await client.NarrowAsync([failing, new(ChatRole.Assistant, "…")], catalog, TestContext.Current.CancellationToken);
        Assert.Same(catalog, failed1);
        Assert.Same(catalog, failed2);
        Assert.Equal(9, selector.Calls); // the error is not retried in every round
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Factory_that_cannot_create_the_selector_leaves_the_full_catalog_until_the_turn_ends(bool stable)
    {
        var calls = 0;
        var fail = true;
        var client = new ToolPreselectionChatClient(new NoModel(), () =>
        {
            calls++;
            return fail ? throw new InvalidOperationException("the selector cannot be created") : new CountingSelector();
        }, preselectAbove: 0) { Stable = stable };
        var options = new ChatOptions { Tools = [.. Enumerable.Range(0, 5).Select(i => Tool($"n{i}"))] };
        List<ChatMessage> first = [new(ChatRole.User, "Issue the invoice.")];

        for (var round = 0; round < 2; round++)
        {
            var narrowed = await client.NarrowAsync(first, options, TestContext.Current.CancellationToken);
            Assert.Equal(["n0", "n1", "n2", "n3", "n4"], narrowed!.Tools!.Select(t => t.Name));
        }

        Assert.Equal(1, calls);

        // The next question tries again. A stable set only grows, so there the full catalog stays.
        fail = false;
        var next = await client.NarrowAsync([.. first, new(ChatRole.Assistant, "Done."), new(ChatRole.User, "Now send it.")], options, TestContext.Current.CancellationToken);
        Assert.Equal(stable ? 5 : 3, next!.Tools!.Count);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Factory_without_a_selector_changes_nothing(bool stable)
    {
        var client = new ToolPreselectionChatClient(new NoModel(), () => null, preselectAbove: 0) { Stable = stable };
        var options = new ChatOptions { Tools = [Tool("a")] };

        Assert.Same(options, await client.NarrowAsync([new(ChatRole.User, "x")], options, TestContext.Current.CancellationToken));
    }

    /// <summary>A selector without a model: counts calls and returns the first three tools or an error.</summary>
    private sealed class CountingSelector : IToolSelector
    {
        public int Calls { get; private set; }

        public bool Fail { get; set; }

        public Task<IReadOnlyCollection<string>> SelectAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<AITool> tools, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Fail
                ? throw new InvalidOperationException("the selector does not work")
                : Task.FromResult<IReadOnlyCollection<string>>([.. tools.Take(3).Select(t => t.Name)]);
        }
    }

    /// <summary>The layer under the tested one does not call a model (only the narrowing of the list is checked).</summary>
    private sealed class NoModel : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>A selector without a model, used only to check that the layer is in the pipeline.</summary>
    private sealed class FirstTools : IToolSelector
    {
        public Task<IReadOnlyCollection<string>> SelectAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<AITool> tools, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyCollection<string>>([.. tools.Take(3).Select(t => t.Name)]);
    }

}
