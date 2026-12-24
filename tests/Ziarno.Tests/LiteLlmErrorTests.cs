using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

public sealed class LiteLlmErrorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("invalid_key", "token_not_found_in_db")]
    [InlineData("expired_key", "expired_key")]
    public async Task Key_refusal_during_a_route_check_keeps_the_HTTP_status_and_the_authentication_error(string scenario, string code)
    {
        using var captures = Read("1.112.2-B");
        using var response = CapturedHttp(captures, scenario);
        var error = await Assert.ThrowsAsync<LlmException>(() => LiteLlmDataClassGate.ThrowAccessAsync(response, Ct));
        Assert.Equal((LlmErrorKind.Unauthorized, 401, code, ChatRecoveryMode.Stop),
            (error.Kind, error.StatusCode, error.ProviderCode, error.ChatRecovery));
        Assert.False(error.IsLiteLlmDataClassRejected);
    }

    [Fact]
    public async Task Check_distinguishes_an_unavailable_database_and_model_scope_from_a_key_refusal()
    {
        using var database = Read("scopes-and-db");
        using var cold = CapturedHttp(database, "database-cold");
        var error = await Assert.ThrowsAsync<LlmException>(() => LiteLlmDataClassGate.ThrowAccessAsync(cold, Ct));
        Assert.Equal((LlmErrorKind.Unavailable, 401, "auth_error", ChatRecoveryMode.SameRouteOnly),
            (error.Kind, error.StatusCode, error.ProviderCode, error.ChatRecovery));

        using var captures = Read("1.112.2-B");
        using var scope = CapturedHttp(captures, "denied_model");
        Assert.Equal(HttpStatusCode.Forbidden, scope.StatusCode);
        await LiteLlmDataClassGate.ThrowAccessAsync(scope, Ct);

        using var upstream = CapturedHttp(captures, "invalid_key");
        upstream.Headers.Add("x-litellm-model-id", "poprawnie-przypiete-wdrozenie");
        await LiteLlmDataClassGate.ThrowAccessAsync(upstream, Ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recorded_LiteLLM_limit_restricts_the_check_and_the_call_to_the_same_route(bool control)
    {
        using var captures = Read("1.112.2-B");
        using var rpm = CapturedHttp(captures, "rpm");
        var error = await Assert.ThrowsAsync<LlmException>(() => LiteLlmDataClassGate.ThrowLimitAsync(rpm, Ct, control));
        Assert.Equal((LlmErrorKind.RateLimited, 429, ChatRecoveryMode.SameRouteOnly), (error.Kind, error.StatusCode, error.ChatRecovery));
        Assert.True(error.RetryAfter > TimeSpan.Zero);

        rpm.Headers.Remove("rate_limit_type");
        rpm.Headers.Remove("rate_limited_by");
        await LiteLlmDataClassGate.ThrowLimitAsync(rpm, Ct, control);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(16384)]
    public async Task Check_of_a_regular_response_leaves_the_full_body_to_the_provider_parser(int? contentLength)
    {
        using var captured = Read("1.112.2-credit-balance-exhausted");
        var body = Encoding.UTF8.GetBytes(captured.RootElement.GetRawText());
        using var compressed = new MemoryStream();
        await using (var encoder = new GZipStream(compressed, CompressionMode.Compress, leaveOpen: true))
            await encoder.WriteAsync(body, Ct);
        compressed.Position = 0;
        using var stream = new GZipStream(compressed, CompressionMode.Decompress);
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StreamContent(stream) };
        Assert.False(stream.CanSeek);
        response.Content.Headers.ContentLength = contentLength == 0 ? body.Length : contentLength;
        await LiteLlmDataClassGate.ThrowLimitAsync(response, Ct, control: false);
        Assert.Equal(body, await response.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public void Call_metadata_cannot_mark_the_call_as_a_check_probe()
    {
        const string header = "x-litellm-spend-logs-metadata";
        const string activity = """{"ziarno_operation_id":"syntetyczna-operacja"}""";
        const string probe = """{"ziarno_technical_request":"deployment_check"}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/v1/chat/completions")
        {
            Content = new StringContent("{}"),
        };
        request.Headers.Add(header, activity);
        LiteLlmDataClassGate.VerifySpendMetadata(request);

        request.Headers.Add(header, activity);
        Assert.True(Assert.Throws<LlmException>(() => LiteLlmDataClassGate.VerifySpendMetadata(request)).IsLiteLlmDataClassRejected);

        request.Headers.Remove(header);
        request.Headers.Add(header, probe);
        Assert.True(Assert.Throws<LlmException>(() => LiteLlmDataClassGate.VerifySpendMetadata(request)).IsLiteLlmDataClassRejected);

        request.Headers.Remove(header);
        request.Headers.Add(header, "{");
        Assert.True(Assert.Throws<LlmException>(() => LiteLlmDataClassGate.VerifySpendMetadata(request)).IsLiteLlmDataClassRejected);

        request.Headers.Remove(header);
        Assert.True(request.Content.Headers.TryAddWithoutValidation(header, probe));
        Assert.True(Assert.Throws<LlmException>(() => LiteLlmDataClassGate.VerifySpendMetadata(request)).IsLiteLlmDataClassRejected);
    }

    private static HttpResponseMessage CapturedHttp(JsonDocument captures, string scenario)
    {
        var row = captures.RootElement.EnumerateArray().Single(item => item.GetProperty("case").GetString() == scenario);
        var result = new HttpResponseMessage((HttpStatusCode)row.GetProperty("status").GetInt32())
        {
            Content = new StringContent(row.GetProperty("body").GetString()!),
        };
        if (row.TryGetProperty("headers", out var headers))
            foreach (var header in headers.EnumerateObject())
                result.Headers.TryAddWithoutValidation(header.Name, header.Value.GetString());
        return result;
    }

    [Fact]
    public void Real_provider_billing_refusal_keeps_the_nested_code()
    {
        using var captured = Read("1.112.2-credit-balance-exhausted");
        var body = captured.RootElement.GetRawText();
        using var response = new HttpResponseMessage();
        response.Headers.Add("Retry-After", "7");
        var quota = ChatCompletionsErrors.FromHttp(429, response.Headers, body, "qa", "alias", liteLlm: true);
        Assert.Equal(LlmErrorKind.QuotaExhausted, quota.Kind);
        Assert.Equal("credit_balance_exhausted", quota.ProviderCode);
        Assert.True(quota.IsProviderBillingFailure);
        Assert.False(quota.IsTransient);
        Assert.False(Ziarno.Pipeline.RetryPolicy.ShouldRetry(quota, 0, new() { MaxRetries = 3 }, out _));
        Assert.Equal(ChatRecoveryMode.Default, quota.ChatRecovery);

        var inBand = ChatCompletionsErrors.FromErrorObject(captured.RootElement.GetProperty("error"), "qa", "alias",
            new ChatErrorContext(true, false, null));
        Assert.Equal((LlmErrorKind.QuotaExhausted, ChatRecoveryMode.Stop), (inBand.Kind, inBand.ChatRecovery));
        Assert.Equal(quota.ProviderCode, inBand.ProviderCode);
        Assert.True(inBand.IsProviderBillingFailure);

        Assert.Equal(LlmErrorKind.RateLimited, ChatCompletionsErrors.FromHttp(429, response.Headers, body, "poza-bramka", "alias").Kind);
        // Only the transport field of the recording changes, to check that the description alone does not decide about billing.
        var noBillingCode = body.Replace("credit_balance_exhausted", "rate_limit_exceeded", StringComparison.Ordinal);
        var upstreamLimit = ChatCompletionsErrors.FromHttp(429, response.Headers, noBillingCode, "qa", "alias", liteLlm: true);
        Assert.Equal(LlmErrorKind.RateLimited, upstreamLimit.Kind);
        Assert.False(upstreamLimit.IsProviderBillingFailure);

        response.Headers.Add("rate_limit_type", "requests");
        var proxyLimit = ChatCompletionsErrors.FromHttp(429, response.Headers, body, "qa", "alias", liteLlm: true);
        Assert.Equal((LlmErrorKind.RateLimited, ChatRecoveryMode.SameRouteOnly), (proxyLimit.Kind, proxyLimit.ChatRecovery));
        Assert.Equal("429", proxyLimit.ProviderCode);
        Assert.False(proxyLimit.IsProviderBillingFailure);
    }

    [Theory]
    [InlineData("1.108.26-A")]
    [InlineData("1.108.26-B")]
    [InlineData("1.112.2-A")]
    [InlineData("1.112.2-B")]
    public void Error_and_header_map_from_real_keys_and_filters(string profile)
    {
        using var captures = Read(profile);
        var all = captures.RootElement.EnumerateArray().ToArray();
        Assert.Equal(new[] { "invalid_key", "denied_model", "budget", "guard", "expired_key", "rpm_control", "rpm" },
            all.Select(r => r.GetProperty("case").GetString()));
        Assert.Equal(200, all.Single(r => r.GetProperty("case").GetString() == "rpm_control").GetProperty("status").GetInt32());
        Assert.Equal(profile.EndsWith("-B", StringComparison.Ordinal) ? 400 : 200,
            all.Single(r => r.GetProperty("case").GetString() == "guard").GetProperty("status").GetInt32());
        Assert.Equal(profile.EndsWith("-B", StringComparison.Ordinal) ? 429 : 422,
            all.Single(r => r.GetProperty("case").GetString() == "budget").GetProperty("status").GetInt32());
        foreach (var row in captures.RootElement.EnumerateArray().Where(r => r.GetProperty("status").GetInt32() >= 400))
        {
            var scenario = row.GetProperty("case").GetString();
            var status = row.GetProperty("status").GetInt32();
            var body = row.GetProperty("body").GetString()!;
            using var response = new HttpResponseMessage();
            foreach (var header in row.GetProperty("headers").EnumerateObject())
                response.Headers.TryAddWithoutValidation(header.Name, header.Value.GetString());
            var error = ChatCompletionsErrors.FromHttp(status, response.Headers, body, "qa", "alias", liteLlm: true);
            var expected = scenario switch
            {
                "budget" => LlmErrorKind.BudgetExceeded,
                "invalid_key" or "expired_key" => LlmErrorKind.Unauthorized,
                "denied_model" => LlmErrorKind.InvalidRequest,
                "guard" => LlmErrorKind.ContentFiltered,
                "rpm" => LlmErrorKind.RateLimited,
                _ => throw new InvalidDataException($"Unexpected refusal scenario: {scenario}"),
            };
            Assert.Equal(expected, error.Kind);
            Assert.Equal(status, error.StatusCode);
            Assert.NotEqual(ChatRecoveryMode.Default, error.ChatRecovery);
            Assert.Equal(expected == LlmErrorKind.RateLimited, error.IsTransient);
            if (scenario == "rpm") Assert.True(error.RetryAfter > TimeSpan.Zero);
            if (scenario == "budget")
            {
                var legacy = ChatCompletionsErrors.FromHttp(status, response.Headers, body, "other", "alias");
                Assert.Equal(status == 429 ? LlmErrorKind.RateLimited : LlmErrorKind.InvalidRequest, legacy.Kind);
                Assert.Equal(ChatRecoveryMode.Default, legacy.ChatRecovery);
            }
        }
    }

    [Fact]
    public void Removing_or_adding_headers_does_not_extend_the_rights_of_the_key()
    {
        using var captures = Read("1.112.2-B");
        using var downstream = Read("transport");
        var rows = captures.RootElement.EnumerateArray().ToArray();
        var rpm = rows.Single(r => r.GetProperty("case").GetString() == "rpm");
        var budget = rows.Single(r => r.GetProperty("case").GetString() == "budget");
        var upstream = downstream.RootElement.EnumerateArray().Single(r => r.GetProperty("case").GetString() == "upstream-rpm");
        using var reply = new HttpResponseMessage();
        LlmException Classify(JsonElement row) => ChatCompletionsErrors.FromHttp(429, reply.Headers,
            row.GetProperty("body").GetString()!, "qa", "alias", liteLlm: true);
        Assert.Equal(ChatRecoveryMode.SameRouteOnly, Classify(rpm).ChatRecovery);
        Assert.Equal(ChatRecoveryMode.Default, Classify(upstream).ChatRecovery);
        foreach (var header in rpm.GetProperty("headers").EnumerateObject())
            reply.Headers.TryAddWithoutValidation(header.Name, header.Value.GetString());
        Assert.Equal(ChatRecoveryMode.SameRouteOnly, Classify(upstream).ChatRecovery);
        Assert.Equal((LlmErrorKind.BudgetExceeded, ChatRecoveryMode.Stop), (Classify(budget).Kind, Classify(budget).ChatRecovery));
    }

    [Fact]
    public void Agent_session_is_distinguished_from_RPM_despite_the_same_status_and_type()
    {
        using var session = Read("session");
        var error = ChatCompletionsErrors.FromErrorObject(session.RootElement.GetProperty("error"), "qa", "alias",
            new ChatErrorContext(true, false, null));
        Assert.Equal(429, error.StatusCode);
        Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
        Assert.False(error.IsTransient);
        Assert.NotEqual(ChatRecoveryMode.Default, error.ChatRecovery);
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("Off", false, false)]
    [InlineData("Header", false, true)]
    [InlineData("Always", true, true)]
    public void Profile_choice_is_explicit_and_does_not_depend_on_the_alias_name(string? mode, bool headerless, bool withVersion)
    {
        using var host = new ServiceCollection().BuildServiceProvider();
        using var captured = Read("1.108.26-A");
        var version = captured.RootElement.EnumerateArray().Single(r => r.GetProperty("case").GetString() == "rpm_control")
            .GetProperty("headers").GetProperty("x-litellm-version").GetString();
        var provider = new ProviderOptions { Type = OpenAICompatibleProvider.Type, Endpoint = "http://127.0.0.1:1234/v1" };
        if (mode is not null) provider.Settings["LiteLlmErrors"] = mode;
        var settings = ChatCompletionsSettings.From(new ProviderContext("neutralna-nazwa", provider, host));
        using var response = new HttpResponseMessage();
        Assert.Equal(headerless, settings.UsesLiteLlmErrors(response));
        response.Headers.Add("x-litellm-version", version);
        Assert.Equal(withVersion, settings.UsesLiteLlmErrors(response));
        provider.Settings["LiteLlmErrors"] = "Typo";
        Assert.Throws<InvalidOperationException>(() => ChatCompletionsSettings.From(new ProviderContext("qa", provider, host)));
    }

    [Fact]
    public void Real_refusal_for_a_team_a_tag_and_a_user_and_a_database_error()
    {
        using var rows = Read("scopes-and-db");
        Assert.Equal(5, rows.RootElement.GetArrayLength());
        using var reply = new HttpResponseMessage();
        foreach (var row in rows.RootElement.EnumerateArray())
        {
            var scenario = row.GetProperty("case").GetString();
            var status = row.GetProperty("status").GetInt32();
            var body = row.GetProperty("body").GetString()!;
            var expected = scenario switch
            {
                "team-spent" or "tag-spent" or "user" => LlmErrorKind.BudgetExceeded,
                "database-cold" => LlmErrorKind.Unavailable,
                "unknown-alias" => LlmErrorKind.InvalidRequest,
                _ => throw new InvalidDataException(scenario),
            };
            var direct = ChatCompletionsErrors.FromHttp(status, reply.Headers, body, "qa", "alias", liteLlm: true);
            Assert.Equal(expected, direct.Kind);
            Assert.Equal(0, row.GetProperty("attempts").GetInt32());
            // The same recorded object exercises the parser of errors in the body. It is not a recording of an SSE event.
            using var document = JsonDocument.Parse(body);
            var inBand = Assert.Throws<LlmException>(() => ChatCompletionsParser.ThrowIfError(document.RootElement, "qa", "alias",
                new ChatErrorContext(true, false, TimeSpan.FromSeconds(2))));
            Assert.Equal(direct.Kind, inBand.Kind);
            Assert.Equal(status, inBand.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(2), inBand.RetryAfter);
        }
    }

    [Theory]
    [InlineData("budget", false)]
    [InlineData("budget", true)]
    [InlineData("denied_model", false)]
    [InlineData("guard", true)]
    public async Task Gateway_refusal_does_not_repeat_the_operation_and_does_not_choose_another_model(string scenario, bool stream)
    {
        using var captures = Read("1.112.2-B");
        var row = captures.RootElement.EnumerateArray().Single(r => r.GetProperty("case").GetString() == scenario);
        await using var primary = new FaultyProvider(FaultyReply.Status(row.GetProperty("status").GetInt32(), row.GetProperty("body").GetString()));
        var spareFile = Path.Combine(AppContext.BaseDirectory, "Fixtures", "chat-completions", "openrouter-haiku-text.json");
        await using var spare = new FaultyProvider(FaultyReply.FromFile(spareFile));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["gateway"] = new() { Type = OpenAICompatibleProvider.Type, Endpoint = primary.Url + "v1",
                Settings = { ["RequireApiKey"] = "false", ["LiteLlmErrors"] = "Always" } };
            o.Providers["other"] = new() { Type = OpenAICompatibleProvider.Type, Endpoint = spare.Url + "v1", Settings = { ["RequireApiKey"] = "false" } };
            o.Models["primary"] = new() { Provider = "gateway", Model = "qa-primary" };
            o.Models["spare"] = new() { Provider = "other", Model = "qa-spare" };
            o.Tasks["default"] = new() { Model = "primary", Fallback = ["spare"] };
            o.Retry.MaxRetries = 2;
            o.Failover.OnContentFilter = true;
        }).AddOpenAI();
        await using var host = services.BuildServiceProvider();
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            if (stream)
            {
                await foreach (var _ in chat.GetStreamingResponseAsync("QA", cancellationToken: Ct)) { }
            }
            else
                await chat.GetResponseAsync("QA", cancellationToken: Ct);
        });
        Assert.NotEqual(ChatRecoveryMode.Default, error.ChatRecovery);
        Assert.Single(primary.Requests);
        Assert.Empty(spare.Requests);
    }

    private static JsonDocument Read(string profile) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "litellm", profile + ".json")));

    [Fact]
    public void Provider_failure_limit_refusal_and_no_healthy_deployments_from_gateway_recordings()
    {
        using var rows = Read("transport");
        Assert.Equal(6, rows.RootElement.GetArrayLength());
        foreach (var row in rows.RootElement.EnumerateArray())
        {
            using var response = new HttpResponseMessage();
            foreach (var h in row.GetProperty("headers").EnumerateObject()) response.Headers.TryAddWithoutValidation(h.Name, h.Value.GetString());
            var error = ChatCompletionsErrors.FromHttp(row.GetProperty("status").GetInt32(), response.Headers,
                row.GetProperty("body").GetString()!, "qa", "alias", liteLlm: true);
            var expected = row.GetProperty("case").GetString() switch
            {
                "upstream-rpm" => (LlmErrorKind.RateLimited, ChatRecoveryMode.Default),
                "group-third" => (LlmErrorKind.Unavailable, ChatRecoveryMode.Default),
                "upstream-timeout" => (LlmErrorKind.Timeout, ChatRecoveryMode.Stop),
                "upstream-500" or "upstream-drop" => (LlmErrorKind.ServerError, ChatRecoveryMode.Stop),
                "upstream-499" => (LlmErrorKind.Unknown, ChatRecoveryMode.Stop),
                var name => throw new InvalidDataException(name),
            };
            Assert.Equal(expected, (error.Kind, error.ChatRecovery));
            if (expected.Item2 == ChatRecoveryMode.Stop) Assert.False(error.IsTransient);
        }
    }

    [Theory]
    [InlineData("cut.sse", LlmErrorKind.ServerError, 500)]
    [InlineData("filter.sse", LlmErrorKind.ContentFiltered, 400)]
    public async Task Error_inside_a_real_SSE_stream_ends_the_call_without_a_retry(string fixture, LlmErrorKind kind, int status)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "litellm", fixture);
        await using var server = new FaultyProvider(FaultyReply.FromFile(path));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["qa"] = new() { Type = OpenAICompatibleProvider.Type, Endpoint = server.Url + "v1",
                Settings = { ["RequireApiKey"] = "false", ["LiteLlmErrors"] = "Always" } };
            o.Models["model"] = new() { Provider = "qa", Model = "qa-transport" };
            o.Tasks["default"] = new() { Model = "model" };
            o.Retry.MaxRetries = 2;
        }).AddOpenAI();
        await using var host = services.BuildServiceProvider();
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("QA", cancellationToken: Ct)) { }
        });
        Assert.Equal(kind, error.Kind);
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(ChatRecoveryMode.Stop, error.ChatRecovery);
        Assert.False(error.IsTransient);
        Assert.Single(server.Requests);
    }
}
