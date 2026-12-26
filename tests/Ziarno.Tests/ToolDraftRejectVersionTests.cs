using Microsoft.Extensions.AI;
using Ziarno.Tools;
using Ziarno.Tools.Execution;

namespace Ziarno.Tests;

/// <summary>Rejecting the version of a draft that the user has seen. Another session may have replaced it under the same identifier.</summary>
public sealed partial class ToolExecutionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // a store written before this method: the default implementation of the interface works
    public async Task Store_rejects_only_the_given_version_of_a_draft(bool defaultImplementation)
    {
        var clock = new DraftClock();
        var box = ItemBox();
        var memory = new InMemoryToolDraftStore(clock);
        IRejectableToolDraftStore store = defaultImplementation ? new StoreWithoutVersions(memory) : memory;
        ValueTask<bool> RejectAsync(ToolDraft version) => store.RejectAsync(Caller.Tenant, Caller.User!, DraftResource, version.Id, version.ApprovalHash, Ct);
        Task<ToolDraft?> LoadAsync(string id) => store.LoadAsync(Caller.Tenant, Caller.User!, DraftResource, id, Ct);

        var first = await CaptureDraftAsync(box, clock, new() { ["item"] = "first" });
        clock.Now = clock.Now.AddMinutes(1);
        var second = await CaptureDraftAsync(box, clock, new() { ["item"] = "second" });
        clock.Now = clock.Now.AddMinutes(1);
        var renewed = await CaptureDraftAsync(box, clock, new() { ["item"] = "second" });
        Assert.Equal((first.Id, first.Id), (second.Id, renewed.Id));

        Assert.False(await RejectAsync(first));   // the store does not know the draft
        Assert.True(memory.Save(first));
        Assert.True(memory.Replace(second));
        Assert.False(await RejectAsync(first));
        Assert.Equal(second, await LoadAsync(second.Id));

        Assert.True(memory.Save(renewed));   // the same arguments, a later proposal
        Assert.False(await RejectAsync(second));
        Assert.Equal(renewed, await LoadAsync(renewed.Id));

        Assert.True(await RejectAsync(renewed));
        Assert.Null(await LoadAsync(renewed.Id));
        Assert.False(await RejectAsync(renewed));   // already rejected
    }

    [Fact]
    public async Task Store_does_not_reject_the_given_version_once_its_execution_has_started()
    {
        var clock = new DraftClock();
        var store = new InMemoryToolDraftStore(clock);
        var draft = await CaptureDraftAsync(ItemBox(), clock, new() { ["item"] = "first" });
        Assert.True(store.Save(draft));
        Assert.True(await store.TryStartExecutionAsync(draft, Ct));

        Assert.False(await store.RejectAsync(Caller.Tenant, Caller.User!, DraftResource, draft.Id, draft.ApprovalHash, Ct));
        Assert.Equal(draft, await store.LoadAsync(Caller.Tenant, Caller.User!, DraftResource, draft.Id, Ct));
    }

    /// <summary>The comparison and the rejection are one step: in whatever order things happen, the new version stays for a decision.</summary>
    [Fact]
    public async Task Rejecting_an_old_version_while_it_is_being_replaced_never_takes_the_new_one()
    {
        var clock = new DraftClock();
        var box = ItemBox();
        var first = await CaptureDraftAsync(box, clock, new() { ["item"] = "first" });
        var second = await CaptureDraftAsync(box, clock, new() { ["item"] = "second" });
        for (var i = 0; i < 200; i++)
        {
            var store = new InMemoryToolDraftStore(clock);
            Assert.True(store.Save(first));
            using var start = new Barrier(2);
            var replacing = Task.Run(() =>
            {
                start.SignalAndWait(Ct);
                return store.Replace(second);
            }, Ct);
            var rejecting = Task.Run(async () =>
            {
                start.SignalAndWait(Ct);
                return await store.RejectAsync(Caller.Tenant, Caller.User!, DraftResource, first.Id, first.ApprovalHash, Ct);
            }, Ct);

            Assert.True(await replacing);
            await rejecting;
            Assert.Equal(second, await store.LoadAsync(Caller.Tenant, Caller.User!, DraftResource, second.Id, Ct));
        }
    }

    private static Toolbox ItemBox() => new Toolbox().Write(
        AIFunctionFactory.Create((string item) => "saved " + item, "write", "Synthetic write.").WithJournal(new MemoryJournal(), Options()), trusted: true);

    /// <summary>A store of an application written before a rejection knew the version.</summary>
    private sealed class StoreWithoutVersions(InMemoryToolDraftStore inner) : IRejectableToolDraftStore
    {
        public Task<ToolDraft?> LoadAsync(string tenant, string actor, ToolDraftResource resource, string id, CancellationToken ct = default) =>
            inner.LoadAsync(tenant, actor, resource, id, ct);

        public ValueTask<bool> RejectAsync(string tenant, string actor, ToolDraftResource resource, string id, CancellationToken ct = default) =>
            inner.RejectAsync(tenant, actor, resource, id, ct);
    }
}
