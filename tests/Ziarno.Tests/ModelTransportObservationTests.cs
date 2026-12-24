using Microsoft.Extensions.AI;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>HTTP transport and metric attribution, without an LLM client and without model responses.</summary>
public sealed class ModelTransportObservationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static LlmUsageRecord Record() => new() { Task = "transport", Model = "test", Provider = "loopback" };
    private static BatchTests.RouteServer Server() => new((_, path, _) => new(path == "/bad" ? 400 : 200, "text/plain", ""));

    private static async Task SendAsync(HttpClient http, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await ProviderHttp.SendAsync(http, request, TimeSpan.FromSeconds(15), "transport-test", "counter", Ct);
    }

    [Fact]
    public async Task Real_200_and_400_are_two_attempts_of_one_record()
    {
        using var server = Server();
        using var http = new HttpClient();
        var round = ModelTransportObservation.NewRound(Ct);
        using var scope = round.Enter();
        using var counter = ModelTransportObservation.Start(supported: true);
        using (counter.Enter())
        {
            await SendAsync(http, server.Url + "bad");
            await SendAsync(http, server.Url);
        }

        var record = counter.Attribute(Record());

        Assert.Equal(2L, record.ModelTransportAttempts);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task Three_parallel_sends_that_form_a_batch_have_the_full_sum()
    {
        using var server = Server();
        using var http = new HttpClient();
        var round = ModelTransportObservation.NewRound(Ct);
        using var scope = round.Enter();
        using var counter = ModelTransportObservation.Start(supported: true);
        using (counter.Enter()) await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => SendAsync(http, server.Url)));

        Assert.Equal(3L, counter.Attribute(Record()).ModelTransportAttempts);
        Assert.Equal(3, server.Requests.Count);
    }

    [Fact]
    public async Task Incomplete_observation_does_not_turn_into_a_known_partial_sum()
    {
        using var server = Server();
        using var http = new HttpClient();
        var round = ModelTransportObservation.NewRound(Ct);
        using var scope = round.Enter();
        using (var unknown = ModelTransportObservation.Start(supported: false))
            using (unknown.Enter()) await SendAsync(http, server.Url);
        using var known = ModelTransportObservation.Start(supported: true);
        using (known.Enter()) await SendAsync(http, server.Url);
        var metadata = new AdditionalPropertiesDictionary();
        known.Transfer(metadata);

        Assert.Null(round.Attribute(Record(), ModelTransportObservation.Read(metadata)).ModelTransportAttempts);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task Failed_attempt_without_a_record_carries_over_to_the_next_existing_record()
    {
        using var server = Server();
        using var http = new HttpClient();
        var round = ModelTransportObservation.NewRound(Ct);
        using var scope = round.Enter();
        using (var failed = ModelTransportObservation.Start(supported: true))
            using (failed.Enter()) await SendAsync(http, server.Url + "bad");
        using var success = ModelTransportObservation.Start(supported: true);
        using (success.Enter()) await SendAsync(http, server.Url);
        var metadata = new AdditionalPropertiesDictionary();
        success.Transfer(metadata);

        Assert.Equal(2L, round.Attribute(Record(), ModelTransportObservation.Read(metadata)).ModelTransportAttempts);
    }

    [Fact]
    public async Task Abandoned_and_winning_records_do_not_duplicate_the_same_attempts()
    {
        using var server = Server();
        using var http = new HttpClient();
        var round = ModelTransportObservation.NewRound(Ct);
        using var scope = round.Enter();
        using (var failed = ModelTransportObservation.Start(supported: true))
            using (failed.Enter()) await SendAsync(http, server.Url + "bad");
        using var winner = ModelTransportObservation.Start(supported: true);
        using var loser = ModelTransportObservation.Start(supported: true);
        using (winner.Enter()) await SendAsync(http, server.Url);
        using (loser.Enter()) await SendAsync(http, server.Url);
        var metadata = new AdditionalPropertiesDictionary();
        winner.Transfer(metadata);
        var abandoned = loser.Attribute(Record() with { Operation = "abandoned" });
        var completed = round.Attribute(Record(), ModelTransportObservation.Read(metadata));

        Assert.Equal(2L, abandoned.ModelTransportAttempts);
        Assert.Equal(1L, completed.ModelTransportAttempts);
        Assert.Equal(server.Requests.Count, abandoned.ModelTransportAttempts + completed.ModelTransportAttempts);
    }

    [Fact]
    public async Task Unfinished_candidate_gives_no_complete_count_before_it_ends()
    {
        using var server = Server();
        using var http = new HttpClient();
        var round = ModelTransportObservation.NewRound(Ct);
        using var scope = round.Enter();
        using var unfinished = ModelTransportObservation.Start(supported: true);
        using var winner = ModelTransportObservation.Start(supported: true);
        using (winner.Enter()) await SendAsync(http, server.Url);
        var metadata = new AdditionalPropertiesDictionary();
        winner.Transfer(metadata);

        Assert.Null(round.Attribute(Record(), ModelTransportObservation.Read(metadata)).ModelTransportAttempts);
    }

    [Fact]
    public async Task Closed_abandoned_scope_is_known_while_another_candidate_is_still_running()
    {
        using var server = Server();
        using var http = new HttpClient();
        var round = ModelTransportObservation.NewRound(Ct);
        using var scope = round.Enter();
        using var active = ModelTransportObservation.Start(supported: true);
        using var loser = ModelTransportObservation.Start(supported: true);
        using (loser.Enter()) await SendAsync(http, server.Url);

        Assert.Equal(1L, loser.Attribute(Record() with { Operation = "abandoned" }).ModelTransportAttempts);
    }

    [Fact]
    public async Task Cancelling_a_whole_round_with_a_live_candidate_stays_incomplete()
    {
        using var server = Server();
        using var http = new HttpClient();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var round = ModelTransportObservation.NewRound(cancel.Token);
        using var scope = round.Enter();
        using var active = ModelTransportObservation.Start(supported: true);
        using var loser = ModelTransportObservation.Start(supported: true);
        using (loser.Enter()) await SendAsync(http, server.Url);
        await cancel.CancelAsync();

        Assert.Null(loser.Attribute(Record() with { Operation = "abandoned" }).ModelTransportAttempts);
    }

    [Fact]
    public void No_attempt_before_entering_the_client_is_zero_even_for_an_unknown_provider()
    {
        var round = ModelTransportObservation.NewRound(Ct);
        using var scope = round.Enter();
        using (ModelTransportObservation.Start(supported: false)) { }
        Assert.Equal(0L, round.Attribute(Record(), 0).ModelTransportAttempts);
    }

    [Fact]
    public void Uninstrumented_pipeline_and_old_history_do_not_turn_into_zero()
    {
        var round = ModelTransportObservation.NewRound(Ct);
        Assert.Null(round.Attribute(Record(), 0).ModelTransportAttempts);
        var json = System.Text.Json.JsonSerializer.Serialize(Record());
        Assert.DoesNotContain("ModelTransportAttempts", json, StringComparison.Ordinal);
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize<LlmUsageRecord>(json)!.ModelTransportAttempts);
    }

    [Fact]
    public async Task Nested_flow_has_its_own_counter_and_does_not_add_attempts_to_the_parent()
    {
        using var server = Server();
        using var http = new HttpClient();
        var outer = ModelTransportObservation.NewRound(Ct);
        using var outerScope = outer.Enter();
        using var outerCounter = ModelTransportObservation.Start(supported: true);
        using (outerCounter.Enter()) await SendAsync(http, server.Url);
        var inner = ModelTransportObservation.NewRound(Ct);
        LlmUsageRecord innerRecord;
        using (inner.Enter())
        {
            using var innerCounter = ModelTransportObservation.Start(supported: true);
            using (innerCounter.Enter()) await SendAsync(http, server.Url);
            innerRecord = innerCounter.Attribute(Record());
        }
        using (outerCounter.Enter()) await SendAsync(http, server.Url);

        Assert.Equal(1L, innerRecord.ModelTransportAttempts);
        Assert.Equal(2L, outerCounter.Attribute(Record()).ModelTransportAttempts);
        Assert.Equal(3, server.Requests.Count);
    }
}
