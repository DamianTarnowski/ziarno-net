using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// A function call runs only when the provider has confirmed that the response with it is complete. The recordings are real; each test
/// changes only the fields that say how the response ended (or splits a recorded call into fragments), so the call itself always looks
/// ready to run.
/// </summary>
public sealed class UnconfirmedToolCallTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name))
        .Replace("\r\n", "\n", StringComparison.Ordinal);

    private sealed class Runs
    {
        public int Count { get; set; }
    }

    private static ServiceProvider Host(string type, FaultyProvider server)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["main"] = new() { Type = type, Endpoint = server.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Models["main"] = new() { Provider = "main", Model = "test-model" };
            o.Tasks["default"] = new() { Model = "main" };
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    private static async Task<(LlmException? Error, List<AIContent> Contents, int Runs)> CallAsync(string type, string reply, bool streaming, string tool)
    {
        await using var server = new FaultyProvider(streaming ? FaultyReply.Stream(reply) : FaultyReply.Body(reply), FaultyReply.Status(500));
        using var host = Host(type, server);
        var runs = new Runs();
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create((string? litera = null, string? waluta = null) => { runs.Count++; return "ok"; }, tool, "Test tool.")],
        };
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var contents = new List<AIContent>();
        try
        {
            if (streaming)
            {
                await foreach (var update in chat.GetStreamingResponseAsync("Open it.", options, Ct))
                {
                    contents.AddRange(update.Contents);
                }
            }
            else
            {
                contents.AddRange((await chat.GetResponseAsync("Open it.", options, Ct)).Messages.SelectMany(m => m.Contents));
            }

            return (null, contents, runs.Count);
        }
        catch (LlmException ex)
        {
            return (ex, contents, runs.Count);
        }
    }

    // ---- Responses API ----

    private static void End(JsonObject response, string? status, string? reason, bool dropItemStatus, string? arguments)
    {
        response["status"] = status;
        response["incomplete_details"] = reason is null ? null : new JsonObject { ["reason"] = reason };
        foreach (var item in response["output"]!.AsArray().Where(i => (string?)i!["type"] == "function_call"))
        {
            EndItem(item!.AsObject(), dropItemStatus, arguments);
        }
    }

    private static void EndItem(JsonObject item, bool dropStatus, string? arguments)
    {
        if (dropStatus)
        {
            item.Remove("status");
        }

        if (arguments == "missing")
        {
            item.Remove("arguments");
        }
        else if (arguments is not null)
        {
            item["arguments"] = arguments;
        }
    }

    private static string Responses(bool streaming, string? status, string? reason, bool dropItemStatus, string? arguments)
    {
        if (!streaming)
        {
            var root = JsonNode.Parse(Fixture("responses-reasoning-function-call.json"))!.AsObject();
            End(root, status, reason, dropItemStatus, arguments);
            return root.ToJsonString();
        }

        var events = Fixture("responses-reasoning-function-call.sse").Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(text =>
        {
            var data = JsonNode.Parse(text[(text.IndexOf("data: ", StringComparison.Ordinal) + 6)..])!.AsObject();
            switch ((string?)data["type"])
            {
                case "response.output_item.done" when (string?)data["item"]!["type"] == "function_call":
                    EndItem(data["item"]!.AsObject(), dropItemStatus, arguments);
                    break;
                case "response.completed":
                    End(data["response"]!.AsObject(), status, reason, dropItemStatus, arguments);
                    data["type"] = status == "incomplete" ? "response.incomplete" : "response.completed";
                    break;
            }

            return $"event: {(string?)data["type"]}\ndata: {data.ToJsonString()}\n\n";
        });
        return string.Concat(events);
    }

    [Theory]
    [InlineData(false, true, null)]
    [InlineData(false, false, null)]
    [InlineData(false, true, "missing")]
    [InlineData(false, true, "")]
    [InlineData(true, true, null)]
    [InlineData(true, false, null)]
    [InlineData(true, true, "missing")]
    [InlineData(true, true, "")]
    public async Task Responses_call_in_a_response_cut_off_by_the_limit_does_not_run(bool streaming, bool dropItemStatus, string? arguments)
    {
        var (error, contents, runs) = await CallAsync(
            "OpenAI", Responses(streaming, "incomplete", "max_output_tokens", dropItemStatus, arguments), streaming, "otworz_skrzynke");

        Assert.Equal(LlmErrorKind.OutputTruncated, error?.Kind);
        Assert.Equal(0, runs);
        Assert.Empty(contents.OfType<FunctionCallContent>());
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Responses_call_interrupted_by_the_content_filter_does_not_run(bool streaming)
    {
        var (error, contents, runs) = await CallAsync(
            "OpenAI", Responses(streaming, "incomplete", "content_filter", dropItemStatus: true, arguments: null), streaming, "otworz_skrzynke");

        Assert.Equal(LlmErrorKind.ContentFiltered, error?.Kind);
        Assert.Equal(0, runs);
        Assert.Empty(contents.OfType<FunctionCallContent>());
    }

    [Theory, InlineData("cancelled"), InlineData("in_progress"), InlineData(null)]
    public async Task Responses_call_in_a_response_that_is_not_completed_does_not_run(string? status)
    {
        var (error, _, runs) = await CallAsync("OpenAI", Responses(false, status, null, dropItemStatus: false, arguments: null), false, "otworz_skrzynke");

        Assert.Equal(LlmErrorKind.ServerError, error?.Kind);
        Assert.Equal(0, runs);
    }

    /// <summary>A stopped answer is an error with its usage also when only text came. Otherwise its beginning would look like the whole answer.</summary>
    [Theory, InlineData("response.cancelled"), InlineData("response.completed")]
    public void Cancelled_Responses_stream_is_an_error_with_its_usage(string lastEvent)
    {
        var state = new ResponsesStreamState("openai", "test-model");
        var error = Assert.Throws<LlmException>(() =>
        {
            foreach (var text in Fixture("responses-text-stream.sse").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            {
                var data = JsonNode.Parse(text[(text.IndexOf("data: ", StringComparison.Ordinal) + 6)..])!;
                if ((string?)data["type"] == "response.completed")
                {
                    data["type"] = lastEvent;
                    data["response"]!["status"] = "cancelled";
                }

                state.Apply(data.ToJsonString()).ToList();
            }

            state.EnsureCompleted();
        });

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.True(Assert.IsType<UsageDetails>(error.Data["ziarno.chat.billed_usage"]).OutputTokenCount > 0);
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Truncated_Responses_call_keeps_the_reported_usage(bool streaming)
    {
        var reply = Responses(streaming, "incomplete", "max_output_tokens", dropItemStatus: true, arguments: null);
        LlmException error;
        if (streaming)
        {
            var state = new ResponsesStreamState("openai", "test-model");
            error = Assert.Throws<LlmException>(() =>
            {
                foreach (var text in reply.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
                {
                    state.Apply(text[(text.IndexOf("data: ", StringComparison.Ordinal) + 6)..]).ToList();
                }
            });
        }
        else
        {
            using var document = JsonDocument.Parse(reply);
            error = Assert.Throws<LlmException>(() => ResponsesParser.Parse(document.RootElement, "openai", "test-model"));
        }

        Assert.True(Assert.IsType<UsageDetails>(error.Data["ziarno.chat.billed_usage"]).OutputTokenCount > 0);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Responses_error_object_with_status_200_is_an_error(bool streaming)
    {
        // The error object is a recorded one; a gateway puts it into a 200 response without a status or an event type.
        var recorded = JsonNode.Parse(Fixture("batch-openai-errors.jsonl"))!["response"]!["body"]!["error"]!.DeepClone();
        var body = new JsonObject { ["error"] = recorded }.ToJsonString();

        var (error, _, _) = await CallAsync("OpenAI", streaming ? $"data: {body}\n\n" : body, streaming, "otworz_skrzynke");

        Assert.NotNull(error);
        Assert.Equal((string?)recorded["message"], error.ProviderMessage);
    }

    [Fact]
    public async Task Responses_stream_request_answered_with_JSON_works_like_a_response()
    {
        await using var server = new FaultyProvider(FaultyReply.FromFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", "responses-cache-write.json")));
        using var host = Host("OpenAI", server);

        var response = await host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("x", cancellationToken: Ct).ToChatResponseAsync(Ct);

        Assert.NotEmpty(response.Text);
        Assert.True(response.Usage?.OutputTokenCount > 0);
    }

    /// <summary>The recorded stream; <paramref name="item"/> edits the finished item of the call and <paramref name="end"/> the last event.</summary>
    private static string ResponsesStream(Action<JsonObject>? item, Action<JsonObject> end)
    {
        var events = Fixture("responses-reasoning-function-call.sse").Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(text =>
        {
            var data = JsonNode.Parse(text[(text.IndexOf("data: ", StringComparison.Ordinal) + 6)..])!.AsObject();
            switch ((string?)data["type"])
            {
                case "response.output_item.done" when (string?)data["item"]!["type"] == "function_call":
                    item?.Invoke(data["item"]!.AsObject());
                    break;
                case "response.completed":
                    end(data);
                    break;
            }

            return $"data: {data.ToJsonString()}\n\n";
        });
        return string.Concat(events);
    }

    private static JsonObject CallItem(JsonNode response) =>
        response["output"]!.AsArray().Single(i => (string?)i!["type"] == "function_call")!.AsObject();

    [Theory]
    [InlineData(false, "incomplete", LlmErrorKind.OutputTruncated)]
    [InlineData(false, "in_progress", LlmErrorKind.ServerError)]
    [InlineData(false, "failed", LlmErrorKind.ServerError)]
    [InlineData(true, "incomplete", LlmErrorKind.OutputTruncated)]
    [InlineData(true, "in_progress", LlmErrorKind.ServerError)]
    [InlineData(true, "failed", LlmErrorKind.ServerError)]
    public async Task Responses_call_item_that_is_not_completed_does_not_run_even_in_a_completed_response(bool streaming, string itemStatus, LlmErrorKind expected)
    {
        string reply;
        if (streaming)
        {
            reply = ResponsesStream(null, data => CallItem(data["response"]!)["status"] = itemStatus);
        }
        else
        {
            var root = JsonNode.Parse(Fixture("responses-reasoning-function-call.json"))!;
            CallItem(root)["status"] = itemStatus;
            reply = root.ToJsonString();
        }

        var (error, contents, runs) = await CallAsync("OpenAI", reply, streaming, "otworz_skrzynke");

        Assert.Equal(0, runs);
        Assert.Equal(expected, error?.Kind);
        Assert.Empty(contents.OfType<FunctionCallContent>());
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Responses_incomplete_event_wins_over_a_completed_status_inside_it(bool withOutput)
    {
        var reply = ResponsesStream(null, data =>
        {
            data["type"] = "response.incomplete";
            data["response"]!["incomplete_details"] = new JsonObject { ["reason"] = "max_output_tokens" };
            if (!withOutput)
            {
                data["response"]!["output"] = new JsonArray();
            }
        });

        var (error, contents, runs) = await CallAsync("OpenAI", reply, true, "otworz_skrzynke");

        Assert.Equal(0, runs);
        Assert.Equal(LlmErrorKind.OutputTruncated, error?.Kind);
        Assert.Empty(contents.OfType<FunctionCallContent>());
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Responses_completed_status_with_a_reason_for_being_incomplete_does_not_confirm_a_call(bool streaming)
    {
        static void Cut(JsonNode response) => response["incomplete_details"] = new JsonObject { ["reason"] = "max_output_tokens" };
        var root = JsonNode.Parse(Fixture("responses-reasoning-function-call.json"))!;
        Cut(root);

        var (error, _, runs) = await CallAsync(
            "OpenAI", streaming ? ResponsesStream(null, data => Cut(data["response"]!)) : root.ToJsonString(), streaming, "otworz_skrzynke");

        Assert.Equal(0, runs);
        Assert.Equal(LlmErrorKind.OutputTruncated, error?.Kind);
    }

    [Fact]
    public async Task Responses_call_that_the_final_record_does_not_list_does_not_run()
    {
        // The final record keeps its other items, so it is not a server that leaves the output out.
        var reply = ResponsesStream(null, data =>
        {
            var output = data["response"]!["output"]!.AsArray();
            output.Remove(CallItem(data["response"]!));
            Assert.NotEmpty(output);
        });

        var (error, contents, runs) = await CallAsync("OpenAI", reply, true, "otworz_skrzynke");

        Assert.Equal(0, runs);
        Assert.Equal(LlmErrorKind.ServerError, error?.Kind);
        Assert.Empty(contents.OfType<FunctionCallContent>());
    }

    [Theory, InlineData(true), InlineData(false)]
    public void Responses_final_record_decides_and_a_missing_output_leaves_the_streamed_call(bool withOutput)
    {
        var state = new ResponsesStreamState("openai", "test-model");
        var reply = ResponsesStream(item => item["arguments"] = """{"litera":"A"}""", data =>
        {
            if (!withOutput)
            {
                data["response"]!.AsObject().Remove("output");
            }
        });

        var call = reply.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).SelectMany(e => state.Apply(e["data: ".Length..]))
            .SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single();

        Assert.Equal(withOutput ? "B" : "A", call.Arguments!["litera"]!.ToString());
    }

    /// <summary>The updates of a stream read event by event, and the error that ended it.</summary>
    private static (List<AIContent> Contents, LlmException? Error) ReadResponses(string stream)
    {
        var state = new ResponsesStreamState("openai", "test-model");
        List<AIContent> contents = [];
        try
        {
            foreach (var text in stream.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            {
                contents.AddRange(state.Apply(text["data: ".Length..]).SelectMany(u => u.Contents));
            }

            return (contents, null);
        }
        catch (LlmException ex)
        {
            return (contents, ex);
        }
    }

    [Theory]
    [InlineData("", false, false)]
    [InlineData(" ", false, false)]
    [InlineData("", true, false)]   // the readable text came only in response.function_call_arguments.done
    [InlineData("", true, true)]    // and the final record leaves the output out
    public void Responses_blank_final_arguments_after_readable_ones_refuse_the_response(string blank, bool blankItem, bool dropOutput)
    {
        var (contents, error) = ReadResponses(ResponsesStream(item => item["arguments"] = blankItem ? blank : item["arguments"]!.DeepClone(), data =>
        {
            CallItem(data["response"]!)["arguments"] = blank;
            if (dropOutput)
            {
                data["response"]!.AsObject().Remove("output");
            }
        }));

        Assert.Equal(LlmErrorKind.ServerError, error?.Kind);
        Assert.True(Assert.IsType<UsageDetails>(error!.Data["ziarno.chat.billed_usage"]).OutputTokenCount > 0);
        Assert.Empty(contents.OfType<FunctionCallContent>());
    }

    [Theory]
    [InlineData("resp_other", false, false)]
    [InlineData(null, false, true)]          // a server that gives no id
    [InlineData("resp_other", true, true)]   // a proxy that rewrites ids; the final record lists the call itself
    public void Responses_streamed_call_needs_the_final_record_of_its_own_response(string? finalId, bool withOutput, bool confirmed)
    {
        var (contents, error) = ReadResponses(ResponsesStream(null, data =>
        {
            data["response"]!["id"] = finalId;
            if (!withOutput)
            {
                data["response"]!["output"] = new JsonArray();
            }
        }));

        Assert.Equal(confirmed ? 1 : 0, contents.OfType<FunctionCallContent>().Count());
        Assert.Equal(confirmed ? null : LlmErrorKind.ServerError, error?.Kind);
        if (error is not null)
        {
            Assert.True(Assert.IsType<UsageDetails>(error.Data["ziarno.chat.billed_usage"]).OutputTokenCount > 0);
        }
    }

    /// <summary>The recorded stream of events; <paramref name="after"/> gives the events sent right after the finished item of the call.</summary>
    private static string ResponsesStreamWith(Func<JsonObject, IEnumerable<JsonObject>> after, Action<JsonObject> end)
    {
        var events = ResponsesStream(null, end).Split("\n\n", StringSplitOptions.RemoveEmptyEntries).ToList();
        var at = events.FindIndex(e => e.Contains("\"response.output_item.done\"", StringComparison.Ordinal) && e.Contains("\"function_call\"", StringComparison.Ordinal));
        events.InsertRange(at + 1, after(JsonNode.Parse(events[at]["data: ".Length..])!.AsObject()).Select(e => "data: " + e.ToJsonString()));
        return string.Join("\n\n", events);
    }

    private static JsonObject InProgress(string id) =>
        new() { ["type"] = "response.in_progress", ["response"] = new JsonObject { ["id"] = id } };

    [Theory]
    [InlineData("resp_other", false, false)]
    [InlineData(null, false, false)]         // the last metadata say that the stream has moved on to another response
    [InlineData("recorded", false, true)]    // the end of the response that the call came in
    [InlineData("resp_other", true, true)]   // the final record lists the call itself
    public void Responses_streamed_call_belongs_to_the_response_it_came_in(string? finalId, bool withOutput, bool confirmed)
    {
        var (contents, error) = ReadResponses(ResponsesStreamWith(_ => [InProgress("resp_other")], data =>
        {
            data["response"]!["id"] = finalId == "recorded" ? data["response"]!["id"]!.DeepClone() : finalId;
            if (!withOutput)
            {
                data["response"]!["output"] = new JsonArray();
            }
        }));

        Assert.Equal(confirmed ? 1 : 0, contents.OfType<FunctionCallContent>().Count());
        Assert.Equal(confirmed ? null : LlmErrorKind.ServerError, error?.Kind);
        if (error is not null)
        {
            Assert.True(Assert.IsType<UsageDetails>(error.Data["ziarno.chat.billed_usage"]).OutputTokenCount > 0);
        }
    }

    [Theory, InlineData("resp_first", 1), InlineData("resp_other", 0)]
    public void Responses_streamed_call_that_came_before_any_id_belongs_to_the_first_one_given(string finalId, int calls)
    {
        var stream = ResponsesStreamWith(_ => [InProgress("resp_first")], data =>
        {
            data["response"]!["id"] = finalId;
            data["response"]!["output"] = new JsonArray();
        }).Split("\n\n").Where(e => !e.Contains("\"response.created\"", StringComparison.Ordinal)
            && (!e.Contains("\"response.in_progress\"", StringComparison.Ordinal) || e.Contains("resp_first", StringComparison.Ordinal)));

        var (contents, error) = ReadResponses(string.Join("\n\n", stream));

        Assert.Equal(calls, contents.OfType<FunctionCallContent>().Count());
        Assert.Equal(calls == 0 ? LlmErrorKind.ServerError : null, error?.Kind);
    }

    [Fact]
    public void Responses_streamed_calls_of_two_responses_are_not_confirmed_by_the_end_of_one()
    {
        var (contents, error) = ReadResponses(ResponsesStreamWith(item =>
        {
            var second = item.DeepClone().AsObject();
            second["item"]!["id"] = "fc_other";
            second["item"]!["call_id"] = "call_other";
            return [InProgress("resp_other"), second];
        }, data =>
        {
            data["response"]!["id"] = "resp_other";
            data["response"]!["output"] = new JsonArray();
        }));

        Assert.Empty(contents.OfType<FunctionCallContent>());
        Assert.Equal(LlmErrorKind.ServerError, error?.Kind);
    }

    [Fact]
    public void Responses_item_id_equal_to_the_call_id_of_another_call_changes_nothing()
    {
        // The recorded call and, next to it, a call without arguments whose item id is the call id of the first one.
        var (contents, error) = ReadResponses(ResponsesStream(null, data =>
        {
            var first = CallItem(data["response"]!);
            var second = first.DeepClone();
            second["id"] = first["call_id"]!.DeepClone();
            second["call_id"] = "call_other";
            second["name"] = "ping";
            second["arguments"] = "";
            data["response"]!["output"]!.AsArray().Add(second);
        }));

        Assert.Null(error);
        Assert.Equal(["otworz_skrzynke", "ping"], contents.OfType<FunctionCallContent>().Select(c => c.Name));
    }

    [Theory]
    [InlineData(null, null, 1)]             // the same event again
    [InlineData(null, "call_other", 0)]     // one item with two call ids
    [InlineData("fc_other", null, 0)]       // two items with one call id
    [InlineData("fc_other", "call_other", 2)]
    public void Responses_streamed_items_without_a_final_record_are_matched_one_to_one(string? itemId, string? callId, int calls)
    {
        var (contents, error) = ReadResponses(ResponsesStreamWith(item =>
        {
            var second = item.DeepClone().AsObject();
            second["item"]!["id"] = itemId ?? (string?)item["item"]!["id"];
            second["item"]!["call_id"] = callId ?? (string?)item["item"]!["call_id"];
            return [second];
        }, data => data["response"]!["output"] = new JsonArray()));

        Assert.Equal(calls, contents.OfType<FunctionCallContent>().Count());
        Assert.Equal(calls == 0 ? LlmErrorKind.ServerError : null, error?.Kind);
    }

    // ---- Chat Completions ----

    [Fact]
    public void Responses_item_streamed_twice_with_its_fields_in_another_order_is_one_call()
    {
        var state = new ResponsesStreamState("openai", "test-model");
        var events = Fixture("responses-reasoning-function-call.sse").Split('\n')
            .Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!.AsObject()).ToList();
        var item = events.Single(e => (string?)e["type"] == "response.output_item.done" && (string?)e["item"]!["type"] == "function_call");
        var replay = item.DeepClone().AsObject();
        replay["item"] = new JsonObject(item["item"]!.AsObject().Reverse().Select(pair =>
            new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value?.DeepClone())));
        events.Insert(events.IndexOf(item) + 1, replay);
        // Without a final item list the client relies on the individual completion events.
        events.Single(e => (string?)e["type"] == "response.completed")["response"]!.AsObject().Remove("output");

        var updates = events.SelectMany(e => state.Apply(e.ToJsonString())).ToList();
        state.EnsureCompleted();

        var call = Assert.Single(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        Assert.Equal((string?)item["item"]!["call_id"], call.CallId);
    }

    [Fact]
    public async Task Chat_completions_call_with_a_finish_reason_that_does_not_confirm_it_does_not_run()
    {
        // vLLM reports "abort" for a request it stopped; only the finish reason of the recording is changed.
        foreach (var streaming in new[] { false, true })
        {
            var recorded = Fixture(streaming ? "chat-completions/ollama-v1-tool-call.sse" : "chat-completions/ollama-v1-tool-call.json");
            var reply = recorded.Replace("\"finish_reason\":\"tool_calls\"", "\"finish_reason\":\"abort\"", StringComparison.Ordinal);
            Assert.NotEqual(recorded, reply);

            var (error, _, runs) = await CallAsync("OpenAICompatible", reply, streaming, "pobierz_kurs");

            Assert.Equal(0, runs);
            Assert.Equal(LlmErrorKind.ServerError, error?.Kind);
        }
    }

    [Fact]
    public async Task Chat_completions_call_without_a_finish_reason_does_not_run()
    {
        var recorded = Fixture("chat-completions/ollama-v1-tool-call.json");
        var reply = recorded.Replace("\"finish_reason\":\"tool_calls\"", "\"finish_reason\":null", StringComparison.Ordinal);
        Assert.NotEqual(recorded, reply);

        var (error, _, runs) = await CallAsync("OpenAICompatible", reply, false, "pobierz_kurs");

        Assert.Equal(LlmErrorKind.ServerError, error?.Kind);
        Assert.Equal(0, runs);
    }

    /// <summary>One call listed twice runs once, whatever the order of its fields; two different calls under one id do not run at all.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void Responses_final_record_with_a_repeated_call_confirms_it_once(bool otherArguments, int calls)
    {
        foreach (var streaming in new[] { false, true })
        {
            var (contents, error) = ReadFinal(streaming, output =>
            {
                var first = output.Single(i => (string?)i!["type"] == "function_call")!.AsObject();
                var second = new JsonObject(first.Reverse().Select(f => KeyValuePair.Create(f.Key, f.Value?.DeepClone())));
                if (otherArguments)
                {
                    second["arguments"] = "{}";
                }

                output.Add(second);
            });

            Assert.Equal(calls, contents.OfType<FunctionCallContent>().Count());
            Assert.Equal(calls == 0 ? LlmErrorKind.ServerError : null, error?.Kind);
        }
    }

    /// <summary>The recorded response, or the recorded stream with the same end; <paramref name="output"/> edits the output of the final record.</summary>
    private static (List<AIContent> Contents, LlmException? Error) ReadFinal(bool streaming, Action<JsonArray> output)
    {
        if (streaming)
        {
            return ReadResponses(ResponsesStream(null, data => output(data["response"]!["output"]!.AsArray())));
        }

        var response = JsonNode.Parse(Fixture("responses-reasoning-function-call.json"))!;
        output(response["output"]!.AsArray());
        using var document = JsonDocument.Parse(response.ToJsonString());
        try
        {
            return ([.. ResponsesParser.Parse(document.RootElement, "openai", "test-model").Messages.SelectMany(m => m.Contents)], null);
        }
        catch (LlmException ex)
        {
            return ([], ex);
        }
    }

    [Theory]
    [InlineData("same", "call_other", 0)]    // one item with two call ids
    [InlineData("same", "same", 1)]          // the same item again
    [InlineData("item_other", "call_other", 2)]
    [InlineData("", "call_other", 2)]
    [InlineData(null, "call_other", 2)]
    public void Responses_final_record_with_two_call_ids_for_one_item_confirms_no_call(string? itemId, string? callId, int calls)
    {
        foreach (var streaming in new[] { false, true })
        {
            var (contents, error) = ReadFinal(streaming, output =>
            {
                var first = output.Single(i => (string?)i!["type"] == "function_call")!.AsObject();
                var second = first.DeepClone().AsObject();
                if (itemId != "same")
                {
                    first["id"] = itemId;   // both without a usable id
                    second["id"] = itemId;
                    if (itemId == "item_other")
                    {
                        first["id"] = "item_first";
                    }
                }

                if (callId != "same")
                {
                    second["call_id"] = callId;
                }

                output.Add(second);
            });

            Assert.Equal(calls, contents.OfType<FunctionCallContent>().Count());
            Assert.Equal(calls == 0 ? LlmErrorKind.ServerError : null, error?.Kind);
            if (error is not null)
            {
                Assert.True(Assert.IsType<UsageDetails>(error.Data["ziarno.chat.billed_usage"]).OutputTokenCount > 0);
            }
        }
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Responses_identical_calls_without_any_id_stay_separate(bool streaming)
    {
        var (contents, error) = ReadFinal(streaming, output =>
        {
            var call = output.Single(i => (string?)i!["type"] == "function_call")!.AsObject();
            call.Remove("id");
            call["call_id"] = "";
            output.Add(call.DeepClone());
        });

        // The stream has announced the call under its id, which such a record no longer lists.
        Assert.Equal(streaming ? 0 : 2, contents.OfType<FunctionCallContent>().Count());
        Assert.Equal(streaming ? LlmErrorKind.ServerError : null, error?.Kind);
    }

    /// <summary>The recorded opening event of a call as a fragment with the given fields; null leaves the field out.</summary>
    private static string Fragment(int? index, string? id, string? name, string arguments)
    {
        var opening = Fixture("chat-completions/ollama-v1-tool-call.sse").Split("\n\n")[0];
        var data = JsonNode.Parse(opening["data: ".Length..])!;
        var call = data["choices"]![0]!["delta"]!["tool_calls"]![0]!.AsObject();
        Set(call, "index", index is null ? null : JsonValue.Create(index.Value));
        Set(call, "id", id);
        Set(call["function"]!.AsObject(), "name", name);
        call["function"]!["arguments"] = arguments;
        return "data: " + data.ToJsonString() + "\n\n";

        static void Set(JsonObject target, string key, JsonNode? value)
        {
            target.Remove(key);
            if (value is not null)
            {
                target[key] = value;
            }
        }
    }

    private static string ChatStream(params string[] fragments)
    {
        var recorded = Fixture("chat-completions/ollama-v1-tool-call.sse");
        return string.Concat(fragments) + recorded[(recorded.IndexOf("\n\n", StringComparison.Ordinal) + 2)..];
    }

    private static async Task<List<string>> AssembleAsync(string stream)
    {
        await using var server = new FaultyProvider(FaultyReply.Stream(stream));
        using var host = Host("OpenAICompatible", server);
        var declaration = AIFunctionFactory.CreateDeclaration("pobierz_kurs", "Rate.",
            JsonDocument.Parse("""{"type":"object","properties":{"waluta":{"type":"string"}}}""").RootElement);
        var response = await host.GetRequiredService<IZiarno>().Chat()
            .GetStreamingResponseAsync("Rates?", new ChatOptions { Tools = [declaration] }, Ct).ToChatResponseAsync(Ct);
        return [.. response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => $"{c.CallId}={(c.Arguments?.TryGetValue("waluta", out var currency) == true ? currency : null)}")];
    }

    [Theory, InlineData(null), InlineData(0)]
    public async Task Interleaved_fragments_go_to_the_call_with_their_id(int? index)
    {
        var calls = await AssembleAsync(ChatStream(
            Fragment(index, "call_a", "pobierz_kurs", """{"waluta":"""),
            Fragment(index, "call_b", "przelicz", """{"waluta":"""),
            Fragment(index, "call_a", null, "\"EUR\"}"),
            Fragment(index, "call_b", null, "\"USD\"}")));

        Assert.Equal(["call_a=EUR", "call_b=USD"], calls);
    }

    [Fact]
    public async Task Fragment_without_an_index_and_an_id_continues_the_last_call()
    {
        var calls = await AssembleAsync(ChatStream(
            Fragment(null, "call_a", "pobierz_kurs", """{"waluta":"""),
            Fragment(null, null, null, "\"EUR\"}"),
            Fragment(null, "call_b", "pobierz_kurs", """{"waluta":"""),
            Fragment(null, null, null, "\"USD\"}")));

        Assert.Equal(["call_a=EUR", "call_b=USD"], calls);
    }

    /// <summary>Some servers repeat the name in a closing fragment with a new id and nothing in the arguments; the text null is nothing too.</summary>
    [Theory]
    [InlineData(0, "")]
    [InlineData(0, "null")]
    [InlineData(0, " null ")]
    [InlineData(null, "")]
    [InlineData(null, "null")]
    public async Task Closing_fragment_with_a_new_id_and_no_arguments_is_not_another_call(int? index, string arguments)
    {
        var calls = await AssembleAsync(ChatStream(
            Fragment(index, "call_a", "pobierz_kurs", """{"waluta":"EUR"}"""),
            Fragment(index, "call_b", "pobierz_kurs", arguments)));

        Assert.Equal(["call_a=EUR"], calls);
    }

    [Fact]
    public async Task Two_function_names_in_one_call_are_an_error()
    {
        var error = await Assert.ThrowsAsync<LlmException>(() => AssembleAsync(ChatStream(
            Fragment(null, "call_a", "pobierz_kurs", """{"waluta":"""),
            Fragment(null, "call_a", "usun_konto", "\"EUR\"}"))));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
    }

    [Theory]
    [InlineData("call_a", "")]
    [InlineData("call_a", """{"waluta":""")]
    [InlineData(null, "")]
    [InlineData(null, """{"waluta":""")]
    public async Task First_explicit_index_belongs_to_the_call_opened_without_one(string? id, string opening)
    {
        var calls = await AssembleAsync(ChatStream(
            Fragment(null, "call_a", "pobierz_kurs", opening),
            Fragment(0, id, null, """{"waluta":"EUR"}"""[opening.Length..])));

        Assert.Equal(["call_a=EUR"], calls);
    }

    [Fact]
    public async Task Id_finds_its_call_also_under_an_index_seen_for_the_first_time()
    {
        var calls = await AssembleAsync(ChatStream(
            Fragment(null, "call_a", "pobierz_kurs", """{"waluta":"""),
            Fragment(null, "call_b", "przelicz", """{"waluta":"""),
            Fragment(1, "call_b", null, "\"USD\"}"),
            Fragment(0, "call_a", null, "\"EUR\"}")));

        Assert.Equal(["call_a=EUR", "call_b=USD"], calls);
    }

    [Theory, InlineData(null), InlineData(0)]
    public void Fragment_that_fits_several_open_calls_stops_all_of_them(int? index)
    {
        var stream = ChatStream(
            Fragment(null, "call_a", "pobierz_kurs", """{"waluta":"""),
            Fragment(null, "call_b", "przelicz", """{"waluta":"""),
            Fragment(index, null, null, "\"EUR\"}"));
        var state = new ChatCompletionsStreamState("main", "test-model");
        List<ChatResponseUpdate> updates = [];

        var error = Assert.Throws<LlmException>(() =>
        {
            foreach (var text in stream.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            {
                updates.AddRange(state.Apply(text["data: ".Length..]));
            }

            updates.AddRange(state.Complete());
        });

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.Empty(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        Assert.Equal(18, Assert.IsType<UsageDetails>(error.Data["ziarno.chat.billed_usage"]).OutputTokenCount);
    }

    private static LlmException ChatError(string stream)
    {
        var state = new ChatCompletionsStreamState("main", "test-model");
        List<ChatResponseUpdate> updates = [];

        var error = Assert.Throws<LlmException>(() =>
        {
            foreach (var text in stream.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            {
                updates.AddRange(state.Apply(text["data: ".Length..]));
            }

            updates.AddRange(state.Complete());
        });

        Assert.Empty(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        Assert.Equal(18, Assert.IsType<UsageDetails>(error.Data["ziarno.chat.billed_usage"]).OutputTokenCount);
        return error;
    }

    [Fact]
    public void Repeated_name_that_fits_several_open_calls_stops_all_of_them()
    {
        // Two calls opened without an index and continued under an index with the name repeated.
        var error = ChatError(ChatStream(
            Fragment(null, "call_a", "pobierz_kurs", ""),
            Fragment(null, "call_b", "pobierz_kurs", ""),
            Fragment(0, null, "pobierz_kurs", """{"waluta":"EUR"}"""),
            Fragment(1, null, "pobierz_kurs", """{"waluta":"USD"}""")));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
    }

    [Fact]
    public void Name_without_index_and_id_that_fits_an_open_call_is_not_another_call()
    {
        // The last call is complete, but an earlier one with the same name still waits for its arguments.
        var error = ChatError(ChatStream(
            Fragment(0, "call_a", "pobierz_kurs", """{"waluta":["""),
            Fragment(1, "call_b", "przelicz", "{}"),
            Fragment(null, null, "pobierz_kurs", """{"waluta":"USD"}"""),
            Fragment(0, null, null, "]}")));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
    }

    /// <summary>Two calls of a function without arguments. An empty fragment after complete arguments is still not another call.</summary>
    [Fact]
    public async Task Calls_of_one_function_without_arguments_and_index_are_told_apart_by_their_ids()
    {
        Assert.Equal(["call_a=", "call_b="], await AssembleAsync(ChatStream(
            Fragment(null, "call_a", "pobierz_kurs", ""),
            Fragment(null, "call_b", "pobierz_kurs", ""))));
        Assert.Equal(["call_a=EUR"], await AssembleAsync(ChatStream(
            Fragment(null, "call_a", "pobierz_kurs", """{"waluta":"EUR"}"""),
            Fragment(null, "call_b", "pobierz_kurs", ""))));

        // An index of its own makes the second one a separate call.
        foreach (var id in new[] { "call_b", null })
        {
            Assert.Equal(["call_a=", "call_b="], await AssembleAsync(ChatStream(
                Fragment(0, "call_a", "pobierz_kurs", "{}"),
                Fragment(null, "call_b", "pobierz_kurs", ""),
                Fragment(1, id, null, ""))));
        }
    }

    /// <summary>The id of a call may come after its name. Two calls instead of one would run a write twice.</summary>
    [Fact]
    public async Task Call_that_gets_its_id_later_together_with_its_name_is_one_call()
    {
        Assert.Equal(["call_a="], await AssembleAsync(ChatStream(
            Fragment(0, null, "pobierz_kurs", ""),
            Fragment(null, "call_a", "pobierz_kurs", ""),
            Fragment(0, "call_a", null, ""))));
    }

    [Fact]
    public async Task Name_without_index_and_id_opens_a_call_when_no_open_one_has_it()
    {
        var calls = await AssembleAsync(ChatStream(
            Fragment(0, "call_a", "pobierz_kurs", """{"waluta":"EUR"}"""),
            Fragment(null, null, "przelicz", """{"waluta":"USD"}"""),
            Fragment(null, null, "pobierz_kurs", """{"waluta":"CHF"}""")));

        Assert.Equal(["EUR", "USD", "CHF"], calls.Select(c => c[(c.IndexOf('=', StringComparison.Ordinal) + 1)..]));
    }

    [Theory]
    [InlineData("length", LlmErrorKind.OutputTruncated)]
    [InlineData("content_filter", LlmErrorKind.ContentFiltered)]
    [InlineData("abort", LlmErrorKind.ServerError)]
    public void Later_finish_reason_does_not_replace_an_unsuccessful_one(string reason, LlmErrorKind expected)
    {
        // The recorded chunk with the finish reason, sent twice: first with the unsuccessful one, then as recorded.
        var recorded = Fixture("chat-completions/ollama-v1-tool-call.sse");
        var events = recorded.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).ToList();
        var at = events.FindIndex(e => e.Contains("\"finish_reason\":\"tool_calls\"", StringComparison.Ordinal));
        events.Insert(at, events[at].Replace("\"finish_reason\":\"tool_calls\"", $"\"finish_reason\":\"{reason}\"", StringComparison.Ordinal));

        Assert.Equal(expected, ChatError(string.Join("\n\n", events)).Kind);
    }

    [Fact]
    public void Cache_write_reported_without_prompt_details_is_read()
    {
        using var usage = JsonDocument.Parse("""{"prompt_tokens":100,"completion_tokens":5,"cache_creation_input_tokens":40}""");

        var details = ChatCompletionsParser.Usage(usage.RootElement, readCacheExpiry: true);

        Assert.Equal(100, details.InputTokenCount);
        Assert.Equal(40, details.AdditionalCounts![ZiarnoKeys.CacheWriteTokens]);
    }

    // ---- Realtime ----

    /// <summary>The recorded session up to the end of the response with the call; <paramref name="change"/> edits its <c>response.done</c>.</summary>
    private static List<string> Session(Action<JsonObject>? change, bool withDone = true)
    {
        var lines = Fixture("realtime-tool-call.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var end = lines.FindIndex(l => l.StartsWith("{\"type\":\"response.done\"", StringComparison.Ordinal));
        var done = JsonNode.Parse(lines[end])!;
        change?.Invoke(done["response"]!.AsObject());
        return [.. lines.Take(end), .. withDone ? [done.ToJsonString()] : Array.Empty<string>()];
    }

    private static ServiceProvider VoiceHost(string endpoint, decimal? maxCost = null, int? maxTurns = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["main"] = new() { Type = "OpenAI", Endpoint = endpoint, ApiKey = "offline-fixture" };
            o.Models["voice"] = new()
            {
                Provider = "main", Model = "gpt-realtime-2.1",
                Pricing = new() { InputPerMillion = 4m, OutputPerMillion = 16m, AudioInputPerMillion = 32m, AudioOutputPerMillion = 64m },
            };
            o.Realtime.Tasks["voice"] = new() { Model = "voice", Voice = "marin", MaxSessionCost = maxCost, MaxTurns = maxTurns };
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    private static async Task<(List<RealtimeServerMessage> Messages, int Runs, int Responses)> TalkAsync(
        List<string> lines, List<string>? calls = null, params AIFunction[] tools)
    {
        await using var server = new FaultyProvider(FaultyReply.WebSocket(lines, then: StreamEnd.End));
        await using var host = VoiceHost(server.Url + "v1");
        calls ??= [];
        var messages = new List<RealtimeServerMessage>();
        using var usage = UsageScope.Begin();
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = [RealtimeBrowserTests.Pogoda(calls), .. tools] }, Ct);
        await foreach (var message in session.GetStreamingResponseAsync(Ct))
        {
            messages.Add(message);
        }

        return (messages, calls.Count, usage.Records.Count(r => r.Operation == "realtime" && r.OutputTokens > 0));
    }

    private static List<FunctionCallContent> Executable(IEnumerable<RealtimeServerMessage> messages) =>
        [.. messages.SelectMany(m => m switch
            {
                ResponseOutputItemRealtimeServerMessage item => item.Item?.Contents ?? [],
                ResponseCreatedRealtimeServerMessage response => response.Items?.SelectMany(i => i.Contents) ?? [],
                _ => Enumerable.Empty<AIContent>(),
            }).OfType<FunctionCallContent>().Where(c => !c.InformationalOnly && c.Exception is not LlmException { Kind: LlmErrorKind.OutputTruncated })];

    [Fact]
    public async Task Realtime_call_of_a_completed_response_runs_once_and_before_the_end_of_the_response()
    {
        var (messages, runs, responses) = await TalkAsync(Session(null));

        Assert.Equal(1, runs);
        Assert.Equal(1, responses);
        var item = messages.FindIndex(m => m is ResponseOutputItemRealtimeServerMessage { Item: { } i }
            && m.Type == RealtimeServerMessageType.ResponseOutputItemDone && i.Contents.OfType<FunctionCallContent>().Any());
        Assert.InRange(item, 0, messages.FindIndex(m => m.Type == RealtimeServerMessageType.ResponseDone) - 1);
    }

    [Theory]
    [InlineData("incomplete", "max_output_tokens", "OutputTruncated")]
    [InlineData("incomplete", "content_filter", "ContentFiltered")]
    [InlineData("cancelled", "turn_detected", null)]
    public async Task Realtime_call_of_a_response_that_did_not_complete_does_not_run(string status, string reason, string? code)
    {
        var (messages, runs, responses) = await TalkAsync(Session(done =>
        {
            done["status"] = status;
            done["status_details"] = new JsonObject { ["type"] = status, ["reason"] = reason };
        }));

        Assert.Equal(0, runs);
        Assert.Empty(Executable(messages));
        Assert.Equal(1, responses);
        var end = Assert.Single(messages.OfType<ResponseCreatedRealtimeServerMessage>(), m => m.Type == RealtimeServerMessageType.ResponseDone);
        Assert.Equal(code, end.Error?.ErrorCode);
    }

    /// <summary>
    /// The recorded session, played with a pause at the end of the response with the call until the client asks for the next response, or for
    /// a moment when it should not. Returns what the client sent.
    /// </summary>
    private static async Task<(List<JsonNode> Sent, List<RealtimeServerMessage> Messages, int Runs)> AnswerAsync(int times, int expected, Action<JsonObject> end)
    {
        var turn = Session(end);
        RealtimeBrowserTests.LocalServer? running = null;
        await using var server = new RealtimeBrowserTests.LocalServer(_ => new("200 OK", ""), async (socket, received, ct) =>
        {
            async Task SendAsync(IEnumerable<string> events)
            {
                foreach (var line in events)
                {
                    await socket.SendAsync(System.Text.Encoding.UTF8.GetBytes(line), System.Net.WebSockets.WebSocketMessageType.Text, true, ct);
                }
            }

            int Requests()
            {
                lock (running!.Sockets[0].Received)
                {
                    return running.Sockets[0].Received.Count(m => (string?)m["type"] == "response.create");
                }
            }

            await SendAsync(turn.Take(1));
            await received.WaitAsync(ct);
            await SendAsync(turn.Skip(1).Take(1));
            for (var i = 1; i <= times; i++)
            {
                await SendAsync(turn.Skip(2).Select(l => i == 1 ? l : l.Replace(":\"call_", ":\"call_again_", StringComparison.Ordinal)
                    .Replace(":\"resp_", ":\"resp_again_", StringComparison.Ordinal).Replace(":\"item_", ":\"item_again_", StringComparison.Ordinal)));
                var waited = System.Diagnostics.Stopwatch.StartNew();
                while (Requests() < Math.Min(i, expected) && waited.Elapsed < TimeSpan.FromSeconds(10))
                {
                    await received.WaitAsync(TimeSpan.FromMilliseconds(100), ct);
                }
            }

            await received.WaitAsync(TimeSpan.FromMilliseconds(300), ct);   // time for a request that should not come
            await socket.CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, null, ct);
        });
        running = server;
        await using var host = VoiceHost(server.Url + "v1");
        List<string> calls = [];
        List<RealtimeServerMessage> messages = [];
        await using (var session = await host.GetRequiredService<IZiarno>().Realtime("voice")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = [RealtimeBrowserTests.Pogoda(calls)] }, Ct))
        {
            await foreach (var message in session.GetStreamingResponseAsync(Ct))
            {
                messages.Add(message);
            }
        }

        lock (server.Sockets[0].Received)
        {
            return ([.. server.Sockets[0].Received], messages, calls.Count);
        }
    }

    private static void CutOff(JsonObject response)
    {
        response["status"] = "incomplete";
        response["status_details"] = new JsonObject { ["type"] = "incomplete", ["reason"] = "max_output_tokens" };
        CallItem(response)["status"] = "incomplete";
        CallItem(response)["arguments"] = "{\"miasto\":\"Kra";
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Realtime_model_learns_that_its_call_was_cut_off(bool withOutput)
    {
        // Otherwise the model waits for a result that never comes, and the conversation is silent until the user speaks.
        var (sent, messages, runs) = await AnswerAsync(1, 1, done =>
        {
            CutOff(done);
            if (!withOutput)
            {
                done.Remove("output");
            }
        });

        Assert.Equal(0, runs);
        var result = Assert.Single(sent, m => (string?)m["item"]?["type"] == "function_call_output")["item"]!;
        Assert.StartsWith("call_", (string?)result["call_id"], StringComparison.Ordinal);
        Assert.Contains(ZiarnoTexts.Polish ? "ucięta" : "cut off", (string?)result["output"], StringComparison.Ordinal);
        Assert.Single(sent, m => (string?)m["type"] == "response.create");
        Assert.Equal("OutputTruncated", Ended(messages).Error?.ErrorCode);
        var call = Assert.Single(messages.OfType<ResponseOutputItemRealtimeServerMessage>()
            .Where(m => m.Type == RealtimeServerMessageType.ResponseOutputItemDone).SelectMany(m => m.Item!.Contents).OfType<FunctionCallContent>());
        Assert.Null(call.Arguments);   // a loop of the application has nothing to run the tool with
        Assert.Equal(LlmErrorKind.OutputTruncated, Assert.IsType<LlmException>(call.Exception).Kind);
    }

    [Fact]
    public async Task Realtime_call_cut_off_again_right_away_is_not_answered()
    {
        // The limit is too low for this tool: another answer would only repeat the paid response.
        var (sent, messages, runs) = await AnswerAsync(2, 1, CutOff);

        Assert.Equal(0, runs);
        Assert.Single(sent, m => (string?)m["item"]?["type"] == "function_call_output");
        Assert.Single(sent, m => (string?)m["type"] == "response.create");
        Assert.Equal(["OutputTruncated", "OutputTruncated"], messages.OfType<ResponseCreatedRealtimeServerMessage>()
            .Where(m => m.Type == RealtimeServerMessageType.ResponseDone).Select(m => m.Error?.ErrorCode));
    }

    /// <summary>A cut-off call given only in the final record cannot be answered, so it does not use up the one answer in a row.</summary>
    [Fact]
    public void Realtime_cut_off_call_without_its_own_item_leaves_the_answer_for_the_next_one()
    {
        var calls = new OpenAIRealtimeCalls("openai", "gpt-realtime-2.1");
        List<RealtimeServerMessage> Play(bool withItem) => [.. Session(CutOff)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => withItem || !(e.GetProperty("type").GetString() == "response.output_item.done" && e.GetProperty("item").GetProperty("type").GetString() == "function_call"))
            .Select(OpenAIRealtimeProtocol.ServerMessage).SelectMany(calls.Apply)];

        var silent = Play(withItem: false);
        var answered = Play(withItem: true);

        Assert.DoesNotContain(silent, m => m.Type == RealtimeServerMessageType.ResponseOutputItemDone && m is ResponseOutputItemRealtimeServerMessage { Item: { } i } && i.Contents.OfType<FunctionCallContent>().Any());
        Assert.Equal("OutputTruncated", Ended(silent).Error?.ErrorCode);
        var call = Assert.Single(answered.OfType<ResponseOutputItemRealtimeServerMessage>()
            .Where(m => m.Type == RealtimeServerMessageType.ResponseOutputItemDone).SelectMany(m => m.Item!.Contents).OfType<FunctionCallContent>());
        Assert.IsType<LlmException>(call.Exception);
    }

    [Theory]
    [InlineData("incomplete", "content_filter")]
    [InlineData("cancelled", "turn_detected")]
    [InlineData("failed", null)]
    public async Task Realtime_call_that_was_blocked_cancelled_or_failed_is_not_answered(string status, string? reason)
    {
        var (sent, _, runs) = await AnswerAsync(1, 0, done =>
        {
            done["status"] = status;
            done["status_details"] = new JsonObject { ["type"] = status, ["reason"] = reason };
        });

        Assert.Equal(0, runs);
        Assert.DoesNotContain(sent, m => (string?)m["item"]?["type"] == "function_call_output" || (string?)m["type"] == "response.create");
    }

    [Theory]
    [InlineData("cancelled", "turn_detected", true)]
    [InlineData("incomplete", "content_filter", true)]
    [InlineData("incomplete", "max_output_tokens", true)]
    [InlineData("incomplete", "max_output_tokens", false)]
    [InlineData("completed", null, false)]
    [InlineData("completed", null, false, false)]
    public async Task Realtime_response_with_a_call_is_not_a_turn(string status, string? reason, bool withOutput, bool withId = true)
    {
        // The recorded session goes on after this response: the answer that follows is the one turn that the limit allows.
        var lines = Fixture("realtime-tool-call.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var end = lines.FindIndex(l => l.StartsWith("{\"type\":\"response.done\"", StringComparison.Ordinal));
        var done = JsonNode.Parse(lines[end])!;
        done["response"]!["status"] = status;
        done["response"]!["status_details"] = reason is null ? null : new JsonObject { ["type"] = status, ["reason"] = reason };
        if (!withOutput)
        {
            Assert.True(done["response"]!.AsObject().Remove("output"));
        }

        if (!withId)
        {
            Assert.True(done["response"]!.AsObject().Remove("id"));
        }

        lines[end] = done.ToJsonString();
        await using var server = new FaultyProvider(FaultyReply.WebSocket(lines, then: StreamEnd.End));
        await using var host = VoiceHost(server.Url + "v1", maxTurns: 1);
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = [RealtimeBrowserTests.Pogoda([])] }, Ct);

        List<RealtimeServerMessage> messages = [];
        await foreach (var message in session.GetStreamingResponseAsync(Ct))
        {
            messages.Add(message);
        }

        Assert.Equal(2, messages.Count(m => m.Type == RealtimeServerMessageType.ResponseDone));
        Assert.Equal(1, session.GetService<RealtimeSessionInfo>()!.Turns);
        Assert.Equal(RealtimeEndReason.MaxTurns, Assert.IsType<RealtimeSessionEndedMessage>(messages[^1]).Reason);
    }

    [Theory]
    [InlineData("incomplete", "OutputTruncated")]
    [InlineData("in_progress", "ServerError")]
    [InlineData("failed", "ServerError")]
    public async Task Realtime_call_item_that_is_not_completed_does_not_run_even_in_a_completed_response(string itemStatus, string code)
    {
        var (messages, runs, responses) = await TalkAsync(Session(done => CallItem(done)["status"] = itemStatus));

        Assert.Equal(0, runs);
        Assert.Empty(Executable(messages));
        Assert.Equal(1, responses);
        var end = Assert.Single(messages.OfType<ResponseCreatedRealtimeServerMessage>(), m => m.Type == RealtimeServerMessageType.ResponseDone);
        Assert.Equal(code, end.Error?.ErrorCode);
    }

    /// <summary>Arguments given as an object, as some servers do, are compared like the ones given as text; the order of the fields does not matter.</summary>
    [Theory]
    [InlineData("""{"miasto":"Kraków","dni":1}""", """{"dni":1,"miasto":"Kraków"}""", 1)]
    [InlineData("""{"miasto":"Kraków","dni":1}""", """{"miasto":"Kraków","dni":2}""", 0)]
    [InlineData(""" "{\"miasto\":\"Kraków\"}" """, """{"miasto":"Kraków"}""", 1)]
    [InlineData(""" "{\"miasto\":\"Kraków\"}" """, """{"miasto":"Gdynia"}""", 0)]
    public async Task Realtime_arguments_of_two_items_are_compared_by_value(string streamed, string final, int expected)
    {
        var lines = SessionWithItem(item => item["arguments"] = JsonNode.Parse(streamed), done =>
        {
            CallItem(done)["id"] = "item_other";
            CallItem(done)["arguments"] = JsonNode.Parse(final);
        });
        lines.RemoveAll(l => l.StartsWith("{\"type\":\"response.function_call_arguments.", StringComparison.Ordinal));

        var (messages, runs, _) = await TalkAsync(lines);

        Assert.Equal(expected, runs);
        Assert.Equal(expected == 0 ? "ServerError" : null, Ended(messages).Error?.ErrorCode);
    }

    /// <summary>The first item of the call was announced as another function and never finished; the call id then came back with this one.</summary>
    [Theory]
    [InlineData("lookup", null, 0)]
    [InlineData(null, """{"miasto":"Gdynia"}""", 0)]
    [InlineData(null, """{"miasto":"Kraków"}""", 1)]
    public async Task Realtime_call_id_of_an_unfinished_call_does_not_run_another_one(string? name, string? arguments, int expected)
    {
        var lines = Session(null);
        var added = lines.FindIndex(l => l.StartsWith("{\"type\":\"response.output_item.added\"", StringComparison.Ordinal) && l.Contains("\"function_call\"", StringComparison.Ordinal));
        var ended = lines.FindIndex(l => l.StartsWith("{\"type\":\"response.function_call_arguments.done\"", StringComparison.Ordinal));
        var first = JsonNode.Parse(lines[added])!;
        first["item"]!["id"] = "item_first";
        first["item"]!["name"] = name ?? (string)first["item"]!["name"]!;
        var text = JsonNode.Parse(lines[ended])!;
        text["item_id"] = "item_first";
        text["arguments"] = arguments ?? (string)text["arguments"]!;
        text.AsObject().Remove("name");
        lines.InsertRange(added, [first.ToJsonString(), text.ToJsonString()]);

        var (messages, runs, _) = await TalkAsync(lines);

        Assert.Equal(expected, runs);
        Assert.Equal(expected == 0 ? "ServerError" : null, Ended(messages).Error?.ErrorCode);
    }

    /// <summary>Another item under the same call id: the final record may correct the arguments, but not replace the call with another one.</summary>
    [Theory]
    [InlineData("item_other", "usun_konto", null, 0)]
    [InlineData("item_other", null, """{"miasto":"Gdynia"}""", 0)]
    [InlineData("item_other", null, null, 1)]
    [InlineData(null, null, """{"miasto":"Gdynia"}""", 1)]
    public async Task Realtime_final_record_does_not_replace_a_call_with_another_item(string? id, string? name, string? arguments, int expected)
    {
        var removed = 0;
        var (messages, runs, _) = await TalkAsync(Session(done =>
        {
            var item = CallItem(done);
            Assert.NotNull(item["id"]);
            item["id"] = id ?? (string)item["id"]!;
            item["name"] = name ?? (string)item["name"]!;
            item["arguments"] = arguments ?? (string)item["arguments"]!;
        }), null, AIFunctionFactory.Create((string? miasto = null) => ++removed, "usun_konto", "Removes."));

        Assert.Equal((expected, 0), (runs, removed));
        Assert.Equal(expected == 0 ? "ServerError" : null, Ended(messages).Error?.ErrorCode);
    }

    [Fact]
    public async Task Realtime_final_record_decides_about_the_arguments()
    {
        List<string> calls = [];

        await TalkAsync(Session(done => CallItem(done)["arguments"] = """{"miasto":"Gdynia"}"""), calls);

        Assert.Equal(["Gdynia"], calls);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Realtime_response_without_an_output_record_leaves_the_streamed_call(bool empty)
    {
        List<string> calls = [];

        await TalkAsync(Session(done =>
        {
            done.Remove("output");
            if (empty)
            {
                done["output"] = new JsonArray();
            }
        }), calls);

        Assert.Equal(["Kraków"], calls);
    }

    [Fact]
    public async Task Realtime_call_that_the_final_record_does_not_list_does_not_run()
    {
        var (messages, runs, responses) = await TalkAsync(Session(done => done["output"]!.AsArray().Remove(CallItem(done))));

        Assert.Equal(0, runs);
        Assert.Empty(Executable(messages));
        Assert.Equal(1, responses);
    }

    [Fact]
    public async Task Realtime_end_of_another_response_does_not_release_a_call_without_a_response_id()
    {
        // The recorded end of the response, changed into the end of another response without output, and no end of the response with the call.
        var lines = Session(done =>
        {
            done["id"] = "resp_other";
            done["output"] = new JsonArray();
        });
        var item = lines.FindIndex(l => l.StartsWith("{\"type\":\"response.output_item.done\"", StringComparison.Ordinal) && l.Contains("\"function_call\"", StringComparison.Ordinal));
        var data = JsonNode.Parse(lines[item])!.AsObject();
        Assert.True(data.Remove("response_id"));
        lines[item] = data.ToJsonString();

        var (messages, runs, _) = await TalkAsync(lines);

        Assert.Equal(0, runs);
        Assert.Empty(Executable(messages));
    }

    [Fact]
    public async Task Realtime_response_is_billed_before_its_call_reaches_the_application()
    {
        await using var server = new FaultyProvider(FaultyReply.WebSocket(Session(null), then: StreamEnd.End));
        await using var host = VoiceHost(server.Url + "v1");
        using var usage = UsageScope.Begin();
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = [RealtimeBrowserTests.Pogoda([]).AsDeclarationOnly()] }, Ct);

        // The application runs its own tools and stops reading at the first call.
        await foreach (var message in session.GetStreamingResponseAsync(Ct))
        {
            if (Executable([message]).Count > 0)
            {
                break;
            }
        }

        Assert.True(Assert.Single(usage.Records, r => r.Operation == "realtime").OutputTokens > 0);
        Assert.Equal(1, session.GetService<RealtimeSessionInfo>()!.Responses);
    }

    [Fact]
    public async Task Realtime_application_that_runs_its_own_tools_reads_on_after_the_call()
    {
        var lines = Session(null);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new RealtimeBrowserTests.LocalServer(_ => new("200 OK", ""), async (socket, received, ct) =>
        {
            async Task SendAsync(IEnumerable<string> events)
            {
                foreach (var line in events)
                {
                    await socket.SendAsync(System.Text.Encoding.UTF8.GetBytes(line), System.Net.WebSockets.WebSocketMessageType.Text, true, ct);
                }
            }

            await SendAsync(lines.Take(1));
            await received.WaitAsync(ct);
            await SendAsync(lines.Skip(1));
            await received.WaitAsync(ct);                              // the result of the tool
            await received.WaitAsync(ct);                              // the request for the next response
            requested.SetResult();
        });
        await using var host = VoiceHost(server.Url + "v1");
        using var usage = UsageScope.Begin();
        await using (var session = await host.GetRequiredService<IZiarno>().Realtime("voice")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = [RealtimeBrowserTests.Pogoda([]).AsDeclarationOnly()] }, Ct))
        {
            // The tool loop ends the stream at a call of a function that only the application can run.
            FunctionCallContent? call = null;
            await foreach (var message in session.GetStreamingResponseAsync(Ct))
            {
                call = Executable([message]).FirstOrDefault() ?? call;
            }

            Assert.NotNull(call);
            await session.SendAsync(
                new CreateConversationItemRealtimeClientMessage(new RealtimeConversationItem([new FunctionResultContent(call.CallId, "ok")])), Ct);
            await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);   // waits for the end of the response with the call
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await foreach (var message in session.GetStreamingResponseAsync(timeout.Token))
            {
                Assert.Equal(RealtimeServerMessageType.ResponseDone, message.Type);
                break;
            }

            await requested.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }

        Assert.Single(usage.Records, r => r.Operation == "realtime");
        var connection = Assert.Single(server.Sockets);
        lock (connection.Received)
        {
            Assert.Equal(1, connection.Received.Count(m => (string?)m["type"] == "response.create"));
        }
    }

    [Fact]
    public async Task Realtime_call_of_the_response_that_ends_the_session_still_comes_with_the_end_of_that_response()
    {
        await using var server = new FaultyProvider(FaultyReply.WebSocket(Session(null), then: StreamEnd.Hold));
        await using var host = VoiceHost(server.Url + "v1", maxCost: 0.005m);   // the transcription costs less, the response more
        using var usage = UsageScope.Begin();
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = [RealtimeBrowserTests.Pogoda([])] }, Ct);
        List<RealtimeServerMessage> messages = [];

        await foreach (var message in session.GetStreamingResponseAsync(Ct))
        {
            messages.Add(message);
        }

        Assert.Single(Executable(messages.OfType<ResponseOutputItemRealtimeServerMessage>()));
        Assert.Equal(RealtimeServerMessageType.ResponseDone, messages[^2].Type);
        Assert.Equal(RealtimeEndReason.MaxCost, Assert.IsType<RealtimeSessionEndedMessage>(messages[^1]).Reason);
        Assert.Single(usage.Records, r => r.Operation == "realtime");
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Realtime_deferred_request_waits_for_the_decision_about_the_limit(bool overLimit)
    {
        var lines = Session(null);
        var created = lines.FindIndex(l => l.StartsWith("{\"type\":\"response.created\"", StringComparison.Ordinal));
        var deferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new RealtimeBrowserTests.LocalServer(_ => new("200 OK", ""), async (socket, received, ct) =>
        {
            async Task SendAsync(IEnumerable<string> events)
            {
                foreach (var line in events)
                {
                    await socket.SendAsync(System.Text.Encoding.UTF8.GetBytes(line), System.Net.WebSockets.WebSocketMessageType.Text, true, ct);
                }
            }

            await SendAsync(lines.Take(1));
            await received.WaitAsync(ct);
            await SendAsync(lines.Skip(1).Take(created));     // up to the start of a response
            await deferred.Task.WaitAsync(ct);
            await SendAsync([lines[^1]]);                     // its end, with usage
            await received.WaitAsync(ct);
            requested.SetResult();
        });
        await using var host = VoiceHost(server.Url + "v1", overLimit ? 0.000001m : null);
        await using (var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct))
        {
            await foreach (var message in session.GetStreamingResponseAsync(Ct))
            {
                if (message.Type == RealtimeServerMessageType.ResponseCreated)
                {
                    await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);   // waits for the response in progress
                    deferred.SetResult();
                }
                else if (message is ResponseCreatedRealtimeServerMessage && !overLimit)
                {
                    break;
                }
            }

            // Within a limit the request goes out; over it nothing does, and the short wait gives a wrong request time to arrive.
            await Task.WhenAny(requested.Task, Task.Delay(TimeSpan.FromMilliseconds(overLimit ? 300 : 10_000), Ct));
        }

        var socket = Assert.Single(server.Sockets);
        lock (socket.Received)
        {
            Assert.Equal(overLimit ? 0 : 1, socket.Received.Count(m => (string?)m["type"] == "response.create"));
        }
    }

    [Fact]
    public async Task Realtime_request_refused_after_the_next_one_was_sent_is_repeated()
    {
        // The recorded answer without a call, under other identifiers, stands in for the response started by speech and for the answers.
        var recorded = Fixture("realtime-tool-call.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        const string Final = "resp_Eh8c7SGAhyLB7joygTOuH";
        var start = recorded.Single(l => l.StartsWith("{\"type\":\"response.created\"", StringComparison.Ordinal) && l.Contains(Final, StringComparison.Ordinal));
        var end = recorded.Single(l => l.StartsWith("{\"type\":\"response.done\"", StringComparison.Ordinal) && l.Contains(Final, StringComparison.Ordinal));
        RealtimeBrowserTests.LocalServer? running = null;
        await using var server = new RealtimeBrowserTests.LocalServer(_ => new("200 OK", ""), async (socket, received, ct) =>
        {
            async Task SendAsync(params string[] events)
            {
                foreach (var line in events)
                {
                    await socket.SendAsync(System.Text.Encoding.UTF8.GetBytes(line), System.Net.WebSockets.WebSocketMessageType.Text, true, ct);
                }
            }

            string[] Response(string id) => [start.Replace(Final, id, StringComparison.Ordinal), end.Replace(Final, id, StringComparison.Ordinal)];

            async Task<JsonNode> CreateAsync(int number)
            {
                while (true)
                {
                    lock (running!.Sockets[0].Received)
                    {
                        if (running.Sockets[0].Received.Where(m => (string?)m["type"] == "response.create").Skip(number - 1).FirstOrDefault() is { } create)
                        {
                            return create;
                        }
                    }

                    await received.WaitAsync(ct);
                }
            }

            await SendAsync(recorded[0]);
            await received.WaitAsync(ct);
            await SendAsync(recorded[1]);
            var first = await CreateAsync(1);
            await SendAsync(Response("resp_speech"));        // speech started this response before the request arrived
            await CreateAsync(2);                            // the second request goes out after that response
            await SendAsync($$$"""{"type":"error","event_id":"event_refusal","error":{"type":"invalid_request_error","code":"conversation_already_has_active_response","message":"Conversation already has an active response in progress: resp_speech.","param":null,"event_id":"{{{(string?)first["event_id"]}}}"}}""");
            await SendAsync(Response("resp_second"));
            await CreateAsync(3);
            await SendAsync(Response("resp_first"));
            await Task.Delay(Timeout.Infinite, ct);
        });
        running = server;
        await using var host = VoiceHost(server.Url + "v1");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: timeout.Token);
        await session.SendAsync(new CreateResponseRealtimeClientMessage { Instructions = "First." }, timeout.Token);
        await session.SendAsync(new CreateResponseRealtimeClientMessage { Instructions = "Second." }, timeout.Token);

        List<string?> done = [];
        await foreach (var message in session.GetStreamingResponseAsync(timeout.Token))
        {
            if (message is ResponseCreatedRealtimeServerMessage response && message.Type == RealtimeServerMessageType.ResponseDone)
            {
                done.Add(response.ResponseId);
                if (done.Count == 3)
                {
                    break;
                }
            }
        }

        Assert.Equal(["resp_speech", "resp_second", "resp_first"], done);
        lock (server.Sockets[0].Received)
        {
            Assert.Equal(["First.", "Second.", "First."], server.Sockets[0].Received.Where(m => (string?)m["type"] == "response.create")
                .Select(m => (string?)m["response"]!["instructions"]));
        }
    }

    private static int CallItemEvent(List<string> lines) => lines.FindIndex(l =>
        l.StartsWith("{\"type\":\"response.output_item.done\"", StringComparison.Ordinal) && l.Contains("\"function_call\"", StringComparison.Ordinal));

    /// <summary>The recorded session with the event of the finished call item edited; <paramref name="extra"/> edits a second copy of it sent next.</summary>
    private static List<string> SessionWithItem(Action<JsonObject> item, Action<JsonObject>? end = null, Action<JsonObject>? extra = null)
    {
        var lines = Session(end);
        var at = CallItemEvent(lines);
        var data = JsonNode.Parse(lines[at])!;
        var copy = data.DeepClone();
        item(data["item"]!.AsObject());
        lines[at] = data.ToJsonString();
        if (extra is not null)
        {
            extra(copy["item"]!.AsObject());
            lines.Insert(at + 1, copy.ToJsonString());
        }

        return lines;
    }

    private static ResponseCreatedRealtimeServerMessage Ended(IEnumerable<RealtimeServerMessage> messages) =>
        Assert.Single(messages.OfType<ResponseCreatedRealtimeServerMessage>(), m => m.Type == RealtimeServerMessageType.ResponseDone);

    [Theory]
    [InlineData("incomplete", true, "OutputTruncated")]
    [InlineData("incomplete", false, "OutputTruncated")]
    [InlineData("in_progress", true, "ServerError")]
    public async Task Realtime_unfinished_item_stays_unfinished_when_the_final_record_has_no_status(string status, bool withOutput, string code)
    {
        var (messages, runs, responses) = await TalkAsync(SessionWithItem(item => item["status"] = status, done =>
        {
            Assert.True(CallItem(done).Remove("status"));
            if (!withOutput)
            {
                done.Remove("output");
            }
        }));

        Assert.Equal(0, runs);
        Assert.Empty(Executable(messages));
        Assert.Equal(1, responses);
        Assert.Equal(code, Ended(messages).Error?.ErrorCode);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Realtime_two_different_calls_with_one_call_id_do_not_run(bool withOutput)
    {
        static void Other(JsonObject item)
        {
            item["id"] = "item_other";
            item["name"] = "lookup";
        }

        var others = 0;
        var (messages, runs, responses) = await TalkAsync(
            SessionWithItem(_ => { }, done =>
            {
                var second = CallItem(done).DeepClone().AsObject();
                Other(second);
                done["output"]!.AsArray().Add(second);
                if (!withOutput)
                {
                    done.Remove("output");
                }
            }, Other),
            null,
            AIFunctionFactory.Create((string? miasto = null) => { others++; return "ok"; }, "lookup", "Test tool."));

        Assert.Equal((0, 0), (runs, others));
        Assert.Empty(Executable(messages));
        Assert.Equal(1, responses);
        Assert.Equal("ServerError", Ended(messages).Error?.ErrorCode);
    }

    [Theory]
    [InlineData("same", true, 0)]
    [InlineData("same", false, 0)]
    [InlineData(null, true, 0)]
    [InlineData(null, false, 2)]
    [InlineData("item_other", true, 2)]
    [InlineData("item_other", false, 2)]
    public async Task Realtime_two_call_ids_in_one_place_of_the_output_do_not_run(string? item, bool sameIndex, int expected)
    {
        var (messages, runs, responses) = await TalkAsync(SessionWithItem(_ => { }, done => done.Remove("output"), second =>
        {
            second["call_id"] = "call_other";
            second["id"] = item == "same" ? second["id"]!.DeepClone() : item;
            if (!sameIndex)
            {
                second.Parent!["output_index"] = 7;
            }
        }));

        Assert.Equal(expected, runs);
        Assert.Equal(expected, Executable(messages).Count);
        Assert.Equal(1, responses);
        Assert.Equal(expected == 0 ? "ServerError" : null, Ended(messages).Error?.ErrorCode);
    }

    [Fact]
    public async Task Realtime_final_record_with_another_call_id_for_the_same_item_confirms_neither_call()
    {
        var (messages, runs, _) = await TalkAsync(Session(done => CallItem(done)["call_id"] = "call_other"));

        Assert.Equal(0, runs);
        Assert.Empty(Executable(messages));
        Assert.Equal("ServerError", Ended(messages).Error?.ErrorCode);
    }

    [Theory]
    [InlineData("response.output_item.added", false)]
    [InlineData("response.output_item.added", true)]
    [InlineData("response.function_call_arguments.delta", false)]
    [InlineData("response.function_call_arguments.done", false)]
    public async Task Realtime_item_keeps_the_call_id_of_its_first_event(string type, bool withOutput)
    {
        // The recorded events of the call; the first event that names it gives another call id than the finished item.
        var lines = Session(done =>
        {
            if (!withOutput)
            {
                done.Remove("output");
            }
        });
        var at = lines.FindIndex(l => l.StartsWith($"{{\"type\":\"{type}\"", StringComparison.Ordinal) && l.Contains("\"call_id\"", StringComparison.Ordinal));
        var data = JsonNode.Parse(lines[at])!;
        (data["item"] ?? data)["call_id"] = "call_other";
        lines[at] = data.ToJsonString();

        var (messages, runs, responses) = await TalkAsync(lines);

        Assert.Equal(0, runs);
        Assert.Empty(Executable(messages));
        Assert.Equal(1, responses);
        Assert.Equal("ServerError", Ended(messages).Error?.ErrorCode);
    }

    /// <summary>A server may leave out <c>response.created</c> and the response id of the events in between; the final record still names the response.</summary>
    [Theory]
    [InlineData("call_other", 0)]
    [InlineData(null, 1)]
    public async Task Realtime_item_keeps_its_first_call_id_without_response_ids(string? firstId, int expected)
    {
        List<string> lines = [.. Session(null).Where(l => !l.StartsWith("{\"type\":\"response.created\"", StringComparison.Ordinal)).Select(l =>
        {
            var data = JsonNode.Parse(l)!.AsObject();
            data.Remove("response_id");
            if (firstId is not null && (string?)data["type"] == "response.output_item.added" && data["item"]!["call_id"] is not null)
            {
                data["item"]!["call_id"] = firstId;
            }

            return data.ToJsonString();
        })];

        var (messages, runs, _) = await TalkAsync(lines);

        Assert.Equal(expected, runs);
        Assert.Equal(expected == 0 ? "ServerError" : null, Ended(messages).Error?.ErrorCode);
    }

    /// <summary>The same without the output in the final record: only the item itself names the response.</summary>
    [Theory]
    [InlineData("call_other", 0)]
    [InlineData(null, 1)]
    public async Task Realtime_item_keeps_its_first_call_id_when_the_final_record_lists_nothing(string? firstId, int expected)
    {
        List<string> lines = [.. Session(null).Where(l => !l.StartsWith("{\"type\":\"response.created\"", StringComparison.Ordinal)).Select(l =>
        {
            var data = JsonNode.Parse(l)!.AsObject();
            switch ((string?)data["type"])
            {
                case "response.done":
                    data["response"]!.AsObject().Remove("output");
                    break;
                case "response.output_item.added":
                    data.Remove("response_id");
                    if (firstId is not null && data["item"]!["call_id"] is not null)
                    {
                        data["item"]!["call_id"] = firstId;
                    }

                    break;
            }

            return data.ToJsonString();
        })];

        var (messages, runs, _) = await TalkAsync(lines);

        Assert.Equal(expected, runs);
        Assert.Equal(expected == 0 ? "ServerError" : null, Ended(messages).Error?.ErrorCode);
    }

    [Fact]
    public async Task Realtime_item_events_without_ids_do_not_contradict_the_call()
    {
        var lines = Session(null);
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].StartsWith("{\"type\":\"response.function_call_arguments", StringComparison.Ordinal))
            {
                var data = JsonNode.Parse(lines[i])!.AsObject();
                data["call_id"] = "";
                lines[i] = data.ToJsonString();
            }
        }

        var (messages, runs, _) = await TalkAsync(lines);

        Assert.Equal(1, runs);
        Assert.Null(Ended(messages).Error);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Realtime_the_same_item_sent_twice_runs_once(bool withOutput)
    {
        var (messages, runs, _) = await TalkAsync(SessionWithItem(_ => { }, done =>
        {
            if (!withOutput)
            {
                done.Remove("output");
            }
        }, _ => { }));

        Assert.Equal(1, runs);
        Assert.Null(Ended(messages).Error);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]    // the readable text came only in response.function_call_arguments.done
    [InlineData(true, false)]
    public async Task Realtime_blank_final_arguments_after_readable_ones_do_not_run(bool blankItem, bool withOutput)
    {
        // A tool without parameters, so that only the contradiction can stop the call.
        var others = 0;
        var lines = SessionWithItem(item =>
        {
            item["name"] = "lookup";
            item["arguments"] = blankItem ? "" : item["arguments"]!.DeepClone();
        }, done =>
        {
            CallItem(done)["name"] = "lookup";
            CallItem(done)["arguments"] = "";
            if (!withOutput)
            {
                done.Remove("output");
            }
        });

        var (messages, _, responses) = await TalkAsync(lines, null, AIFunctionFactory.Create(() => { others++; return "ok"; }, "lookup", "Test tool."));

        Assert.Equal(0, others);
        Assert.Empty(Executable(messages));
        Assert.Equal(1, responses);
        Assert.Equal("ServerError", Ended(messages).Error?.ErrorCode);
    }

    [Fact]
    public async Task Realtime_response_with_a_withdrawn_call_is_billed_before_its_items_reach_the_application()
    {
        var lines = Session(done =>
        {
            done["status"] = "cancelled";
            done["status_details"] = new JsonObject { ["type"] = "cancelled", ["reason"] = "turn_detected" };
        });
        await using var server = new FaultyProvider(FaultyReply.WebSocket(lines, then: StreamEnd.End));
        await using var host = VoiceHost(server.Url + "v1");
        using var usage = UsageScope.Begin();
        await using (var session = await host.GetRequiredService<IZiarno>().Realtime("voice")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = [RealtimeBrowserTests.Pogoda([]).AsDeclarationOnly()] }, Ct))
        {
            // The application stops reading at the item that the call was removed from.
            await foreach (var message in session.GetStreamingResponseAsync(Ct))
            {
                if (message is ResponseOutputItemRealtimeServerMessage { Item.Contents.Count: 0 } && message.Type == RealtimeServerMessageType.ResponseOutputItemDone)
                {
                    break;
                }
            }
        }

        Assert.True(Assert.Single(usage.Records, r => r.Operation == "realtime").OutputTokens > 0);
    }

    [Fact]
    public async Task Realtime_call_without_the_end_of_its_response_does_not_run()
    {
        var (messages, runs, _) = await TalkAsync(Session(null, withDone: false));

        Assert.Equal(0, runs);
        Assert.Empty(Executable(messages));
    }
}
